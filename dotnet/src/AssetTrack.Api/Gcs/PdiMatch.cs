using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Gcs;

/// <summary>GCS <-> Bench trip: strict PDI match (every GCS part card on ONE Bench trip), card-by-card reconcile, HARD STOP
/// and loading card block. Same rules as gcs.py. Developed by RYZ Systems</summary>
public class PdiMatch(AppDb db, ILogger<PdiMatch> log)
{
    public static readonly string[] Waiting = ["HOLD", "PENDING", "PLANNED"];
    static readonly string[] Closed = ["CANCELLED", "LINKED", "DISPATCHED", "CLOSED"];
    static string WaitWord(string? st) => st switch { "PENDING" => "PDI not done yet", "PLANNED" => "not picked yet", _ => "PDI HOLD (rework)" };
    static string? Cut(string? v, int n) => string.IsNullOrEmpty(v) ? null : v.Length > n ? v[..n] : v;

    public async Task<Dictionary<string, BenchTripCard>> TripCards(string trip, bool active = true) =>
        (await db.BenchTripCards.Where(x => x.TripNo == trip && (active ? x.RemovedAt == null : x.RemovedAt != null)).ToListAsync())
            .GroupBy(x => x.LpnNo).ToDictionary(g => g.Key, g => g.Last());

    public async Task<List<PickList>> OpenTrips(string plant)
    {
        var since = DateTime.UtcNow.AddDays(-10);
        return await db.PickLists.Where(x => x.PlantCode == plant && BenchPull.BenchSources.Contains(x.Source) && !Closed.Contains(x.Status)
                                             && x.LinkedPicklist == null && x.CreatedAt >= since).ToListAsync();
    }

    public async Task<PickList?> TripOf(PickList k) =>
        BenchPull.BenchSources.Contains(k.Source) ? k : k.LinkedPicklist != null ? await db.PickLists.FindAsync(k.LinkedPicklist) : null;

    /// <summary>Automatic link ONLY when every GCS card is on the check sheet of exactly one open Bench trip; or an approved request.</summary>
    public async Task<string?> Link(PickList g, PickList? trip = null, string mode = "CARDS")
    {
        if (g.Source != "GCS" || g.Status != "OPEN" || g.LinkedPicklist != null) return g.LinkedPicklist;
        var cards = (await db.GcsLpns.Where(x => x.PicklistNo == g.PicklistNo).Select(x => x.LpnNo).ToListAsync()).ToHashSet();
        var t = trip;
        if (t is null)
        {
            if (cards.Count == 0) return null;
            var fits = new List<PickList>();
            foreach (var o in await OpenTrips(g.PlantCode))
                if (cards.IsSubsetOf((await TripCards(o.PicklistNo)).Keys)) fits.Add(o);
            if (fits.Count != 1) return null;               // none, or more than one: not proven
            t = fits[0];
        }
        var loaded = t.Status != "OPEN";
        g.LinkedPicklist = t.PicklistNo; t.LinkedPicklist = g.PicklistNo; g.LinkMode = t.LinkMode = mode;
        g.PdiSign ??= t.PdiSign; g.SupervisorSign ??= t.SupervisorSign;
        if (!loaded)
        {
            t.Status = "LINKED";
            t.Remarks = Cut($"Linked to GCS {g.GcsNo} ({g.PicklistNo}) - load there " + (t.Remarks ?? ""), 250);
            return t.PicklistNo;
        }
        t.GcsNo = g.GcsNo; t.InvoiceNo = g.InvoiceNo ?? t.InvoiceNo; t.InvoiceDate = g.InvoiceDate ?? t.InvoiceDate; t.SoNumber = g.SoNumber ?? t.SoNumber;
        t.CustomerLocation = g.CustomerLocation ?? t.CustomerLocation; t.CustomerName = g.CustomerName ?? t.CustomerName;
        t.TransporterName = g.TransporterName ?? t.TransporterName; t.VehicleType = g.VehicleType ?? t.VehicleType; t.GpDate = g.GpDate ?? t.GpDate;
        t.GrLrNo = g.GrLrNo ?? t.GrLrNo; t.VehicleNo ??= g.VehicleNo;
        await CopyGcsToTrip(g, t, replace: false);
        g.Status = "LINKED";
        g.Remarks = Cut($"Linked to Bench trip {t.ExtRef} ({t.PicklistNo}) - already loaded there " + (g.Remarks ?? ""), 250);
        return t.PicklistNo;
    }

