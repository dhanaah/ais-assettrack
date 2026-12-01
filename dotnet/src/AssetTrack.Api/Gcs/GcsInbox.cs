using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Gcs;

/// <summary>GCS inbox settings (settings table, same keys as the Python server).</summary>
public class GcsCfg
{
    public bool Enabled; public string? Host; public int Port = 21; public string? User; public string? Password; public string Folder = "/";
    public string Pattern = @".*\.(json|csv|txt|pdf)$"; public string? DoneFolder; public int IntervalSec = 60; public string? Plant; public bool Tls;
    public static readonly string[] Keys = ["gcs_enabled", "gcs_host", "gcs_port", "gcs_user", "gcs_password", "gcs_folder", "gcs_pattern",
                                            "gcs_done_folder", "gcs_interval_sec", "gcs_plant", "gcs_tls"];

    public static async Task<GcsCfg> Load(AppDb db)
    {
        var s = await db.Settings.Where(x => Keys.Contains(x.Key)).ToDictionaryAsync(x => x.Key, x => x.Value);
        string? V(string k) => s.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : null;
        return new GcsCfg
        {
            Enabled = V("gcs_enabled") == "1", Tls = V("gcs_tls") == "1", Host = V("gcs_host"), User = V("gcs_user"), Password = V("gcs_password"),
            Port = int.TryParse(V("gcs_port"), out var p) ? p : 21, IntervalSec = Math.Max(15, int.TryParse(V("gcs_interval_sec"), out var i) ? i : 60),
            Pattern = V("gcs_pattern") ?? @".*\.(json|csv|txt|pdf)$", Folder = V("gcs_folder") ?? "/", DoneFolder = V("gcs_done_folder"), Plant = V("gcs_plant")
        };
    }

    public GcsCfg ForPlant(Plant pl)
    {
        var c = (GcsCfg)MemberwiseClone();
        if (!string.IsNullOrEmpty(pl.GcsFolder)) c.Folder = pl.GcsFolder;
        if (!string.IsNullOrEmpty(pl.GcsDoneFolder)) c.DoneFolder = pl.GcsDoneFolder;
        if (!string.IsNullOrEmpty(pl.GcsHost)) c.Host = pl.GcsHost;
        if (pl.GcsPort is int port) c.Port = port;
        if (!string.IsNullOrEmpty(pl.GcsUser)) c.User = pl.GcsUser;
        if (!string.IsNullOrEmpty(pl.GcsPassword)) c.Password = pl.GcsPassword;
        return c;
    }
}

/// <summary>Where files come from: the FTP server, or a fake in tests.</summary>
public interface IGcsSource
{
    Task<List<(string Name, byte[] Data)>> Fetch(GcsCfg cfg, Regex pattern);
    Task Done(GcsCfg cfg, IEnumerable<string> names);
}

/// <summary>FTP / FTPS with clear messages (same wording as server 1.37.5).</summary>
public class FtpSource(ILogger<FtpSource> log) : IGcsSource
{
    AsyncFtpClient? client;

    async Task<AsyncFtpClient> Connect(GcsCfg cfg)
    {
        if (string.IsNullOrEmpty(cfg.Host)) throw new InvalidOperationException("GCS inbox not configured (FTP host)");
        var user = cfg.User ?? "anonymous";
        var c = new AsyncFtpClient(cfg.Host, user, cfg.Password ?? "", cfg.Port);
        c.Config.ConnectTimeout = 20000; c.Config.ReadTimeout = 20000; c.Config.DataConnectionConnectTimeout = 20000;
        if (cfg.Tls) { c.Config.EncryptionMode = FtpEncryptionMode.Explicit; c.ValidateCertificate += (_, e) => e.Accept = true; }
        await Map(cfg, user, async () => { try { await c.Connect(); } catch { c.Dispose(); throw; } });
        return c;
    }

