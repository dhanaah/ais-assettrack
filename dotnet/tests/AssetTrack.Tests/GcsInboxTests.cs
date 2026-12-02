using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssetTrack.Tests;

class FakeSource : IGcsSource
{
    public static List<(string, byte[])> Files = [];
    public static List<string> DoneNames = [];
    public Task<List<(string Name, byte[] Data)>> Fetch(GcsCfg cfg, Regex p) => Task.FromResult(Files.Where(f => p.IsMatch(f.Item1)).ToList());
    public Task Done(GcsCfg cfg, IEnumerable<string> names) { DoneNames.AddRange(names); return Task.CompletedTask; }
}

/// <summary>GCS FTP inbox: per-plant folders, bad file kept, clear FTP messages. Developed by RYZ Systems</summary>
public class GcsInboxTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"ati_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public GcsInboxTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('I', 40));
            b.UseSetting("AssetTrack:GcsScheduler", "0");
            b.ConfigureServices(s => { s.RemoveAll<IGcsSource>(); s.AddScoped<IGcsSource, FakeSource>(); });
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai", GcsPlantName = "Chennai" });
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
    public async Task Plant_folder_pull_reads_good_file_and_keeps_bad_one()
    {
        await Admin();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/plant", new { plant = "AAC", gcs_enabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/plant", new { plant = "AAC", gcs_enabled = true, gcs_folder = "/oracle/chn/GCS" })).StatusCode);
        FakeSource.DoneNames.Clear();
        FakeSource.Files = [("/oracle/chn/GCS/good.csv", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "FGCHN2627_9671.csv"))),
                            ("/oracle/chn/GCS/bad.json", Encoding.UTF8.GetBytes("{ not json")), ("/oracle/chn/GCS/readme.doc", [1])];
        var r = await J(await Send(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/pull"));
        Assert.Equal(2, r.GetProperty("files").GetInt32());                        // .doc not in the pattern
        Assert.Equal(1, r.GetProperty("created").GetInt32());
        Assert.Equal(["/oracle/chn/GCS/good.csv"], FakeSource.DoneNames);         // bad file stays on the FTP
        var st = await J(await Send(HttpMethod.Get, "/api/v1/integrations/gcs-inbox"));
        Assert.Contains("bad.json", st.GetProperty("plants")[0].GetProperty("status").GetProperty("last_error").GetString());
    }

    // ---- a tiny FTP server answering like vsftpd without SSL (AUTH TLS -> 530) ----
    static (int Port, CancellationTokenSource Stop) FakeFtp()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var acc = await l.AcceptTcpClientAsync(cts.Token);
                _ = Task.Run(async () => { using var cl = acc;
                var st = cl.GetStream(); var rd = new StreamReader(st); var wr = new StreamWriter(st) { AutoFlush = true, NewLine = "\r\n" };
                await wr.WriteLineAsync("220 vsFTPd");
                string? line;
                while ((line = await rd.ReadLineAsync()) != null)
                {
                    if (line.StartsWith("AUTH")) await wr.WriteLineAsync("530 Please login with USER and PASS.");
                    else if (line.StartsWith("USER")) await wr.WriteLineAsync("331 Please specify the password.");
                    else if (line.StartsWith("PASS")) await wr.WriteLineAsync(line == "PASS good" ? "230 Login successful." : "530 Login incorrect.");
                    else if (line.StartsWith("QUIT")) { await wr.WriteLineAsync("221 bye"); break; }
                    else if (line.StartsWith("FEAT")) await wr.WriteLineAsync("211 End");
                    else if (line.StartsWith("PWD")) await wr.WriteLineAsync("257 \"/\"");
                    else await wr.WriteLineAsync("200 OK");
                }
                });
            }
        });
        return (((IPEndPoint)l.LocalEndpoint).Port, cts);
    }

    [Fact]
    public async Task Ftps_on_plain_server_and_wrong_password_give_clear_messages()
    {
        var (port, stop) = FakeFtp();
        var src = new FtpSource(NullLogger<FtpSource>.Instance);
        var pat = new Regex(".*");
        var e1 = await Assert.ThrowsAsync<InvalidOperationException>(() => src.Fetch(new GcsCfg { Host = "127.0.0.1", Port = port, User = "gcs", Password = "good", Tls = true }, pat));
        Assert.Contains("untick FTPS", e1.Message);
        var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => src.Fetch(new GcsCfg { Host = "127.0.0.1", Port = port, User = "gcs", Password = "bad" }, pat));
        Assert.Contains("check user and password", e2.Message);
        stop.Cancel();
    }
}
