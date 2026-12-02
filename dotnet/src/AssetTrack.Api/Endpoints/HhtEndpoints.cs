using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using AssetTrack.Api.Parts;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace AssetTrack.Api.Endpoints;

public record SetPinIn(string pin);

/// <summary>HHT support routes - same as sync.py / auth.py / main.py: reference cache pull, sync monitor, device block, supervisor
/// PIN, app update (newest APK), server setup QR page, scheduler retry hook. Developed by RYZ Systems</summary>
public static class HhtEndpoints
{
    static readonly Dictionary<int, List<DateTime>> SetPinTries = [];
    static readonly string[] OpenPl = ["OPEN", "SO_PENDING", "READY", "PDI_PENDING", "PDI_TXN_PENDING"];
    static readonly string[] LiveLpn = ["AVAILABLE", "RESERVED", "PICKED", "PDI_OK"];

    static object P(Pallet x) => new { pallet_no = x.PalletNo, tag = x.CurrentTag, home = x.HomePlant, type = x.PalletType, status = x.Status, customer = x.CustomerCode,
        picklist = x.PicklistNo, zone = x.Zone, load = x.LoadState, load_ref = x.LoadRef, location = x.LocationPlant };

    static async Task<List<string>> PlantVehicles(AppDb db, string plant)
    {
        var since = DateTime.UtcNow.AddDays(-90); var o = new List<string>();
        void Add(string? v) { v = (v ?? "").ToUpperInvariant().Replace(" ", ""); if (v.Length > 0 && !o.Contains(v)) o.Add(v); }
        foreach (var v in await db.ReturnSlips.Where(s => s.PlantCode == plant && s.VehicleNo != null && s.CreatedAt >= since).OrderByDescending(s => s.CreatedAt).Select(s => s.VehicleNo).Take(300).ToListAsync()) Add(v);
        foreach (var v in await db.PickLists.Where(k => k.PlantCode == plant && k.VehicleNo != null && k.CreatedAt >= since).OrderByDescending(k => k.CreatedAt).Select(k => k.VehicleNo).Take(300).ToListAsync()) Add(v);
        foreach (var t in await db.Transporters.ToListAsync())
        {
            if (t.PlantCodes is { Length: > 0 } pcs && !pcs.Split(';').Select(x => x.Trim()).Contains(plant)) continue;
            foreach (var v in (t.Vehicles ?? "").Replace(',', ';').Split(';')) Add(v);
        }
        return o.Take(400).ToList();
    }