    static async Task Map(GcsCfg cfg, string user, Func<Task> connect)
    {
        try { await connect(); }
        catch (FtpSecurityNotAvailableException e)
        { throw new InvalidOperationException($"FTP server {cfg.Host} does not accept FTPS (it answered '{Trim(e.InnerException?.Message ?? e.Message)}') - untick FTPS (TLS), Save and read again"); }
        catch (FtpAuthenticationException e) when (cfg.Tls && !e.Message.Contains("Login", StringComparison.OrdinalIgnoreCase) || cfg.Tls && e.CompletionCode == "530" && e.Message.Contains("USER and PASS"))
        { throw new InvalidOperationException($"FTP server {cfg.Host} does not accept FTPS (it answered '{Trim(e.Message)}') - untick FTPS (TLS), Save and read again"); }
        catch (FtpAuthenticationException e)
        { throw new InvalidOperationException($"FTP login refused for user '{user}' on {cfg.Host} ('{Trim(e.Message)}') - check user and password (retype the password and Save)"); }
        catch (FtpCommandException e) when (cfg.Tls)
        { throw new InvalidOperationException($"FTP server {cfg.Host} does not accept FTPS (it answered '{Trim(e.Message)}') - untick FTPS (TLS), Save and read again"); }
    }
    static string Trim(string s) => s.Length > 60 ? s[..60] : s;

    public async Task<List<(string, byte[])>> Fetch(GcsCfg cfg, Regex pattern)
    {
        client = await Connect(cfg);
        var outp = new List<(string, byte[])>();
        foreach (var n in await client.GetNameListing(cfg.Folder))
        {
            var leaf = n.Split('/')[^1];
            if (!pattern.IsMatch(leaf)) continue;
            var path = n.Contains('/') ? n : cfg.Folder.TrimEnd('/') + "/" + n;
            outp.Add((path, await client.DownloadBytes(path, CancellationToken.None)));
        }
        return outp;
    }

    public async Task Done(GcsCfg cfg, IEnumerable<string> names)
    {
        if (client is null) return;
        foreach (var n in names)
            try
            {
                if (!string.IsNullOrEmpty(cfg.DoneFolder)) await client.MoveFile(n, cfg.DoneFolder.TrimEnd('/') + "/" + n.Split('/')[^1], FtpRemoteExists.Overwrite);
                else await client.DeleteFile(n);
            }
            catch (Exception e) { log.LogWarning("GCS move {N}: {E}", n, e.Message); }
        try { await client.Disconnect(); } catch { }
        client.Dispose(); client = null;
    }
}

public class PullState
{
    public DateTime? last_run { get; set; }
    public DateTime? last_ok { get; set; }
    public string? last_error { get; set; }
    public int files { get; set; }
    public int created { get; set; }
    public int updated { get; set; }
    public int skipped { get; set; }
    public int cancelled { get; set; }
}

/// <summary>pull(): every plant with its own folder (or the shared folder for the plant set on the page). Developed by RYZ Systems</summary>
public class GcsInbox(AppDb db, GcsApply apply, IGcsSource src, ILogger<GcsInbox> log)
{
    public static readonly PullState State = new();
    public static readonly ConcurrentDictionary<string, PullState> PlantState = new();

    public async Task<List<Plant>> FtpPlants() =>
        (await db.Plants.Where(x => x.GcsFolder != null).ToListAsync()).Where(p => !string.IsNullOrEmpty(p.GcsFolder) && p.GcsEnabled == true).ToList();

