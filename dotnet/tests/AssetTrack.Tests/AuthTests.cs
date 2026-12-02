using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Phase 1 foundation checks - same behaviour as the Python server. Developed by RYZ Systems</summary>
public class AuthTests : IDisposable
{
    const string Secret = "SSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSSS";            // 40 x 'S', same as used for the Python token below
    // made by the PYTHON server code (bcrypt + PyJWT): password Python@1234, user id 50, valid to 2099
    const string PyHash = "$2b$12$3W2Rhc2cJkgVeFQvFxhNeedm8zqoYKP93dw0mkOWtpfH9JVbuhqIu";
    const string PyToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJweS51c2VyIiwidWlkIjo1MCwiZXhwIjo0MDcwOTA4ODAwLCJwdiI6Ikg5SlZidWhxSXUifQ.0TZI7ct7k1tv-vDrr9-bh8CzpwyFIfoD7kFI_mgAOPQ";

    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"at_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;

    public AuthTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", Secret);
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Plants.Add(new Plant { Code = "ASP", Name = "Pune" });
        db.Users.Add(new User { Id = 50, UserId = "py.user", FullName = "Python user", PlantCode = "AAC", PasswordHash = PyHash,
            MustChangePw = false, Roles = [new UserRole { RoleCode = "FGWH" }] });
        db.SaveChanges();
    }

    public void Dispose() { c.Dispose(); app.Dispose(); try { File.Delete(dbFile); } catch { } }

    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    async Task<HttpResponseMessage> Login(string u, string p, string? dev = null, string? ver = null) =>
        await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = u, password = p, device_id = dev, app_version = ver });

    [Fact]
    public async Task Health_says_ok_and_RYZ()
    {
        var j = await J(await c.GetAsync("/api/v1/health"));
        Assert.Equal("ok", j.GetProperty("db").GetString());
        Assert.Equal("Developed by RYZ Systems", j.GetProperty("developer").GetString());
    }

    [Fact]
    public async Task Python_password_hash_signs_in_and_reply_has_HHT_fields()
    {
        var r = await Login("PY.USER ", "Python@1234");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await J(r);
        foreach (var f in new[] { "token", "user_id", "name", "plant", "plants", "roles", "perms", "supervisor", "must_change_pw", "server_version", "min_client", "picklist_source" })
            Assert.True(j.TryGetProperty(f, out _), $"login reply has {f}");
        Assert.Contains("DOCK_SCAN", j.GetProperty("perms").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Python_token_works_on_dotnet()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        req.Headers.Authorization = new("Bearer", PyToken);
        var r = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("py.user", (await J(r)).GetProperty("user_id").GetString());
    }

    [Fact]
    public async Task Wrong_password_401_with_detail_and_lock_after_5()
    {
        for (var i = 0; i < 5; i++)
        {
            var r = await Login("py.user", "bad");
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("Invalid user or password", (await J(r)).GetProperty("detail").GetString());
        }
        Assert.Equal((HttpStatusCode)423, (await Login("py.user", "Python@1234")).StatusCode);
    }

    [Fact]
    public async Task Old_HHT_gets_426()
    {
        var r = await Login("py.user", "Python@1234", "HHT-1", "1.0.0");
        Assert.Equal((HttpStatusCode)426, r.StatusCode);
    }

    [Fact]
    public async Task New_console_page_opens()
    {
        var r = await c.GetAsync("/app/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("AssetTrack", await r.Content.ReadAsStringAsync());
        foreach (var u in new[] { "/", "/classic" })            // new console at /, classic kept at /classic
        {
            var x = await c.GetAsync(u);
            Assert.Equal(HttpStatusCode.OK, x.StatusCode);
            Assert.Contains("AssetTrack", await x.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Web_console_login_without_app_version_is_allowed()
    {
        var r = await Login("py.user", "Python@1234", "WEB", null);   // the web console sends device_id WEB and no app_version (as Python: no version = ok)
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task Admin_must_change_password_first_then_old_token_stops()
    {
        var t = (await J(await Login("admin", "Admin@123"))).GetProperty("token").GetString();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/plants"); req.Headers.Authorization = new("Bearer", t);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(req)).StatusCode);        // plants list allowed before the change
        var ch = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "short" }) };
        ch.Headers.Authorization = new("Bearer", t);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(ch)).StatusCode);
        ch = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
        ch.Headers.Authorization = new("Bearer", t);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(ch)).StatusCode);
        var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me"); me.Headers.Authorization = new("Bearer", t);
        var r = await c.SendAsync(me);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("Password changed - login again", (await J(r)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Plant_user_sees_only_own_plant_and_x_plant_is_checked()
    {
        var t = (await J(await Login("py.user", "Python@1234"))).GetProperty("token").GetString();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/plants"); req.Headers.Authorization = new("Bearer", t);
        var list = (await J(await c.SendAsync(req))).EnumerateArray().Select(x => x.GetProperty("code").GetString()).ToList();
        Assert.Equal(["AAC"], list);
        req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/plants"); req.Headers.Authorization = new("Bearer", t);
        req.Headers.Add("x-plant", "ASP");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Ticket_only_opens_GET_links()
    {
        var t = (await J(await Login("py.user", "Python@1234"))).GetProperty("token").GetString();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/ticket"); req.Headers.Authorization = new("Bearer", t);
        var tk = (await J(await c.SendAsync(req))).GetProperty("ticket").GetString();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/plants?tok={tk}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync($"/api/v1/auth/me?tok={tk}")).StatusCode);
    }
}
