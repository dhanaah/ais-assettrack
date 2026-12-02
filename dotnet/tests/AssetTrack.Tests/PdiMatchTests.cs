using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Strict PDI match, HARD STOP, card block, link request / approval. Developed by RYZ Systems</summary>
public class PdiMatchTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atx_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public PdiMatchTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('X', 40));
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0");
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Settings.Add(new Setting { Key = "bench_plant", Value = "AAC" });
        db.SaveChanges();
    }
    public void Dispose() { c.Dispose(); app.Dispose(); try { File.Delete(dbFile); } catch { } }
    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    async Task Admin()
    {
        var t = (await J(await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@123" }))).GetProperty("token").GetString();
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password") { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
        r.Headers.Authorization = new("Bearer", t);
        tok = (await J(await c.SendAsync(r))).GetProperty("token").GetString()!;
    }
    async Task Upload(string csv)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "g.csv" }, { new StringContent("AAC"), "plant" } };
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/upload") { Content = form }; r.Headers.Authorization = new("Bearer", tok);
        (await c.SendAsync(r)).EnsureSuccessStatusCode();
    }
    async Task<JsonElement> Get(string url) { var r = new HttpRequestMessage(HttpMethod.Get, url); r.Headers.Authorization = new("Bearer", tok); return await J(await c.SendAsync(r)); }
    static JsonObject P(string lpn, string st, int qty = 45) => new() { ["picked_lpn"] = lpn, ["item_code"] = "P1", ["qty"] = qty, ["pdi_status"] = st };
    const string Hdr = "GATE_PASS_NUMBER,VEHICLE_NUM,CUSTOMER_NAME,INVOICE_NO,ITEM_CODE,LINE_QUANTITY,LPN_NUMBER\n";

    async Task Bench(params (string id, JsonArray picks)[] trips)
    {
        using var s = app.Services.CreateScope();
        var arr = new JsonArray(trips.Select(t => (JsonNode)new JsonObject { ["id"] = t.id, ["customer_code"] = "HMIL", ["vehicle"] = "TN01AB1234", ["sent_at"] = DateTime.Now.ToString("s") }).ToArray());
        await s.ServiceProvider.GetRequiredService<BenchPull>().Pull(new FakeBench(new JsonObject { ["dispatches"] = arr }, trips.ToDictionary(t => t.id, t => t.picks)));
    }

    [Fact]
    public async Task Gcs_links_only_when_every_card_is_on_one_trip_and_hold_blocks()
    {
        await Admin();
        await Bench(("11", new JsonArray(P("RW-1.C1", "Accepted"), P("RW-2.C2", "Hold"), P("C3", "Accepted"))), ("12", new JsonArray(P("C9", "Accepted"))));
        await Upload(Hdr + "FGCHN2627/50,TN01AB1234,ACME LTD,7001,P1,45,RW-1.C1\nFGCHN2627/50,TN01AB1234,ACME LTD,7001,P1,45,RW-2.C2\n");
        var m = await Get("/api/v1/picklists/GCS-AAC-FGCHN262750/pdi-match");
        Assert.Equal("DB-AAC-11", m.GetProperty("trip_no").GetString());           // linked: both GCS cards are on trip 11
        Assert.False(m.GetProperty("ok").GetBoolean());
        var st = m.GetProperty("cards").EnumerateArray().ToDictionary(x => x.GetProperty("lpn_no").GetString()!, x => x.GetProperty("status").GetString());
        Assert.Equal("OK", st["C1"]); Assert.Equal("HOLD", st["C2"]); Assert.Equal("NOT_INVOICED", st["C3"]);
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>(); var pm = s.ServiceProvider.GetRequiredService<PdiMatch>();
        var g = (await db.PickLists.FindAsync("GCS-AAC-FGCHN262750"))!;
        Assert.Contains("PDI HOLD (rework)", await pm.CardBlock(g, ["C2"]));
        Assert.Null(await pm.CardBlock(g, ["C1"]));
        Assert.Contains("not on the Bench PDI check sheet", await pm.CardBlock(g, ["C9"]));
        // Bench accepts C2 and takes C3 off the trip -> clean match
        await Bench(("11", new JsonArray(P("RW-1.C1", "Accepted"), P("RW-2.C2", "Accepted"))), ("12", new JsonArray(P("C9", "Accepted"))));
        Assert.True((await Get("/api/v1/picklists/GCS-AAC-FGCHN262750/pdi-match")).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task No_trip_is_hard_stop_then_link_request_needs_another_admin()
    {
        await Admin();
        await Bench(("21", new JsonArray(P("D1", "Accepted"))));
        await Upload("GATE_PASS_NUMBER,VEHICLE_NUM,CUSTOMER_NAME,INVOICE_NO,ITEM_CODE,LINE_QUANTITY\nFGCHN2627/60,TN01AB1234,ACME LTD,7002,P1,45\n");
        var m = await Get("/api/v1/picklists/GCS-AAC-FGCHN262760/pdi-match");
        Assert.Contains("no part cards", m.GetProperty("issues")[0].GetString());
        using (var s = app.Services.CreateScope())
        {
            var g = (await s.ServiceProvider.GetRequiredService<AppDb>().PickLists.FindAsync("GCS-AAC-FGCHN262760"))!;
            Assert.Contains("HARD STOP", await s.ServiceProvider.GetRequiredService<PdiMatch>().CardBlock(g, ["D1"]));
        }
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/picklists/GCS-AAC-FGCHN262760/link-request") { Content = JsonContent.Create(new { trip_no = "DB-AAC-21", reason = "ERP file without LPN column" }) };
        req.Headers.Authorization = new("Bearer", tok);
        var rid = (await J(await c.SendAsync(req))).GetProperty("id").GetInt32();
        var ap = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/link-requests/{rid}/approve") { Content = JsonContent.Create(new { note = "ok" }) };
        ap.Headers.Authorization = new("Bearer", tok);
        Assert.Equal("The person who raised the request cannot approve it", (await J(await c.SendAsync(ap))).GetProperty("detail").GetString());
    }
}