    public async Task<Dictionary<string, object?>> Pull(string? plant = null)
    {
        var cfg = await GcsCfg.Load(db);
        if (plant != null)
        {
            var pl = await db.Plants.FindAsync(plant.ToUpperInvariant()) ?? throw new InvalidOperationException($"Unknown plant {plant}");
            return ToDict(await PullOne(pl.Code, string.IsNullOrEmpty(pl.GcsFolder) ? cfg : cfg.ForPlant(pl)));
        }
        var plants = await FtpPlants();
        if (plants.Count == 0)
        {
            var code = (cfg.Plant ?? "").ToUpperInvariant();
            if (await db.Plants.FindAsync(code) is null)
                throw new InvalidOperationException($"Set the GCS FTP folder per plant (or the AIS plant for the shared folder; now '{(code.Length > 0 ? code : "-")}')");
            return ToDict(await PullOne(code, cfg));
        }
        var tot = new Dictionary<string, object?> { ["files"] = 0, ["created"] = 0, ["updated"] = 0, ["skipped"] = 0, ["cancelled"] = 0 };
        var per = new Dictionary<string, object?>();
        foreach (var pl in plants)
        {
            try
            {
                var r = await PullOne(pl.Code, cfg.ForPlant(pl)); per[pl.Code] = ToDict(r);
                foreach (var k in new[] { "files", "created", "updated", "skipped", "cancelled" }) tot[k] = (int)tot[k]! + (int)ToDict(r)[k]!;
            }
            catch (Exception e) { PlantState.GetOrAdd(pl.Code, _ => new()).last_error = Cut(e.Message, 300); per[pl.Code] = new { error = Cut(e.Message, 200) }; }
        }
        tot["plants"] = per;
        return tot;
    }

    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;
    static Dictionary<string, object?> ToDict(PullState r) => new()
    { ["files"] = r.files, ["created"] = r.created, ["updated"] = r.updated, ["skipped"] = r.skipped, ["cancelled"] = r.cancelled };

    async Task<PullState> PullOne(string plant, GcsCfg cfg)
    {
        var st = PlantState.GetOrAdd(plant, _ => new());
        State.last_run = st.last_run = DateTime.UtcNow;
        var pat = new Regex(cfg.Pattern, RegexOptions.IgnoreCase);
        var files = await src.Fetch(cfg, pat);
        int created = 0, updated = 0, skipped = 0, cancelled = 0; string? err = null;
        var done = new List<string>();
        foreach (var (name, data) in files)
        {
            var leaf = name.Split('/')[^1];
            await using var tx = await db.Database.BeginTransactionAsync();       // one bad file never leaves a half-written sheet
            try
            {
                foreach (var (head, items) in GcsReader.GroupRows(GcsReader.ParseFile(leaf, data)))
                {
                    var (what, _) = await apply.Apply(plant, head, leaf, items);
                    created += what == "created" ? 1 : 0; updated += what == "updated" ? 1 : 0;
                    skipped += what == "skipped" ? 1 : 0; cancelled += what == "cancelled" ? 1 : 0;
                    await db.SaveChangesAsync();
                }
                await tx.CommitAsync(); done.Add(name);
            }
            catch (Exception e)
            {
                await tx.RollbackAsync(); db.ChangeTracker.Clear();
                log.LogWarning("GCS file {N}: {E}", leaf, e.Message); err = Cut($"{leaf}: {e.Message}", 300);
            }
        }
        await src.Done(cfg, done);
        var res = new PullState { files = files.Count, created = created, updated = updated, skipped = skipped, cancelled = cancelled,
                                  last_ok = DateTime.UtcNow, last_error = err, last_run = st.last_run };
        PlantState[plant] = res;
        State.files = res.files; State.created = created; State.updated = updated; State.skipped = skipped; State.cancelled = cancelled;
        State.last_ok = res.last_ok; State.last_error = err;
        return res;
    }
}

/// <summary>Background job: reads the GCS folders at the interval set on the page (min 15 s).</summary>
public class GcsScheduler(IServiceScopeFactory scopes, ILogger<GcsScheduler> log, IConfiguration cfg) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (cfg["AssetTrack:GcsScheduler"] == "0") return;
        await Task.Delay(TimeSpan.FromSeconds(10), stop);
        while (!stop.IsCancellationRequested)
        {
            var wait = 60;
            try
            {
                using var s = scopes.CreateScope();
                var db = s.ServiceProvider.GetRequiredService<AppDb>();
                var c = await GcsCfg.Load(db);
                var inbox = s.ServiceProvider.GetRequiredService<GcsInbox>();
                if (c.Enabled || (await inbox.FtpPlants()).Count > 0) await inbox.Pull();
                wait = c.IntervalSec;
            }
            catch (Exception e) { GcsInbox.State.last_error = e.Message.Length > 300 ? e.Message[..300] : e.Message; log.LogWarning("gcs pull: {E}", e.Message); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(15, wait)), stop);
        }
    }
}