    public async Task CopyGcsToTrip(PickList g, PickList t, bool replace)
    {
        if (replace) db.PickListItems.RemoveRange(await db.PickListItems.Where(x => x.PicklistNo == t.PicklistNo).ToListAsync());
        if (replace || !await db.PickListItems.AnyAsync(x => x.PicklistNo == t.PicklistNo))
            foreach (var it in await db.PickListItems.AsNoTracking().Where(x => x.PicklistNo == g.PicklistNo).ToListAsync())
            { it.Id = 0; it.PicklistNo = t.PicklistNo; db.PickListItems.Add(it); }
        db.GcsLpns.RemoveRange(await db.GcsLpns.Where(x => x.PicklistNo == t.PicklistNo).ToListAsync());
        foreach (var x in await db.GcsLpns.AsNoTracking().Where(x => x.PicklistNo == g.PicklistNo).ToListAsync())
        { x.Id = 0; x.PicklistNo = t.PicklistNo; db.GcsLpns.Add(x); }
    }

    /// <summary>Link from both sides: after new trips / changed check sheets, try every open unlinked GCS again.</summary>
    public async Task<int> RelinkOpen(IEnumerable<string>? plants = null)
    {
        var q = db.PickLists.Where(x => x.Source == "GCS" && x.Status == "OPEN" && x.LinkedPicklist == null);
        if (plants != null) { var pl = plants.ToList(); q = q.Where(x => pl.Contains(x.PlantCode)); }
        var n = 0;
        foreach (var g in await q.ToListAsync())
            try { if (await Link(g) != null) n++; } catch (Exception e) { log.LogWarning("relink {G}: {E}", g.PicklistNo, e.Message); }
        return n;
    }