    static string ApkDir(IConfiguration conf, IWebHostEnvironment env) => conf["AssetTrack:ApkDir"] ?? Environment.GetEnvironmentVariable("PALLET_APK_DIR") ?? Path.Combine(env.ContentRootPath, "apk");
    static (Version V, FileInfo F)? LatestApk(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        return new DirectoryInfo(dir).GetFiles("*.apk").Select(f => (m: Regex.Match(f.Name, @"(\d+\.\d+\.\d+)"), f)).Where(x => x.m.Success)
            .Select(x => (V: Version.Parse(x.m.Groups[1].Value), F: x.f)).OrderByDescending(x => x.V).Cast<(Version, FileInfo)?>().FirstOrDefault();
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapGet("/sync/pull", async (DateTime? since, HttpContext ctx, AppDb db, AuthService auth, ServerOptions opt, Wms wms) =>
        {
            var p = await auth.Current(ctx);
            if (!AuthService.ClientOk(ctx.Request.Headers["x-app-version"].ToString(), opt.MinClient))
                throw new ApiError(426, $"This AssetTrack app is too old - install the latest APK from the AssetTrack server (version {opt.MinClient} or newer).");
            var pl = p.Plant ?? throw new ApiError(400, "Only plant users pull");
            var sinceUtc = since?.ToUniversalTime();
            var pq = db.Pallets.Where(x => x.HomePlant == pl || x.LocationPlant == pl);
            if (sinceUtc != null) pq = pq.Where(x => x.UpdatedAt >= sinceUtc);
            var pallets = (await pq.ToListAsync()).Select(P).ToList();
            var lq = db.Lpns.Where(l => l.PlantCode == pl);
            lq = sinceUtc != null ? lq.Where(l => l.UpdatedAt >= sinceUtc) : lq.Where(l => LiveLpn.Contains(l.Status));   // delta: every change; full: live only
            var lpns = (await lq.ToListAsync()).Select(l => (object)new { lpn = l.LpnNo, part = l.PartNo, qty = l.Qty, pallet = l.PalletNo, status = l.Status, reserved_for = l.ReservedFor, picklist = l.PicklistNo }).ToList();
            var openCh = await db.GateEntries.Where(x => x.PlantCode == pl && x.Kind == "CHALLAN" && x.YardClosedAt == null).ToListAsync();
            var inc = new List<string>(); var slips = new List<object>();
            foreach (var ge in openCh)
                if (await db.PickLists.FirstOrDefaultAsync(k => k.ChallanNo == ge.RefNo) is { } k)
                {
                    var lines = await db.PickListLines.Where(l => l.PicklistNo == k.PicklistNo).Select(l => l.PalletNo).ToListAsync();
                    if (k.DispatchType == "STOCK_TRANSFER") inc.AddRange(lines);
                    slips.Add(new { slip_no = ge.RefNo, customer = k.PlantCode, mode = k.DispatchType == "STOCK_TRANSFER" ? "CHM" : "CHL", qty = ge.Qty, status = "IN_GATE", pallets = lines });
                }
            if (inc.Count > 0)            // material coming in from another AIS plant: its pallets and pallet cards for the FGWH / Packing HHT
            {
                var have = (await pq.Select(x => x.PalletNo).ToListAsync()).ToHashSet();
                foreach (var ch in inc.Chunk(1000))
                {
                    pallets.AddRange((await db.Pallets.Where(x => ch.Contains(x.PalletNo)).ToListAsync()).Where(x => !have.Contains(x.PalletNo)).Select(P));
                    lpns.AddRange((await db.Lpns.Where(l => l.PalletNo != null && ch.Contains(l.PalletNo)).ToListAsync())
                        .Select(l => (object)new { lpn = l.LpnNo, part = l.PartNo, qty = l.Qty, pallet = l.PalletNo, status = "INCOMING", reserved_for = (string?)null, picklist = (string?)null }));
                }
            }
            var tags = sinceUtc != null ? [] : (await db.Tags.Where(t => t.PlantCode == pl).ToListAsync()).Select(t => (object)new { tag = t.TagNo, pallet = t.PalletNo, status = t.Status }).ToList();
            var pks = await db.PickLists.Where(k => k.PlantCode == pl && OpenPl.Contains(k.Status)).ToListAsync();
            var nos = pks.Select(k => k.PicklistNo).ToList();
            var scanned = await db.PickListLines.Where(l => nos.Contains(l.PicklistNo)).GroupBy(l => l.PicklistNo).Select(x => new { x.Key, N = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
            var picked = await db.PickListLpns.Where(r => nos.Contains(r.PicklistNo) && (r.PdiResult == null || r.PdiResult == "OK")).GroupBy(r => r.PicklistNo)
                .Select(x => new { x.Key, Q = x.Sum(r => r.Qty) }).ToDictionaryAsync(x => x.Key, x => x.Q);
            var picklists = pks.Select(k => new { picklist_no = k.PicklistNo, customer = k.CustomerCode, type = k.PalletType, qty = k.Qty, status = k.Status, dispatch_type = k.DispatchType,
                part_no = k.PartNo, part_qty = k.PartQty, to_plant = k.ToPlant, source = k.Source, load_point = k.LoadPoint, vehicle_no = k.VehicleNo, gcs_no = k.GcsNo, invoice_no = k.InvoiceNo,
                picked_qty = picked.GetValueOrDefault(k.PicklistNo), scanned = scanned.GetValueOrDefault(k.PicklistNo) });
            foreach (var sl in await db.ReturnSlips.Where(s => s.PlantCode == pl && s.Status != "CLOSED").ToListAsync())
            {
                if (sl.Mode == "A" && sl.Status == "OPEN") continue;          // Option A reaches the yard only after the IN gate
                slips.Insert(0, new
                {
                    slip_no = sl.SlipNo, customer = sl.CustomerCode, mode = sl.Mode, qty = sl.DeclaredQty, status = sl.Status,
                    pallets = await db.ReturnSlipLines.Where(l => l.SlipNo == sl.SlipNo && l.Declared).Select(l => l.PalletNo).ToListAsync(),
                    doc = JsonSerializer.Deserialize<List<string>>(sl.DocPallets ?? "[]"), doc_read = sl.DocReadQty,
                    doc_photos = JsonSerializer.Deserialize<List<string>>(sl.DocPhotos ?? "[]")!.Count,
                    doc_types = JsonSerializer.Deserialize<Dictionary<string, int>>(sl.DocTypes ?? "{}"), doc_total = sl.DocTotal,
                });
            }
            var customers = await db.Customers.Where(c => c.PlantCode == pl && c.Active).Select(c => new { code = c.Code, name = c.Name, return_mode = c.ReturnMode }).ToListAsync();
            var plant = (await db.Plants.FindAsync(pl))!;
            return Results.Ok(new
            {
                server_time = DateTime.UtcNow.ToString("o"), full = since is null,
                plant = new { code = plant.Code, name = plant.Name, accept_other_plant_default = plant.AcceptOtherPlantDefault, challan_source = plant.ChallanSource, wms = await wms.Status(pl) },
                pallets, lpns, tags, picklists, slips, customers, vehicles = await PlantVehicles(db, pl),
            });
        });

        g.MapGet("/sync/monitor", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("AUDIT_LOG") || p.Has("REPORTS_ALL") || p.Has("PLANT_USERS_ADMIN"))) throw new ApiError(403, "Admin only");
            var pl = p.ScopePlant(plant);
            var dq = db.Devices.AsQueryable(); var eq = db.Events.Where(e => e.Status != "APPLIED");
            if (pl != null) { dq = dq.Where(d => d.PlantCode == pl); eq = eq.Where(e => e.PlantCode == pl); }
            return Results.Ok(new
            {
                devices = (await dq.ToListAsync()).Select(d => new { device_id = d.DeviceId, plant = d.PlantCode, last_seen = d.LastSeen, last_user = d.LastUser, app_version = d.AppVersion, pending = d.PendingReported, blocked = d.Blocked }),
                exceptions = (await eq.OrderByDescending(e => e.ReceivedTs).Take(300).ToListAsync()).Select(e => new { event_id = e.EventId, ts = e.ReceivedTs, device = e.DeviceId, user = e.UserId, plant = e.PlantCode, type = e.EventType, status = e.Status, result = e.Result, payload = e.Payload }),
            });
        });

