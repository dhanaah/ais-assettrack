using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Transporters, pallet types, pallets. Developed by RYZ Systems</summary>
public class PalletTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atp_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public PalletTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('P', 40));
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai", PalletPrefix = "AIS-AAC-" });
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
    Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null, bool hht = false)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
        if (hht) { r.Headers.Add("x-device", "HHT"); r.Headers.Add("x-device-id", "HHT-07"); }
        if (body != null) r.Content = JsonContent.Create(body);
        return c.SendAsync(r);
    }

    [Fact]
    public async Task Pallets_get_numbers_in_order_and_history()
    {
        await Admin();
        var a = await J(await Send(HttpMethod.Post, "/api/v1/pallets", new { home_plant = "aac", pallet_type = "RW" }));
        var b = await J(await Send(HttpMethod.Post, "/api/v1/pallets", new { home_plant = "AAC", pallet_type = "RW" }));
        Assert.Equal("AIS-AAC-000001", a.GetProperty("pallet_no").GetString());
        Assert.Equal("AIS-AAC-000002", b.GetProperty("pallet_no").GetString());
        var dup = await Send(HttpMethod.Post, "/api/v1/pallets", new { pallet_no = "AIS-AAC-000001", home_plant = "AAC" });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);
        var one = await J(await Send(HttpMethod.Get, "/api/v1/pallets/AIS-AAC-000001"));
        Assert.Equal("REGISTER", one.GetProperty("history")[0].GetProperty("event_type").GetString());
        var list = await J(await Send(HttpMethod.Get, "/api/v1/pallets?limit=1&offset=1"));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.Equal("AIS-AAC-000002", list.GetProperty("items")[0].GetProperty("pallet_no").GetString());
        var types = await J(await Send(HttpMethod.Get, "/api/v1/pallet-types"));
        Assert.Equal("RW", types.GetProperty("missing")[0].GetString());
    }

    [Fact]
    public async Task Pallet_type_rules_and_transporter()
    {
        await Admin();
        var neg = await Send(HttpMethod.Post, "/api/v1/pallet-types", new { code = "rw", value = -1 });
        Assert.Equal("Value, size and weight cannot be negative", (await J(neg)).GetProperty("detail").GetString());
        var ok = await J(await Send(HttpMethod.Post, "/api/v1/pallet-types", new { code = "rw", hsn = "4415", value = 2500.0 }));
        Assert.Equal("RW", ok.GetProperty("code").GetString());
        var t = await J(await Send(HttpMethod.Post, "/api/v1/transporters", new { code = "srt", name = "Sri Ragavendra Transport", plant_codes = "AAC" }));
        Assert.Equal("SRT", t.GetProperty("code").GetString());
        Assert.Equal(1, (await J(await Send(HttpMethod.Get, "/api/v1/transporters"))).GetArrayLength());
    }

    [Fact]
    public async Task Tags_and_manual_status()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var u = db.Users.Single(x => x.UserId == "admin"); u.SupervisorAllowed = true; u.SupervisorPinHash = AssetTrack.Api.Security.AuthService.HashPw("4321");
            db.SaveChanges();
        }
        var pal = (await J(await Send(HttpMethod.Post, "/api/v1/pallets", new { home_plant = "AAC", pallet_type = "RW" }))).GetProperty("pallet_no").GetString();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/v1/tag-batches", new { batch_no = "B1", plant_code = "AAC", tag_from = 1001, tag_to = 1005 })).StatusCode);
        Assert.Contains("already exist", (await J(await Send(HttpMethod.Post, "/api/v1/tag-batches", new { batch_no = "B2", plant_code = "AAC", tag_from = 1005, tag_to = 1006 }))).GetProperty("detail").GetString());
        await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/assign-tag", new { tag_no = "1001" });
        var r = await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/assign-tag", new { tag_no = "1002", reason = "DAMAGED TAG" }));
        Assert.Equal("1002", r.GetProperty("current_tag").GetString());
        Assert.Equal("RETIRED", (await J(await Send(HttpMethod.Get, "/api/v1/tags/1001"))).GetProperty("status").GetString());
        Assert.Contains("is ASSIGNED", (await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/assign-tag", new { tag_no = "1002" }))).GetProperty("detail").GetString());
        var b = await J(await Send(HttpMethod.Get, "/api/v1/tag-batches"));
        Assert.Equal(3, b[0].GetProperty("counts").GetProperty("IN_STOCK").GetInt32());
        Assert.Equal(2, (await J(await Send(HttpMethod.Get, "/api/v1/reports/tag-history"))).GetArrayLength());
        Assert.Equal(1, (await J(await Send(HttpMethod.Get, "/api/v1/reports/tag-stock"))).GetProperty("AAC").GetProperty("RETIRED").GetInt32());
        // status: physical changes only from the HHT; AVAILABLE by hand only after repair; discontinue needs the supervisor PIN
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "DAMAGED" })).StatusCode);
        Assert.Equal("DAMAGED", (await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "DAMAGED", remarks = "broken leg" }, hht: true))).GetProperty("status").GetString());
        Assert.Equal("UNDER_REPAIR", (await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "under_repair" }, hht: true))).GetProperty("status").GetString());
        Assert.Contains("manually", (await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "AT_CUSTOMER" }, hht: true))).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "DISCONTINUED", supervisor_pin = "0000" })).StatusCode);
        var d = await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "DISCONTINUED", supervisor_pin = "4321" }));
        Assert.Equal("DISCONTINUED", d.GetProperty("status").GetString());
        Assert.Contains("is DISCONTINUED", (await J(await Send(HttpMethod.Post, $"/api/v1/pallets/{pal}/status", new { status = "AVAILABLE" }, hht: true))).GetProperty("detail").GetString());
    }
}
