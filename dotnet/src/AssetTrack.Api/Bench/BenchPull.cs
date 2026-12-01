using System.Text.Json.Nodes;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Bench;

public class BenchState
{
    public DateTime? last_run { get; set; }
    public DateTime? last_ok { get; set; }
    public string? last_error { get; set; }
    public int created { get; set; }
    public int updated { get; set; }
    public int lpns { get; set; }
    public string? source { get; set; }
    public Dictionary<string, int> plants { get; set; } = new();
    public int no_plant { get; set; }
}

/// <summary>Reads the Bench: one AssetTrack trip DB-&lt;plant&gt;-&lt;id&gt; per Bench pick list, its PDI check sheet (cards with
/// Accepted / Hold / Pending / Rejected / planned / re-picked away) kept equal to the Bench. Same rules as bench.py.
/// Developed by RYZ Systems</summary>
public class BenchPull(AppDb db, IHttpClientFactory http, IConfiguration conf, ILogger<BenchPull> log, IServiceProvider sp)
{
    public static readonly BenchState State = new();
    public static readonly string[] BenchSources = ["DISPATCH_BENCH", "HMIL_BENCH"];
    static readonly string[] PlantKeys = ["ais_plant", "aisplant", "plant_code", "from_plant", "source_plant", "dispatch_plant", "ship_from", "org_code", "organization", "warehouse"];

    public string? AppSqlConn => conf["Database:Provider"] == "Sqlite" ? null : conf.GetConnectionString("AssetTrack");

    /// <summary>PDI of a card: OK / PENDING / HOLD / REJECT / PLANNED. Blank = OK (old Bench API); unknown word = HOLD.</summary>
    public static string CardPdi(JsonObject pr)
    {
        var v = ((pr["pdi_status"] ?? pr["pdi_result"])?.ToString() ?? "").Trim().ToUpperInvariant().Replace(" ", "_");
        if (v.Length == 0) return "OK";
        return v switch
        {
            "OK" or "PASS" or "PASSED" or "ACCEPTED" => "OK",
            "HOLD" or "ON_HOLD" or "HELD" or "REWORK" => "HOLD",
            "PENDING" or "NEW" or "OPEN" => "PENDING",
            "PLANNED" => "PLANNED",
            "REJECT" or "REJECTED" or "NG" or "NOK" or "NOT_OK" => "REJECT",
            _ => "HOLD"
        };
    }
    public static bool CardGone(JsonObject pr) => pr["gone"]?.GetValue<bool>() == true || CardPdi(pr) == "REJECT";

    static Dictionary<string, string> Map(string? s) =>
        (s ?? "").Replace(',', ';').Split(';').Where(x => x.Contains('=')).Select(x => x.Split('=', 2))
                 .GroupBy(x => x[0].Trim().ToUpperInvariant()).ToDictionary(g => g.Key, g => g.Last()[1].Trim());

    public static string CustomerFor(BenchCfg cfg, string benchCode, IReadOnlyDictionary<string, string>? oracle = null)
    {
        var m = Map(cfg["bench_customer_map"]); var k = benchCode.ToUpperInvariant();
        if (m.TryGetValue(k, out var v)) return v;
        return oracle != null && oracle.TryGetValue(k, out var o) ? o : benchCode.Length > 0 ? benchCode : "?";
    }

    async Task<string?> PlantFor(BenchCfg cfg, JsonObject d)
    {
        var m = Map(cfg["bench_plant_map"]).ToDictionary(x => x.Key, x => x.Value.ToUpperInvariant());
        foreach (var k in PlantKeys)
        {
            var v = (d[k]?.ToString() ?? "").Trim().ToUpperInvariant();
            if (v.Length == 0) continue;
            var code = m.GetValueOrDefault(v, v);
            if (await db.Plants.FindAsync(code) != null) return code;
        }
        var dflt = (cfg["bench_plant"] ?? "").ToUpperInvariant();
        return dflt.Length > 0 && await db.Plants.FindAsync(dflt) != null ? dflt : null;
    }

