using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Phase 1 masters - same rules as masters.py. Developed by RYZ Systems</summary>
public class MasterTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atm_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public MasterTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('K', 40));
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Customers.Add(new Customer { Code = "1234", Name = "Hyundai", PlantCode = "AAC", BenchCode = "HMIL", FromBench = true });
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
    public async Task Roles_list_has_all_perms_and_13_roles()
    {
        await Admin();
        var j = await J(await Send(HttpMethod.Get, "/api/v1/roles"));
        Assert.Equal(13, j.GetProperty("roles").GetArrayLength());
        Assert.Contains("GCS_LINK_APPROVE", j.GetProperty("perms").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Customer_staff_by_bench_code_and_clear_errors()
    {
        await Admin();
        var ok = await Send(HttpMethod.Post, "/api/v1/users", new { user_id = "Hmil.Staff", full_name = "x", plant_code = "AAC", customer_code = "hmil", roles = new[] { "CUST_STAFF" }, password = "Cust@1234" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var users = await J(await Send(HttpMethod.Get, "/api/v1/users"));
        var u = users.EnumerateArray().First(x => x.GetProperty("user_id").GetString() == "hmil.staff");
        Assert.Equal("1234", u.GetProperty("customer_code").GetString());
        Assert.False(u.TryGetProperty("password_hash", out _));
        var bad = await Send(HttpMethod.Post, "/api/v1/users", new { user_id = "x", full_name = "x", plant_code = "AAC", customer_code = "NOPE", roles = new[] { "CUST_STAFF" }, password = "Cust@1234" });
        Assert.Contains("not a customer of plant AAC", (await J(bad)).GetProperty("detail").GetString());
        var noplant = await Send(HttpMethod.Post, "/api/v1/users", new { user_id = "y", full_name = "y", roles = new[] { "FGWH" }, password = "Cust@1234" });
        Assert.Equal("Plant_Code required for plant roles", (await J(noplant)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Bench_customer_keeps_locked_fields_but_takes_mail_ids()
    {
        await Admin();
        var r = await J(await Send(HttpMethod.Post, "/api/v1/customers", new { code = "1234", plant_code = "AAC", name = "CHANGED", email_to = "a@b.c", holding_limit_days = 15 }));
        Assert.Equal("Hyundai", r.GetProperty("name").GetString());
        Assert.Equal("a@b.c", r.GetProperty("email_to").GetString());
        Assert.Equal(15, r.GetProperty("holding_limit_days").GetInt32());
        var audit = await J(await Send(HttpMethod.Get, "/api/v1/audit"));
        Assert.Contains("CUSTOMER_UPSERT", audit.EnumerateArray().Select(x => x.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task Plant_upsert_and_gcs_password_never_sent()
    {
        await Admin();
        var r = await J(await Send(HttpMethod.Post, "/api/v1/plants", new { code = "asp", name = "Pune", gcs_password = "secret" }));
        Assert.Equal("ASP", r.GetProperty("code").GetString());
        Assert.True(r.GetProperty("has_password").GetBoolean());
        Assert.False(r.TryGetProperty("gcs_password", out _));
    }
}
