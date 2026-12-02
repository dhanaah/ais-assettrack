using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Vehicle loading against the GCS, PDI block, auto finish, challan, signed gate QR. Developed by RYZ Systems</summary>
public class LoadingTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atl_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public LoadingTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", "secret-secret-secret-secret-secret-40ch!");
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

    async Task Login()
    {
        var t = (await J(await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@123" }))).GetProperty("token").GetString();
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password") { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
        r.Headers.Authorization = new("Bearer", t);
        tok = (await J(await c.SendAsync(r))).GetProperty("token").GetString()!;
    }
    async Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null, bool hht = true)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
        r.Headers.Add("x-plant", "AAC");
        if (hht) { r.Headers.Add("x-device", "HHT"); r.Headers.Add("x-device-id", "HHT-07"); }
        if (body != null) r.Content = JsonContent.Create(body);
        return await c.SendAsync(r);
    }
    async Task Bench(string c2)
    {
        using var s = app.Services.CreateScope();
        var t = new JsonObject { ["dispatches"] = new JsonArray(new JsonObject { ["id"] = "31", ["customer_code"] = "HMIL", ["vehicle"] = "TN01AB1234", ["sent_at"] = DateTime.Now.ToString("s") }) };
        var picks = new Dictionary<string, JsonArray> { ["31"] = new(
            new JsonObject { ["picked_lpn"] = "RW-1.P1026000001", ["item_code"] = "P1", ["qty"] = 45, ["pdi_status"] = "Accepted" },
            new JsonObject { ["picked_lpn"] = "RW-2.P1026000002", ["item_code"] = "P1", ["qty"] = 45, ["pdi_status"] = c2 }) };
        await s.ServiceProvider.GetRequiredService<BenchPull>().Pull(new FakeBench(t, picks));
    }
    static string Qr(int n) => $"{{\"uniquePalletID\":\"AIS-AAC-RW-0000{n}-000000{n}\",\"ownerPlant\":\"AAC\",\"palletType\":\"RW\",\"mfgDate\":\"2026-08-27\"}}";

    [Fact]
    public void Amount_in_words_indian() =>
        Assert.Equal("Three Lakh Sixty Four Thousand Two Hundred Ninety Four and paise Ninety One only", AssetTrack.Api.Documents.Mm.AmountInWords(364294.91));

    [Fact]
    public void Gate_qr_signature_same_as_python() => Assert.Equal("EE4F4F1B", Loading.Sig("AIS1|GCS|X", "secret"));

    [Fact]
    public async Task Load_vehicle_hold_blocks_then_finishes_with_challan_and_qr()
    {
        await Login();
        await Bench("Hold");
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(
            "GATE_PASS_NUMBER,VEHICLE_NUM,CUSTOMER_NAME,INVOICE_NO,ITEM_CODE,LINE_QUANTITY,LPN_NUMBER\n" +
            "FGCHN2627/70,TN01AB1234,ACME LTD,8001,P1,45,RW-1.P1026000001\nFGCHN2627/70,TN01AB1234,ACME LTD,8001,P1,45,RW-2.P1026000002\n")), "file", "g.csv" },
            { new StringContent("AAC"), "plant" } };
        var up = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/upload") { Content = form }; up.Headers.Authorization = new("Bearer", tok);
        (await c.SendAsync(up)).EnsureSuccessStatusCode();
        const string no = "GCS-AAC-FGCHN262770";

        Assert.Contains("only from the HHT", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(1) }, hht: false))).GetProperty("detail").GetString());
        Assert.Contains("not the pallet card", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = "P1026000001" }))).GetProperty("detail").GetString());
        Assert.Contains("NOT in GCS", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(9) }))).GetProperty("detail").GetString());

        var r1 = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(1) }));    // new label: registered + loaded
        Assert.Equal(1, r1.GetProperty("loaded").GetInt32());
        Assert.Equal(2, r1.GetProperty("expected").GetInt32());
        Assert.False(r1.GetProperty("pdi_ok").GetBoolean());

        var hold = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(2) }));
        Assert.Contains("PDI HOLD (rework)", hold.GetProperty("detail").GetString());

        await Bench("Accepted");                                    // Bench accepts the card
        var r2 = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(2) }));
        Assert.True(r2.GetProperty("finished").GetBoolean());
        Assert.Equal("APPROVED", r2.GetProperty("status").GetString());
        Assert.Equal("AAC/00001", r2.GetProperty("challan_no").GetString());
        Assert.StartsWith("AIS1|GCS|FGCHN2627/70|AAC|", r2.GetProperty("gcs_qr").GetString());
        var dup = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/load", new { scanned = Qr(2) }));
        Assert.True(dup.GetProperty("duplicate").GetBoolean());

        // gate pass PDF with the QR, saved for the build artifacts
        var pdf = await Send(HttpMethod.Get, $"/api/v1/picklists/{no}/gcs.pdf", hht: false);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Directory.CreateDirectory("pdf-out"); File.WriteAllBytes("pdf-out/gate_pass_sample.pdf", bytes);
        foreach (var (route, file) in new[] { ("challan.pdf", "challan_sample.pdf"), ("pdi-sheet.pdf", "pdi_sheet_sample.pdf") })
        {
            var d = await Send(HttpMethod.Get, $"/api/v1/picklists/{no}/{route}", hht: false);
            Assert.Equal("application/pdf", d.Content.Headers.ContentType!.MediaType);
            var b = await d.Content.ReadAsByteArrayAsync();
            Assert.StartsWith("%PDF", Encoding.ASCII.GetString(b, 0, 4));
            File.WriteAllBytes("pdf-out/" + file, b);
        }

        // reprint on the plant printer (RAW 9100): a fake network printer receives the gate pass and the challan
        var lsn = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); lsn.Start();
        var port = ((System.Net.IPEndPoint)lsn.LocalEndpoint).Port;
        using (var s0 = app.Services.CreateScope())
        {
            var db0 = s0.ServiceProvider.GetRequiredService<AppDb>();
            var pl = (await db0.Plants.FindAsync("AAC"))!; pl.GcsPrintMode = "RAW9100"; pl.GcsPrinter = $"127.0.0.1:{port}"; await db0.SaveChangesAsync();
        }
        var pr = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/gcs-print", new { }, hht: false));
        Assert.StartsWith("queued on 127.0.0.1", pr.GetProperty("print").GetString());
        for (var jobs = 0; jobs < 2; jobs++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var cl = await lsn.AcceptTcpClientAsync(cts.Token);
            using var ms = new MemoryStream(); await cl.GetStream().CopyToAsync(ms, cts.Token);
            Assert.StartsWith("%PDF", Encoding.ASCII.GetString(ms.ToArray(), 0, 4));
        }
        lsn.Stop();
        using (var s1 = app.Services.CreateScope())
        {
            var db1 = s1.ServiceProvider.GetRequiredService<AppDb>();
            for (var w = 0; w < 50 && await db1.IntegrationLogs.CountAsync(x => x.System == "PRINT") < 2; w++) await Task.Delay(200);
            Assert.Equal(2, await db1.IntegrationLogs.CountAsync(x => x.System == "PRINT" && x.Ok == 1));
            var pl = (await db1.Plants.FindAsync("AAC"))!; pl.GcsPrintMode = "OFF"; await db1.SaveChangesAsync();
        }

        // OUT gate: GCS QR refused, challan accepted once, pallets go AT_CUSTOMER
        Assert.Contains("scan the CHALLAN QR, not the GCS", (await J(await Send(HttpMethod.Post, "/api/v1/gate-out/scan", new { scanned = r2.GetProperty("gcs_qr").GetString() }))).GetProperty("detail").GetString());
        var go = await J(await Send(HttpMethod.Post, "/api/v1/gate-out/scan", new { scanned = "CHL|AAC/00001" }));
        Assert.Equal("DISPATCHED", go.GetProperty("status").GetString());
        Assert.Contains("not approved", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/gate-out", new { scanned = "AAC/00001" }))).GetProperty("detail").GetString());
        using var sc = app.Services.CreateScope();
        var pal = await sc.ServiceProvider.GetRequiredService<AppDb>().Pallets.FindAsync("AIS-AAC-RW-00001-0000001");
        Assert.Equal("AT_CUSTOMER", pal!.Status);
    }
}