    static string? Cut(string? v, int n) => string.IsNullOrEmpty(v) ? null : v.Length > n ? v[..n] : v;

    /// <summary>Card list of the trip = the Bench sheet: new cards added, cards the Bench took off marked removed, put back = active.</summary>
    public async Task<bool> SyncTripCards(string trip, Dictionary<string, JsonObject> picks)
    {
        var have = new Dictionary<string, BenchTripCard>();
        foreach (var c in await db.BenchTripCards.Where(x => x.TripNo == trip).ToListAsync())
        {
            if (c.LpnNo.Contains('.'))               // stored before 1.36: full LPN -> card
            {
                var (card, pref) = GcsReader.LpnParts(c.LpnNo);
                if (have.ContainsKey(card)) { db.BenchTripCards.Remove(c); continue; }
                c.LpnNo = card; c.PalletRef ??= pref;
            }
            have[c.LpnNo] = c;
        }
        var changed = false; var now = DateTime.UtcNow;
        foreach (var (lpn, pr) in picks)
        {
            var q = (int)(pr["qty"] is JsonValue qv && qv.TryGetValue(out double dq) ? dq : double.TryParse(pr["qty"]?.ToString(), out var dq2) ? dq2 : 0);
            var st = CardPdi(pr);
            var why = Cut(pr["pdi_reason"]?.ToString()?.Trim(), 200);
            var gone = CardGone(pr);
            var item = pr["item_code"]?.ToString();
            var pref = Cut(pr["_pref"]?.ToString(), 30); var insp = Cut(pr["inspector"]?.ToString(), 80);
            var checks = Cut(pr["checks"]?.ToString(), 200); var seg = Cut(pr["segment"]?.ToString(), 20);
            if (!have.TryGetValue(lpn, out var c))
            {
                db.BenchTripCards.Add(new BenchTripCard { TripNo = trip, LpnNo = lpn, PartNo = string.IsNullOrEmpty(item) ? null : item, Qty = q, PdiStatus = st,
                    PdiReason = why, RemovedAt = gone ? now : null, PalletRef = pref, Inspector = insp, Checks = checks, Segment = seg });
                changed = true; continue;
            }
            if (pref != null) c.PalletRef = pref; if (insp != null) c.Inspector = insp; if (checks != null) c.Checks = checks; if (seg != null) c.Segment = seg;
            if ((c.RemovedAt != null) != gone || c.Qty != q || (!string.IsNullOrEmpty(item) && c.PartNo != item) || (c.PdiStatus ?? "OK") != st || c.PdiReason != why)
            {
                c.RemovedAt = gone ? c.RemovedAt ?? now : null; c.Qty = q; if (!string.IsNullOrEmpty(item)) c.PartNo = item;
                c.PdiStatus = st; c.PdiReason = why; changed = true;
            }
        }
        foreach (var (lpn, c) in have)
            if (!picks.ContainsKey(lpn) && c.RemovedAt is null) { c.RemovedAt = now; changed = true; }
        return changed;
    }

