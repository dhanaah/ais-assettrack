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
    Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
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
}
