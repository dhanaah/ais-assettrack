using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Return slips: Option B at the IN gate, Option A gate-in by signed QR, IN-gate register, close rules. Developed by RYZ Systems</summary>
public class ReturnTests : IDisposable
{
    const string Secret = "RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR";
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atr_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public ReturnTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", Secret);
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0");
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Customers.Add(new Customer { Code = "5501", PlantCode = "AAC", Name = "Kia" });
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
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        var u = db.Users.Single(x => x.UserId == "admin"); u.SupervisorAllowed = true; u.SupervisorPinHash = AssetTrack.Api.Security.AuthService.HashPw("2468");
        db.SaveChanges();
    }
    Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null, bool hht = true)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
        r.Headers.Add("x-plant", "AAC");
        if (hht) { r.Headers.Add("x-device", "HHT"); r.Headers.Add("x-device-id", "GATE-01"); }
        if (body != null) r.Content = JsonContent.Create(body);
        return c.SendAsync(r);
    }

    [Fact]
    public async Task Option_b_slip_at_the_in_gate()
    {
        await Admin();
        Assert.Contains("photo proof", (await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4 }))).GetProperty("detail").GetString());
        Assert.Contains("AIS plant", (await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "AAC", mode = "B2", declared_qty = 4, doc_photo_count = 1 }))).GetProperty("detail").GetString());
        var sl = await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4, vehicle_no = "tn 01 ab 1", doc_photo_count = 1, doc_total = 5 }));
        var no = sl.GetProperty("slip_no").GetString()!;
        Assert.Equal("AAC-RTS-000001", no);
        Assert.Equal("PENDING_VERIFICATION", sl.GetProperty("status").GetString());
        Assert.StartsWith("GCS-I-AAC-", sl.GetProperty("gcs_in_no").GetString());
        Assert.Contains("says 5", sl.GetProperty("warnings")[0].GetString());
        var ge = await J(await Send(HttpMethod.Get, "/api/v1/gate-entries", hht: false));
        Assert.Equal(("SLIP_B", "PENDING_VERIFICATION"), (ge[0].GetProperty("kind").GetString(), ge[0].GetProperty("yard_status").GetString()));
        // same device number again: the same slip comes back
        var dup = await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4, slip_no = no, doc_photo_count = 1 }));
        Assert.True(dup.GetProperty("duplicate").GetBoolean());
        // close: count 4 but nothing scanned at the yard -> PIN needed
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { })).StatusCode);
        var cl = await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { supervisor_pin = "2468", remarks = "driver count wrong" }));
        Assert.Equal("CLOSED", cl.GetProperty("status").GetString());
        Assert.Contains("Already closed", (await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { supervisor_pin = "2468" }))).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Option_a_slip_needs_the_signed_qr()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.ReturnSlips.Add(new ReturnSlip { SlipNo = "KIA-0007", PlantCode = "AAC", CustomerCode = "5501", Mode = "A", Source = "CUST_HHT", VehicleNo = "TN01AB1", DeclaredQty = 3 });
            db.SaveChanges();
        }
        var body = "AIS1|RS|KIA-0007|AAC|5501|TN01AB1|3|2612011030";
        Assert.Contains("check code invalid", (await J(await Send(HttpMethod.Post, $"/api/v1/slips/{Uri.EscapeDataString(body + "|ABCDEF12")}/gate-in"))).GetProperty("detail").GetString());
        Assert.Contains("scan the QR", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in"))).GetProperty("detail").GetString());
        var qr = body + "|" + Loading.Sig(body, Secret);
        Assert.Contains("Vehicle mismatch", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr, vehicle_no = "TN02X9" }))).GetProperty("detail").GetString());
        var r = await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr, vehicle_no = "tn01 ab1" }));
        Assert.Equal("IN_GATE", r.GetProperty("status").GetString());
        Assert.Contains("Slip is IN_GATE", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr }))).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr }, hht: false)).StatusCode);
    }
}