    public async Task<object> Pull(IBenchSource? src = null)
    {
        var cfg = await BenchCfg.Load(db);
        State.last_run = DateTime.UtcNow;
        IBenchSource? api = cfg.ApiReady ? new BenchApi(cfg, http.CreateClient("bench")) : null;
        string? note = null;
        if (src is null)
        {
            if (cfg.Way(AppSqlConn != null) == "SQL") src = new BenchSql(cfg, AppSqlConn);
            else src = api ?? throw new InvalidOperationException("Dispatch Bench link not set up: AssetTrack is not on SQL Server and no Bench web server URL / user is given");
        }
        var source = src.Name;
        try { BenchMasters.LastResult = await BenchMasters.Sync(db, src); }          // Plant + Customer masters come from the Bench (one way)
        catch (Exception e)
        {
            BenchMasters.LastResult = new Dictionary<string, object?> { ["ok"] = false, ["error"] = Cut(e.Message, 200) };
            log.LogWarning("bench masters: {E}", e.Message);
            db.ChangeTracker.Clear();
        }
        JsonArray disp;
        try { disp = (await src.Fetch("/api/dispatches/recent?limit=300"))["dispatches"] as JsonArray ?? []; }
        catch (Exception e) when (src.Name == "SQL" && api != null)
        {
            note = $"SQL read failed, Bench API used: {Cut(e.Message, 150)}";
            log.LogWarning("bench: {N}", note);
            src = api; source = "API (SQL failed)";
            disp = (await src.Fetch("/api/dispatches/recent?limit=300"))["dispatches"] as JsonArray ?? [];
        }
        int created = 0, updated = 0, nLpn = 0, noPlant = 0; var perPlant = new Dictionary<string, int>(); var changedPlants = new HashSet<string>();
        foreach (var d in disp.OfType<JsonObject>())
        {
            var did = (d["id"] ?? d["dispatch_id"])?.ToString();
            if (string.IsNullOrEmpty(did)) continue;
            var status = (d["dispatch_status"]?.ToString() ?? "").ToLowerInvariant();
            if (status is "skipped" or "cancelled" or "canceled")
            {
                foreach (var ck in await db.PickLists.Where(x => x.ExtRef == did && x.Status == "OPEN" && BenchSources.Contains(x.Source)).ToListAsync())
                { ck.Status = "CANCELLED"; ck.Remarks = Cut((ck.Remarks ?? "") + " · cancelled in the Dispatch Bench", 250); }
                continue;
            }
            if (DateTime.TryParse((d["sent_at"]?.ToString() ?? "").PadRight(19)[..19].Trim(), out var sent) && (DateTime.Now - sent).Days > cfg.Days) continue;
            var plant = await PlantFor(cfg, d);
            if (plant is null) { noPlant++; continue; }
            perPlant[plant] = perPlant.GetValueOrDefault(plant) + 1;
            var pk = await db.PickLists.FirstOrDefaultAsync(x => x.PlantCode == plant && x.ExtRef == did && BenchSources.Contains(x.Source));
            var no = pk?.PicklistNo ?? $"DB-{plant}-{did}";
            if (pk is { Status: "DISPATCHED" or "CLOSED" or "CANCELLED" }) continue;
            var picks = (await src.Fetch($"/api/picks?dispatch_id={did}" + (d["_db"]?.ToString() is { Length: > 0 } dbn ? $"&_db={dbn}" : "")))["picks"] as JsonArray ?? [];
            var lp = new Dictionary<string, JsonObject>();
            foreach (var pr in picks.OfType<JsonObject>())
            {
                var raw = (pr["picked_lpn"]?.ToString() ?? "").Trim();
                if (raw.Length == 0) continue;
                var (lpn, pref) = GcsReader.LpnParts(raw);
                var c = (JsonObject)pr.DeepClone(); c["_pref"] = pref ?? pr["_pref"]?.ToString(); lp[lpn] = c;
            }
            if (pk != null && pk.Status != "OPEN") { if (await SyncTripCards(no, lp)) changedPlants.Add(plant); continue; }
            if (pk is null)
            {
                pk = new PickList { PicklistNo = no, PlantCode = plant, CustomerCode = CustomerFor(cfg, (d["customer_code"] ?? d["customer"] ?? d["plant"])?.ToString()?.Trim() ?? "", BenchMasters.OracleMap),
                    DispatchType = "CUSTOMER", Source = "DISPATCH_BENCH", ExtRef = did, Qty = 0, PartQty = 0, Status = "OPEN", CreatedBy = "DISPATCH_BENCH",
                    Remarks = string.Join(" · ", new[] { d["trip_id"] is { } t ? $"Bench trip {t}" : null, d["section"]?.ToString(), d["shift_name"]?.ToString(), d["segment"]?.ToString() }
                                                    .Where(x => !string.IsNullOrEmpty(x))) };
                db.PickLists.Add(pk); created++;
            }
            else updated++;
            pk.VehicleNo = Cut((d["vehicle"]?.ToString() ?? pk.VehicleNo ?? "").ToUpperInvariant().Replace(" ", ""), 20);
            var insp = (d["pdi_by"] ?? d["pdi_user"] ?? d["qc_by"] ?? d["pdi_name"])?.ToString()
                       ?? picks.OfType<JsonObject>().Reverse().Select(x => x["inspector"]?.ToString()).FirstOrDefault(x => !string.IsNullOrEmpty(x));
            if (!string.IsNullOrEmpty(insp)) pk.PdiSign = Cut(d["pdi_login"] is { } pl ? $"{insp} ({pl})" : insp, 120);
            var sup = (d["shift_supervisor"] ?? d["supervisor"] ?? d["supervisor_name"] ?? d["created_by_name"] ?? d["created_by"])?.ToString();
            if (!string.IsNullOrEmpty(sup)) pk.SupervisorSign = Cut(d["supervisor_login"] is { } sl ? $"{sup} ({sl})" : sup, 120);
            if (d["so_no"]?.ToString() is { Length: > 0 } so) pk.SoNumber = Cut(so, 40);
            var live = lp.Where(x => !CardGone(x.Value) && CardPdi(x.Value) != "PLANNED").ToList();
            nLpn += live.Count;
            pk.PartQty = live.Sum(x => (int)(double.TryParse(x.Value["qty"]?.ToString(), out var q) ? q : 0));
            pk.Qty = Math.Max(pk.Qty, 1);
            pk.UpdatedAt = DateTime.UtcNow;
            if (await SyncTripCards(no, lp) || created > 0) changedPlants.Add(plant);
            await db.SaveChangesAsync();
        }
        await db.SaveChangesAsync();
        if (changedPlants.Count > 0)                 // a new / changed trip may now prove an open GCS (link from both sides)
        { await sp.GetRequiredService<AssetTrack.Api.Gcs.PdiMatch>().RelinkOpen(changedPlants); await db.SaveChangesAsync(); }
        var err = string.Join(" · ", new[] { note, noPlant > 0 ? $"{noPlant} dispatch(es) without a known AIS plant - set the plant map or default plant" : null }.Where(x => x != null));
        State.last_ok = DateTime.UtcNow; State.last_error = err.Length > 0 ? err : null; State.created = created; State.updated = updated;
        State.lpns = nLpn; State.plants = perPlant; State.no_plant = noPlant; State.source = source;
        return new { dispatches = disp.Count, created, updated, lpns = nLpn, plants = perPlant, no_plant = noPlant, source, masters = BenchMasters.LastResult };
    }
}

/// <summary>Background job: reads the Bench every interval (min 10 s) while the link is switched on.</summary>
public class BenchScheduler(IServiceScopeFactory scopes, ILogger<BenchScheduler> log, IConfiguration cfg) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (cfg["AssetTrack:BenchScheduler"] == "0") return;
        await Task.Delay(TimeSpan.FromSeconds(8), stop);
        while (!stop.IsCancellationRequested)
        {
            var wait = 60;
            try
            {
                using var s = scopes.CreateScope();
                var db = s.ServiceProvider.GetRequiredService<AppDb>();
                var c = await BenchCfg.Load(db);
                if (c.Enabled) await s.ServiceProvider.GetRequiredService<BenchPull>().Pull();
                wait = c.IntervalSec;
            }
            catch (Exception e) { BenchPull.State.last_error = e.Message.Length > 300 ? e.Message[..300] : e.Message; log.LogWarning("bench pull: {E}", e.Message); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, wait)), stop);
        }
    }
}