        g.MapPost("/sync/devices/{device_id}/block", async (string device_id, bool? blocked, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("PLANT_USERS_ADMIN");
            var d = await db.Devices.FindAsync(device_id) ?? throw new ApiError(404, "Device not found");
            p.RequirePlant(d.PlantCode);
            d.Blocked = blocked ?? true; await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, blocked = d.Blocked });
        });

        g.MapPost("/auth/set-pin", async (SetPinIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var u = (await db.Users.FindAsync(p.User.Id))!;
            if (!u.SupervisorAllowed) throw new ApiError(403, "Not a supervisor");
            lock (SetPinTries)                     // stops trying PIN after PIN to find other supervisors' PINs
            {
                var now = DateTime.UtcNow; var tries = SetPinTries.GetValueOrDefault(u.Id, []).Where(t => (now - t).TotalMinutes < 10).ToList();
                if (tries.Count >= 5) throw new ApiError(429, "Too many PIN changes - try again in 10 minutes");
                tries.Add(now); SetPinTries[u.Id] = tries;
            }
            var pin = body.pin ?? "";
            if (pin.Length < 6 || !pin.All(char.IsDigit)) throw new ApiError(400, "PIN must be at least 6 digits");
            if (pin.Distinct().Count() < 3 || "01234567890".Contains(pin) || "09876543210".Contains(pin)) throw new ApiError(400, "PIN too simple - avoid repeated or running digits");
            foreach (var o in await db.Users.Where(x => x.SupervisorAllowed && x.Active && x.Id != u.Id && (u.PlantCode == null || x.PlantCode == u.PlantCode || x.PlantCode == null)).ToListAsync())
                if (o.SupervisorPinHash != null && AuthService.CheckPw(pin, o.SupervisorPinHash)) throw new ApiError(400, "PIN not accepted - choose a different PIN");
            u.SupervisorPinHash = AuthService.HashPw(pin);
            auth.Audit(p, "SET_PIN", "user", u.UserId, ctx); await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/app/latest", (IConfiguration conf, IWebHostEnvironment env, ServerOptions opt) =>
        {
            var b = LatestApk(ApkDir(conf, env));
            if (b is null) return Results.Ok(new { version = (string?)null, min_client = opt.MinClient });
            return Results.Ok(new { version = b.Value.V.ToString(3), file = b.Value.F.Name, url = $"/apk/{b.Value.F.Name}", size = b.Value.F.Length, min_client = opt.MinClient });
        });

        app.MapGet("/apk/{name}", (string name, IConfiguration conf, IWebHostEnvironment env) =>
        {
            var f = new FileInfo(Path.Combine(ApkDir(conf, env), Path.GetFileName(name)));
            if (!f.Exists || !f.Extension.Equals(".apk", StringComparison.OrdinalIgnoreCase)) throw new ApiError(404, "APK not found");
            return Results.File(f.FullName, "application/vnd.android.package-archive", f.Name);
        });

        app.MapGet("/hht-setup", (IConfiguration conf, HttpContext ctx) =>
        {
            var lan = ExternalEndpoints.LanAddressesPublic(conf); var ports = ExternalEndpoints.PortsPublic(conf, ctx.Request.Host.Port ?? (ctx.Request.IsHttps ? 443 : 80));
            var text = "AISSRV1|" + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { v = 1, a = lan, ports, ver = Program.Version }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var svg = new SvgQRCode(new QRCodeGenerator().CreateQrCode(text, QRCodeGenerator.ECCLevel.M)).GetGraphic(7, "#0f172a", "#ffffff");
            var addrs = string.Concat(lan.Select(a => $"<li><code>{System.Net.WebUtility.HtmlEncode(a)}</code></li>"));
            const string css = "body{font-family:system-ui,Segoe UI,Arial;margin:0;background:#f1f5f9;color:#0f172a}.c{max-width:560px;margin:24px auto;background:#fff;border-radius:16px;padding:24px;box-shadow:0 6px 24px #0f172a14;text-align:center}h1{font-size:20px;margin:6px 0}ol,ul{text-align:left}.q svg{width:300px;height:300px}.m{color:#64748b;font-size:13px}";
            var html = $$"""
<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>AssetTrack - HHT setup QR</title><link rel="icon" href="/brand/favicon.png"><style>{{css}}</style></head><body><div class="c">
<img src="/brand/ais-logo.png" style="height:64px"><h1>AssetTrack server - HHT setup</h1><div class="q">{{svg}}</div>
<ol><li>On the HHT open AssetTrack - tap <b>Setup</b> (gear on the login screen)</li><li><b>1. Server</b> - <b>Scan server QR</b> - point at this code</li>
<li>The HHT checks every address and keeps the ones that answer - then sign in</li></ol>
<p class="m">Addresses in the code (ports {{string.Join(", ", ports)}}):</p><ul class="m">{{addrs}}</ul>
<p class="m">The HHT must be on the same network as this server. AIS AssetTrack v{{Program.Version}} · Developed by RYZ Systems</p></div></body></html>
""";
            return Results.Content(html, "text/html; charset=utf-8");
        });

        g.MapPost("/jobs/retry", async (HttpContext ctx, IConfiguration conf) =>
        {
            var key = ctx.Request.Headers["x-job-key"].ToString(); var want = conf["AssetTrack:JobKey"] ?? Environment.GetEnvironmentVariable("PALLET_JOB_KEY") ?? "";
            var proxied = new[] { "x-forwarded-for", "x-original-for", "x-arr-log-id", "x-original-url" }.Any(h => ctx.Request.Headers.ContainsKey(h));
            var okKey = key.Length > 0 && want.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(want));
            if (!okKey && (proxied || !AuthService.IsLocal(ctx))) throw new ApiError(403, "Only from the server PC");
            return Results.Ok(await AssetTrack.Api.Integration.RetryJob.RunOnce(ctx.RequestServices));
        });
    }
}