    /// <summary>Bench PDI check sheet vs GCS card by card. ok only when every rule holds; otherwise finish / challan / QR are blocked.</summary>
    public async Task<Dictionary<string, object?>> Reconcile(PickList k)
    {
        var t = await TripOf(k);
        var rows = await db.GcsLpns.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync();
        if (rows.Count == 0 && k.LinkedPicklist != null && BenchPull.BenchSources.Contains(k.Source))
            rows = await db.GcsLpns.Where(x => x.PicklistNo == k.LinkedPicklist).ToListAsync();
        var gcs = rows.GroupBy(x => x.LpnNo).ToDictionary(x => x.Key, x => x.First());
        var counts = new Dictionary<string, int> { ["ok"] = 0, ["not_pdi"] = 0, ["removed"] = 0, ["not_invoiced"] = 0, ["differs"] = 0, ["hold"] = 0 };
        var cards = new List<Dictionary<string, object?>>(); var issues = new List<string>();
        var outp = new Dictionary<string, object?>
        {
            ["picklist_no"] = k.PicklistNo, ["gcs_no"] = k.GcsNo, ["trip_no"] = t?.PicklistNo, ["bench_ref"] = t?.ExtRef,
            ["link_mode"] = t?.LinkMode ?? k.LinkMode, ["pdi_sign"] = t?.PdiSign ?? k.PdiSign, ["cards"] = cards, ["issues"] = issues, ["ok"] = false, ["counts"] = counts
        };
        if (t is null)
        {
            issues.Add(gcs.Count > 0 ? "No Dispatch Bench PDI check sheet matches this GCS (every GCS part card must be on one Bench trip)"
                                     : "GCS file has no part cards - link it to its Bench trip by a link request (admin approval)");
            cards.AddRange(rows.Select(r => new Dictionary<string, object?> { ["lpn_no"] = r.LpnNo, ["pallet"] = r.PalletRef, ["invoice"] = r.InvoiceNo,
                ["gcs_part"] = r.PartNo, ["gcs_qty"] = r.Qty, ["status"] = "NO_TRIP" }));
            return outp;
        }
        var act = await TripCards(t.PicklistNo); var rem = await TripCards(t.PicklistNo, active: false);
        foreach (var (lpn, r) in gcs)
        {
            act.TryGetValue(lpn, out var c); var cc = c ?? rem.GetValueOrDefault(lpn);
            var row = new Dictionary<string, object?> { ["lpn_no"] = lpn, ["pallet"] = r.PalletRef ?? cc?.PalletRef, ["invoice"] = r.InvoiceNo,
                ["gcs_part"] = r.PartNo, ["gcs_qty"] = r.Qty, ["bench_part"] = c?.PartNo, ["bench_qty"] = c?.Qty };
            if (c is null)
            {
                var removed = rem.ContainsKey(lpn);
                row["status"] = removed ? "REMOVED" : "NOT_PDI"; counts[removed ? "removed" : "not_pdi"]++;
                if (removed) { row["removed_at"] = rem[lpn].RemovedAt; row["pdi_status"] = rem[lpn].PdiStatus; row["pdi_reason"] = rem[lpn].PdiReason; }
            }
            else if (Waiting.Contains(c.PdiStatus ?? "OK")) { row["status"] = c.PdiStatus; row["pdi_reason"] = c.PdiReason; counts["hold"]++; }
            else if (r.PartNo != null && c.PartNo != null && r.PartNo != c.PartNo || r.Qty is > 0 && c.Qty is > 0 && r.Qty != c.Qty) { row["status"] = "DIFFERS"; counts["differs"]++; }
            else { row["status"] = "OK"; counts["ok"]++; }
            cards.Add(row);
        }
        if (gcs.Count > 0)
        {
            foreach (var (lpn, c) in act)
                if (!gcs.ContainsKey(lpn))
                {
                    var wait = Waiting.Contains(c.PdiStatus ?? "OK");
                    cards.Add(new() { ["lpn_no"] = lpn, ["pallet"] = c.PalletRef, ["invoice"] = null, ["bench_part"] = c.PartNo, ["bench_qty"] = c.Qty,
                        ["status"] = wait ? "HOLD_OUT" : "NOT_INVOICED", ["pdi_status"] = wait ? c.PdiStatus : null, ["pdi_reason"] = wait ? c.PdiReason : null });
                    if (!wait) counts["not_invoiced"]++;
                }
        }
        else if (!(t.LinkMode == "ADMIN" || k.Source == "GCS" && k.LinkedPicklist != null))
        {
            issues.Add("No GCS (invoice / gate pass) received for this Bench trip yet");
            return outp;
        }
        else
        {
            var inv = new Dictionary<string, int>();
            foreach (var it in await db.PickListItems.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync())
                inv[it.PartNo ?? ""] = inv.GetValueOrDefault(it.PartNo ?? "") + (it.Qty ?? 0);
            var ben = new Dictionary<string, int>();
            foreach (var c in act.Values)
            {
                if (Waiting.Contains(c.PdiStatus ?? "OK"))
                {
                    counts["hold"]++;
                    cards.Add(new() { ["lpn_no"] = c.LpnNo, ["pallet"] = c.PalletRef, ["bench_part"] = c.PartNo, ["bench_qty"] = c.Qty, ["status"] = c.PdiStatus, ["pdi_reason"] = c.PdiReason });
                    continue;
                }
                ben[c.PartNo ?? ""] = ben.GetValueOrDefault(c.PartNo ?? "") + (c.Qty ?? 0);
            }
            foreach (var part in inv.Keys.Union(ben.Keys).Order())
            {
                var st = inv.TryGetValue(part, out var a) && ben.TryGetValue(part, out var b) && a == b ? "OK" : "DIFFERS";
                counts[st == "OK" ? "ok" : "differs"]++;
                cards.Add(new() { ["lpn_no"] = null, ["item_level"] = true, ["gcs_part"] = part, ["gcs_qty"] = inv.TryGetValue(part, out var x1) ? x1 : null,
                    ["bench_part"] = part, ["bench_qty"] = ben.TryGetValue(part, out var x2) ? x2 : null, ["status"] = st });
            }
        }
        foreach (var (lpn, c) in rem)
            if (!gcs.ContainsKey(lpn))
                cards.Add(new() { ["lpn_no"] = lpn, ["pallet"] = c.PalletRef, ["bench_part"] = c.PartNo, ["bench_qty"] = c.Qty, ["removed_at"] = c.RemovedAt,
                    ["status"] = "REMOVED", ["pdi_status"] = c.PdiStatus, ["pdi_reason"] = c.PdiReason });
        if (counts["not_pdi"] > 0) issues.Add($"{counts["not_pdi"]} GCS card(s) not on the Bench PDI check sheet");
        if (counts["removed"] > 0 && cards.Any(x => (string?)x["status"] == "REMOVED" && x.GetValueOrDefault("invoice") != null))
            issues.Add("GCS lists card(s) the Bench removed (PDI reject / alternate) - GCS must be re-issued");
        if (counts["not_invoiced"] > 0) issues.Add($"{counts["not_invoiced"]} card(s) PDI passed but not in the GCS (not invoiced) - remove from the trip in the Bench or re-issue the GCS");
        if (counts["differs"] > 0) issues.Add($"{counts["differs"]} line(s) item / qty differ between Bench and GCS");
        if (counts["hold"] > 0) issues.Add($"{counts["hold"]} invoiced card(s) not PDI Accepted yet (Hold / Pending / not picked) - wait for Accepted in the Bench, or reject it there and re-issue the GCS");
        outp["ok"] = issues.Count == 0;
        return outp;
    }

