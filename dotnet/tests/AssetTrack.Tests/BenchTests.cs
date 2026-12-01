using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

class FakeBench(JsonObject trips, Dictionary<string, JsonArray> picks, JsonObject? masters = null) : IBenchSource
{
    public string Name => "TEST";
    public Task<JsonObject> Fetch(string path)
    {
        if (path.StartsWith("/api/masters/shared"))
            return masters is null ? throw new InvalidOperationException("no masters in this fake") : Task.FromResult((JsonObject)masters.DeepClone());
        if (path.StartsWith("/api/dispatches/recent")) return Task.FromResult((JsonObject)trips.DeepClone());
        var id = System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + path).Query)["dispatch_id"]!;
        return Task.FromResult(new JsonObject { ["picks"] = picks[id].DeepClone() });
    }
}

/// <summary>Bench reader: card PDI rules, re-pick, cancel, plant / customer maps; SQL tables on a real SQL Server. Developed by RYZ Systems</summary>
public class BenchTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atb_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;

    public BenchTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('B', 40));
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0");
        });
        _ = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" }); db.Plants.Add(new Plant { Code = "ASP", Name = "Pune" });
        db.Settings.Add(new Setting { Key = "bench_plant", Value = "AAC" });
        db.Settings.Add(new Setting { Key = "bench_plant_map", Value = "3001=ASP" });
        db.Settings.Add(new Setting { Key = "bench_customer_map", Value = "HMIL=1234" });
        db.SaveChanges();
    }
    public void Dispose() { app.Dispose(); try { File.Delete(dbFile); } catch { } }

    static JsonObject P(string lpn, string? st, double qty = 10, bool gone = false) =>
        new() { ["picked_lpn"] = lpn, ["item_code"] = "FG.X", ["qty"] = qty, ["pdi_status"] = st, ["gone"] = gone, ["inspector"] = "Kumar" };

    [Theory]
    [InlineData("Accepted", "OK")] [InlineData("", "OK")] [InlineData("Hold", "HOLD")] [InlineData("Pending", "PENDING")]
    [InlineData("Rejected", "REJECT")] [InlineData("NG", "REJECT")] [InlineData("PLANNED", "PLANNED")] [InlineData("whatever", "HOLD")]
    public void Card_pdi_words(string w, string want) => Assert.Equal(want, BenchPull.CardPdi(new JsonObject { ["pdi_status"] = w }));

    [Fact]
    public async Task Trip_cards_follow_the_bench()
    {
        var trips = new JsonObject { ["dispatches"] = new JsonArray(
            new JsonObject { ["id"] = "77", ["trip_id"] = "318", ["customer_code"] = "HMIL", ["vehicle"] = "tn87 e3739", ["sent_at"] = DateTime.Now.ToString("s") },
            new JsonObject { ["id"] = "78", ["ais_plant"] = "3001", ["customer_code"] = "MSIL", ["sent_at"] = DateTime.Now.ToString("s") },
            new JsonObject { ["id"] = "79", ["dispatch_status"] = "cancelled" }) };
        var picks = new Dictionary<string, JsonArray>
        {
            ["77"] = new(P("RW-812.P1", "Accepted"), P("RW-813.P2", "Hold"), P("P3", "Rejected"), P("P4", "Pending"), P("P5", "PLANNED")),
            ["78"] = new(P("P9", "Accepted")),
        };
        using var s = app.Services.CreateScope();
        var pull = s.ServiceProvider.GetRequiredService<BenchPull>();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        var r = JsonSerializer.SerializeToElement(await pull.Pull(new FakeBench(trips, picks)));
        Assert.Equal(2, r.GetProperty("created").GetInt32());
        var t = await db.PickLists.FindAsync("DB-AAC-77");
        Assert.Equal("1234", t!.CustomerCode);                 // customer map
        Assert.Equal("TN87E3739", t.VehicleNo);
        Assert.Equal("Kumar", t.PdiSign);
        Assert.NotNull(await db.PickLists.FindAsync("DB-ASP-78"));    // plant map 3001 -> ASP
        var cards = db.BenchTripCards.Where(x => x.TripNo == "DB-AAC-77").ToDictionary(x => x.LpnNo);
        Assert.Equal("RW-812", cards["P1"].PalletRef);
        Assert.Equal(("OK", false), (cards["P1"].PdiStatus, cards["P1"].RemovedAt != null));
        Assert.Equal(("HOLD", false), (cards["P2"].PdiStatus, cards["P2"].RemovedAt != null));
        Assert.Equal(("REJECT", true), (cards["P3"].PdiStatus, cards["P3"].RemovedAt != null));
        Assert.Equal("PLANNED", cards["P5"].PdiStatus);
        Assert.Equal(30, t.PartQty);                            // cards still on the trip: OK + HOLD + PENDING (not rejected, not planned)
        // re-pick: hold card replaced by P6, P2 left the trip
        picks["77"] = new(P("RW-812.P1", "Accepted"), P("P6", "Accepted"), P("P3", "Rejected"), P("P4", "Accepted"));
        db.ChangeTracker.Clear();
        await pull.Pull(new FakeBench(trips, picks));
        cards = db.BenchTripCards.Where(x => x.TripNo == "DB-AAC-77").ToDictionary(x => x.LpnNo);
        Assert.NotNull(cards["P2"].RemovedAt);
        Assert.Null(cards["P6"].RemovedAt);
        Assert.Equal("OK", cards["P4"].PdiStatus);
        // cancelled in the Bench: an open trip with that id is cancelled
        trips["dispatches"]![0]!["dispatch_status"] = "cancelled";
        db.ChangeTracker.Clear();
        await pull.Pull(new FakeBench(trips, picks));
        Assert.Equal("CANCELLED", (await db.PickLists.FindAsync("DB-AAC-77"))!.Status);
    }

    [Fact]
    public async Task Masters_come_from_the_bench()
    {
        using (var s0 = app.Services.CreateScope())
        {
            var d0 = s0.ServiceProvider.GetRequiredService<AppDb>();
            d0.Customers.Add(new Customer { Code = "KIA", PlantCode = "AAC", Name = "old", HoldingLimitDays = 45 });    // AssetTrack row under the short code
            d0.Customers.Add(new Customer { Code = "OLD9", PlantCode = "AAC", Name = "gone", FromBench = true });
            await d0.SaveChangesAsync();
        }
        var masters = new JsonObject
        {
            ["plants"] = new JsonArray(new JsonObject { ["code"] = "AAC", ["name"] = "AIS Chennai", ["org_code"] = "CL1" }, new JsonObject { ["code"] = "ASP", ["name"] = "AIS Pune" }),
            ["customers"] = new JsonArray(
                new JsonObject { ["code"] = "KIA", ["name"] = "Kia India", ["oracle_cust_no"] = "5501", ["ctype"] = "oem", ["gstin"] = "33AAA", ["city"] = "Anantapur", ["plants"] = new JsonArray("AAC", "ASP") },
                new JsonObject { ["code"] = "NOORA", ["name"] = "No oracle no" }),
            ["complete"] = true,
        };
        var trips = new JsonObject { ["dispatches"] = new JsonArray(new JsonObject { ["id"] = "90", ["customer_code"] = "KIA", ["sent_at"] = DateTime.Now.ToString("s") }) };
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        var r = JsonSerializer.SerializeToElement(await s.ServiceProvider.GetRequiredService<BenchPull>().Pull(new FakeBench(trips, new() { ["90"] = new(P("Q1", "Accepted")) }, masters)));
        var m = r.GetProperty("masters");
        Assert.True(m.GetProperty("ok").GetBoolean());
        Assert.Equal("NOORA", m.GetProperty("missing_oracle_no")[0].GetString());
        Assert.Equal(1, m.GetProperty("released").GetInt32());
        db.ChangeTracker.Clear();
        var aac = (await db.Plants.FindAsync("AAC"))!;
        Assert.Equal(("AIS Chennai", true, "CL1"), (aac.Name, aac.FromBench, aac.EbsOrgId));
        var k = db.Customers.Single(x => x.Code == "5501" && x.PlantCode == "AAC");             // renamed to the Oracle no., AssetTrack fields kept
        Assert.Equal(("Kia India", "OEM", "33AAA", 45, "KIA"), (k.Name, k.Ctype, k.Gstin, k.HoldingLimitDays, k.BenchCode));
        Assert.True(db.Customers.Any(x => x.Code == "5501" && x.PlantCode == "ASP"));
        Assert.False(db.Customers.Single(x => x.Code == "OLD9").FromBench);                       // no longer in the Bench: released
        Assert.Equal("5501", (await db.PickLists.FindAsync("DB-AAC-90"))!.CustomerCode);         // new trip uses the Oracle no.
    }

    [Fact]
    public async Task Oracle_challan_stub()
    {
        using var s = app.Services.CreateScope();
        var (ok, no, _) = await s.ServiceProvider.GetRequiredService<AssetTrack.Api.Integration.Ebs>().CreateChallan(new PickList { PicklistNo = "X1", PlantCode = "AAC" });
        Assert.True(ok); Assert.StartsWith("ORC-AAC-", no);
        var db = s.ServiceProvider.GetRequiredService<AppDb>(); await db.SaveChangesAsync();
        Assert.Equal(1, db.IntegrationLogs.Count(x => x.System == "EBS" && x.Op == "CHALLAN" && x.Ok == 1));
    }

    [Fact]
    public async Task Sql_tables_on_real_sql_server()
    {
        var cs = Environment.GetEnvironmentVariable("AT_TEST_SQL");
        if (string.IsNullOrEmpty(cs)) return;                       // runs on the build server (SQL Server container)
        await using (var c = new SqlConnection(cs))
        {
            await c.OpenAsync();
            foreach (var sql in new[]
            {
                "IF DB_ID('AIS_DPB_MASTER') IS NOT NULL BEGIN ALTER DATABASE AIS_DPB_MASTER SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE AIS_DPB_MASTER; END",
                "CREATE DATABASE AIS_DPB_MASTER",
                "USE AIS_DPB_MASTER; CREATE TABLE picklist_dispatch (id INT PRIMARY KEY, trip_id INT, customer_code NVARCHAR(20), section NVARCHAR(20), segment NVARCHAR(20), dispatch_status NVARCHAR(20), sent_at NVARCHAR(30), items_json NVARCHAR(MAX), closed_partial INT, so_number NVARCHAR(30));" +
                " CREATE TABLE pick_log (id INT IDENTITY PRIMARY KEY, dispatch_id INT, picked_lpn NVARCHAR(60), item_code NVARCHAR(40), qty INT, sub_inv NVARCHAR(20));" +
                " CREATE TABLE pdi_inspections (id INT IDENTITY PRIMARY KEY, dispatch_id INT, lpn NVARCHAR(60), status NVARCHAR(20), rejection_reason NVARCHAR(200), inspector_name NVARCHAR(80), quality_notes NVARCHAR(MAX), item_code NVARCHAR(40));" +
                " CREATE TABLE part_master (ais_code NVARCHAR(40), hmil_part_no NVARCHAR(40)); CREATE TABLE trips (id INT, vehicle NVARCHAR(20)); CREATE TABLE ais_plants (code NVARCHAR(10), is_default INT);",
                $"USE AIS_DPB_MASTER; INSERT ais_plants VALUES ('AAC',1); INSERT trips VALUES (5,'TN09BK4410'); INSERT part_master VALUES ('FG.HAS.X','82410-K6600');" +
                $" INSERT picklist_dispatch VALUES (101,5,'HMIL','MAIN','OEM','sent','{DateTime.Now:yyyy-MM-ddTHH:mm:ss}','[{{\"item_code\":\"82410-K6600\",\"lpns\":[{{\"lpn\":\"RW-9.P8\",\"qty\":45}}]}}]',0,'SO1');" +
                " INSERT pick_log VALUES (101,'RW-7.P7','82410-K6600',45,'FG WH OE');" +
                " INSERT pdi_inspections VALUES (101,'RW-7.P7','Accepted',NULL,'Ravi','{\"inspector\":\"Ravi\",\"params\":{\"Spec\":\"OK\"}}','82410-K6600');"
            })
            { await using var cmd = new SqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
        }
        var b = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" };
        var cfg = new BenchCfg { V = new() { ["bench_sql_server"] = b.DataSource, ["bench_sql_user"] = b.UserID, ["bench_sql_password"] = b.Password, ["bench_sql_database"] = "AIS_DPB_*" } };
        var sql2 = new BenchSql(cfg, null);
        var trips = await sql2.Fetch("/api/dispatches/recent");
        var t = trips["dispatches"]![0]!;
        Assert.Equal("AAC", t["ais_plant"]!.ToString());
        Assert.Equal("TN09BK4410", t["vehicle"]!.ToString());
        var picks = (await sql2.Fetch("/api/picks?dispatch_id=101&_db=AIS_DPB_MASTER"))["picks"]!.AsArray();
        var p7 = picks.First(x => x!["picked_lpn"]!.ToString() == "RW-7.P7")!;
        Assert.Equal("FG.HAS.X", p7["item_code"]!.ToString());            // customer part -> AIS code
        Assert.Equal("Ravi", p7["inspector"]!.ToString());
        Assert.Equal("Spec:OK", p7["checks"]!.ToString());
        Assert.Equal("PLANNED", picks.First(x => x!["picked_lpn"]!.ToString() == "RW-9.P8")!["pdi_status"]!.ToString());
    }
}
