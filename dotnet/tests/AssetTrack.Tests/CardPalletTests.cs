using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Pallets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Moving to QR slowly: pallets known by the number on their pallet card, New pallets list, automatic bind on the
/// first QR label scan, the lock, unbind. Card codes are the ones printed by AIS Pallet Card Printing. Developed by RYZ Systems</summary>
public class CardPalletTests : IDisposable
{
    const string Secret = "card-pallet-test-secret-0123456789abcdef";
    const string Qr1 = "RW2336.P12266894914\tFG WH OE\t%\tFG-FGWH Receiving\r";
    const string Qr2 = "82420K6000@FG.HAI.FDR.G00300A000@354116@45@RW2336.P12266894914@OEM AAC@04-DEC-2026@RW2336";
    const string Qr3 = "RW2336.P12266894914";
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atcp_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public CardPalletTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", Secret);
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0"); b.UseSetting("AssetTrack:RetryJob", "0"); b.UseSetting("AssetTrack:PicklistSource", "APP");
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Plants.Add(new Plant { Code = "ASP", Name = "Pune" });
        db.PalletTypes.Add(new PalletType { Code = "RW", Description = "Returnable wooden" });
        db.PalletTypes.Add(new PalletType { Code = "ANF", Description = "Default" });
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
    Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null, bool hht = true)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
        r.Headers.Add("x-plant", "AAC");
        if (hht) { r.Headers.Add("x-device", "HHT"); r.Headers.Add("x-device-id", "FGWH-01"); }
        if (body != null) r.Content = JsonContent.Create(body);
        return c.SendAsync(r);
    }
    static object Ev(string id, string type, object payload) => new { event_id = id, device_id = "FGWH-01", event_type = type, payload, local_ts = DateTime.UtcNow };
    async Task<Dictionary<string, (string?, string?)>> Push(params object[] events)
    {
        var r = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events }));
        return r.GetProperty("results").EnumerateArray().ToDictionary(x => x.GetProperty("event_id").GetString()!,
            x => (x.GetProperty("status").GetString(), x.GetProperty("result").GetString()));
    }
    Pallet P(string no) { using var s = app.Services.CreateScope(); return s.ServiceProvider.GetRequiredService<AppDb>().Pallets.Find(no)!; }

    [Fact]
    public void Pallet_number_is_read_from_any_of_the_three_card_codes()
    {
        Assert.Equal(new CardPallets.CardInfo("RW2336", null), CardPallets.Parse(Qr1));
        Assert.Equal(new CardPallets.CardInfo("RW2336", "AAC"), CardPallets.Parse(Qr2));
        Assert.Equal(new CardPallets.CardInfo("RW2336", null), CardPallets.Parse(Qr3));
        Assert.Equal("A7", CardPallets.Parse("a7.P1")!.CardNo);
        Assert.Equal("ABCD123456", CardPallets.Parse("ABCD123456.P99")!.CardNo);
        Assert.Null(CardPallets.Parse("AIS-AAC-RW-00010-0000010"));     // pallet QR label
        Assert.Null(CardPallets.Parse("ABCDE12.P1"));                    // 5 letters
        Assert.Null(CardPallets.Parse("RW1234567.P1"));                  // 7 digits
        Assert.Null(CardPallets.Parse("P12266894914"));                  // card number alone
        Assert.Null(CardPallets.Parse("AIS1|GCS|G1|AAC|C|V|2|2612170900|ABCDEF12"));
        Assert.All(new[] { Qr1, Qr2, Qr3 }, q => Assert.Equal("P12266894914", CardPallets.PartCardNo(q)));
    }

    [Fact]
    public async Task Card_scan_registers_pending_then_qr_label_binds_and_locks()
    {
        await Admin();
        var def = await Send(HttpMethod.Post, "/api/v1/pallet-types", new { code = "ANF", description = "Default", is_default = true }, hht: false);
        Assert.Equal(HttpStatusCode.OK, def.StatusCode);

        var r = await Push(
            Ev("c1", "PALLET_MOVE", new { scanned = Qr3, to_zone = "FGWH", strict = true }),              // FGWH receipt by card, pallet unknown
            Ev("c2", "PALLET_MOVE", new { scanned = Qr1, to_zone = "DISPATCH", strict = true }),          // same pallet, other code
            Ev("c3", "PALLET_MOVE", new { scanned = "XY77.P5550001", to_zone = "FGWH", strict = true }),  // letters not a type -> default type
            Ev("c4", "PALLET_MOVE", new { scanned = "RW23360.P5550002", to_zone = "FGWH", strict = true }),// probable typo of RW2336
            Ev("c5", "PALLET_MOVE", new { scanned = "RW2337.P5550003", to_zone = "FGWH", strict = true }),
            Ev("c6", "PALLET_MOVE", new { scanned = Qr3, to_zone = "YARD", strict = true }));             // empty move by card: refused
        Assert.Equal("APPLIED", r["c1"].Item1);
        Assert.Equal("APPLIED", r["c2"].Item1);
        Assert.Contains("scan the pallet QR, not the pallet card", r["c6"].Item2);
        var a = P("AAC-RW2336");
        Assert.Equal(("PENDING", "RW", "AAC", "DISPATCH", 2), (a.RegState, a.PalletType, a.HomePlant, a.Zone, a.SeenCount));
        Assert.Equal("ANF", P("AAC-XY77").PalletType);

        var pend = (await J(await Send(HttpMethod.Get, "/api/v1/card-pallets/pending", hht: false))).EnumerateArray().ToList();
        Assert.Equal(4, pend.Count);
        Assert.Equal("RW2336", pend.Single(x => x.GetProperty("card_no").GetString() == "RW23360").GetProperty("typo_of").GetString());
        Assert.Equal(JsonValueKind.Null, pend.Single(x => x.GetProperty("card_no").GetString() == "RW2337").GetProperty("typo_of").ValueKind);

        // first scan of the pallet's QR label anywhere: bound to the card pallet (same plant + type + serial), no new pallet
        var y = await Push(Ev("y1", "PALLET_SCAN_YARD", new { scanned = "AIS-AAC-RW-02336-0000099" }));
        Assert.DoesNotContain("NEW pallet", y["y1"].Item2);
        a = P("AAC-RW2336");
        Assert.Equal(("TAGGED", "AIS-AAC-RW-02336-0000099"), (a.RegState, a.CurrentTag));
        Assert.Null(P("AIS-AAC-RW-02336-0000099"));

        // Tag a pallet (numbers do not match): bind, then the lock refuses another QR
        var b = await Push(
            Ev("b1", "PALLET_BIND", new { tag = "AIS-AAC-XY-00500-0000500", card = "XY77.P5550001" }),
            Ev("b2", "PALLET_BIND", new { tag = "AIS-AAC-XY-00501-0000501", card = "XY77.P5550001" }),
            Ev("b3", "PALLET_BIND", new { tag = "AIS-AAC-RW-02336-0000099", card = "RW2337.P5550003" }));
        Assert.Equal("APPLIED", b["b1"].Item1);
        Assert.Contains("locked", b["b2"].Item2);
        Assert.Contains("already bound", b["b3"].Item2);

        // console: confirm with plant changed, reject the typo
        var cf = await Send(HttpMethod.Post, "/api/v1/card-pallets/confirm", new { items = new[] { new { pallet_no = "AAC-RW2337", home_plant = "ASP", pallet_type = "RW" } } }, hht: false);
        Assert.Equal(HttpStatusCode.OK, cf.StatusCode);
        Assert.Equal(("CARD", "ASP"), (P("AAC-RW2337").RegState, P("AAC-RW2337").HomePlant));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/v1/card-pallets/reject", new { pallet_nos = new[] { "AAC-RW23360" }, reason = "" }, hht: false)).StatusCode);
        await Send(HttpMethod.Post, "/api/v1/card-pallets/reject", new { pallet_nos = new[] { "AAC-RW23360" }, reason = "typo of RW2336" }, hht: false);
        Assert.Equal(("REJECTED", "DISCONTINUED"), (P("AAC-RW23360").RegState, P("AAC-RW23360").Status));
        var c7 = await Push(Ev("c7", "PALLET_MOVE", new { scanned = "RW2337.P5550009", to_zone = "FGWH", strict = true }));
        Assert.Equal("APPLIED", c7["c7"].Item1);                                     // card scans keep working after confirmation

        // unbind: admin only, with a reason
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/v1/pallets/AAC-RW2336/unbind", new { reason = " " }, hht: false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/v1/pallets/AAC-RW2336/unbind", new { reason = "label damaged" }, hht: false)).StatusCode);
        a = P("AAC-RW2336");
        Assert.Equal(("CARD", null), (a.RegState, a.CurrentTag));

        var mig = (await J(await Send(HttpMethod.Get, "/api/v1/reports/qr-migration", hht: false))).EnumerateArray().ToDictionary(x => x.GetProperty("plant").GetString()!);
        Assert.Equal(1, mig["AAC"].GetProperty("qr_tracked").GetInt32());        // XY77
        Assert.Equal(1, mig["AAC"].GetProperty("card_only").GetInt32());         // RW2336 after unbind
        Assert.False(mig.ContainsKey("ASP"));                                      // this user works for AAC: other plants not shown
    }
}