    /// <summary>Loading check for the cards being loaded: message when any must stay off the vehicle.</summary>
    public async Task<string?> CardBlock(PickList k, IList<string> lpns)
    {
        var t = await TripOf(k);
        if (t is null) return "No Dispatch Bench PDI check sheet matches this GCS - HARD STOP, no loading (link request / admin approval needed)";
        var act = await TripCards(t.PicklistNo); var rem = await TripCards(t.PicklistNo, active: false);
        var bad = lpns.Where(c => rem.ContainsKey(c) && !act.ContainsKey(c)).Order().ToList();
        if (bad.Count > 0)
        {
            var why = bad.Select(c => rem[c].PdiReason).FirstOrDefault(x => !string.IsNullOrEmpty(x));
            var how = bad.Any(c => rem[c].PdiStatus == "REJECT") ? "rejected at PDI" : "removed from the trip by the Bench (PDI reject / alternate)";
            return $"STOP: card {string.Join(", ", bad.Take(3))} was {how}{(why != null ? " - " + why : "")} - keep it off the vehicle";
        }
        var held = lpns.Where(c => act.TryGetValue(c, out var x) && Waiting.Contains(x.PdiStatus ?? "OK")).Order().ToList();
        if (held.Count > 0)
        {
            var why = held.Select(c => act[c].PdiReason).FirstOrDefault(x => !string.IsNullOrEmpty(x));
            return $"STOP: card {string.Join(", ", held.Take(3))} - {WaitWord(act[held[0]].PdiStatus)}{(why != null ? " - " + why : "")} - not to be loaded until PDI Accepted in the Bench";
        }
        if (t.LinkMode != "ADMIN")
        {
            var notPdi = lpns.Where(c => !act.ContainsKey(c)).Order().ToList();
            if (notPdi.Count > 0) return $"STOP: card {string.Join(", ", notPdi.Take(3))} is not on the Bench PDI check sheet - keep it off the vehicle";
        }
        return null;
    }
}
