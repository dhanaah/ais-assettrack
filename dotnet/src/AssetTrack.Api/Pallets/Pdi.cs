using AssetTrack.Api.Data;
using AssetTrack.Api.Integration;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Pallets;

/// <summary>QA / PDI of a picked FG part pick list (same rules as lpn.py): mark each LPN (or a whole pallet) OK / REJECT, then
/// complete: rejected LPNs move to the reject sub-inventory and the list reopens for replacement; all OK -> sub-inventory transfer
/// per LPN to EBS, confirmed twice (EBS accepted + on-hand read back), then the sales order. Developed by RYZ Systems</summary>
public class Pdi(AppDb db, Dock dock, Zones zones, Ebs ebs)
{
    public async Task<(string, List<string>)> Mark(PickList k, string scanned, string result, string? remarks, string user, string? device)
    {
        if (k.Status != "PDI_PENDING") throw new ApiError(400, $"Pick list is {k.Status}, not waiting for PDI");
        result = (result ?? "OK").ToUpperInvariant();
        if (result is not ("OK" or "REJECT")) throw new ApiError(400, "result must be OK or REJECT");
        var (kind, l, pal) = await dock.ResolveAny(scanned);
        var rows = kind == "LPN" ? await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo && x.LpnNo == l!.LpnNo).ToListAsync()
                 : kind == "PALLET" ? await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo && x.PalletNo == pal!.PalletNo).ToListAsync() : [];
        if (rows.Count == 0)
        {
            string? a = null;
            if (kind == "LPN" && l!.PartNo == k.PartNo)
            {
                a = zones.Miss(pal, k.PlantCode, "PDI", "DOCK_SCAN", "PICKED", "BLOCKED", $"LPN {l.LpnNo} presented for PDI on {k.PicklistNo} but was never dock-scanned",
                    user, device, k.PicklistNo, l.LpnNo);
                await db.SaveChangesAsync();                     // the missed-scan record is kept even though the scan is refused
            }
            throw new ApiError(400, $"{scanned} is not on pick list {k.PicklistNo}" + (a != null ? " - " + a : ""));
        }
        foreach (var r in rows) (r.PdiResult, r.PdiRemarks) = (result, remarks);
        return ($"{rows.Count} LPN {result}", []);
    }

    async Task<SubInvRule?> Rule(string plant, string? customer, string? part)
    {
        SubInvRule? best = null; var score = -1;
        foreach (var r in await db.SubInvRules.Where(x => x.PlantCode == plant && x.Active).ToListAsync())
        {
            if (r.CustomerCode != null && r.CustomerCode != customer || r.PartNo != null && r.PartNo != part) continue;
            var sc = (r.CustomerCode != null ? 2 : 0) + (r.PartNo != null ? 1 : 0);
            if (sc > score) (best, score) = (r, sc);
        }
        return best;
    }

    void NewTxn(Lpn l, PickList k, string reason, string to, string? loc, string user)
    {
        db.LpnTxns.Add(new LpnTxn { LpnNo = l.LpnNo, PlantCode = l.PlantCode, PicklistNo = k.PicklistNo, Reason = reason, FromSubinv = l.Subinventory,
            ToSubinv = to, ToLocator = loc, Qty = l.Qty, CreatedBy = user });
        l.TxnState = "PENDING";
    }

    public async Task<Dictionary<string, object?>> Complete(PickList k, string user)
    {
        if (k.Status != "PDI_PENDING") throw new ApiError(400, $"Pick list is {k.Status}");
        var rows = await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync();
        var pending = rows.Where(r => r.PdiResult is null).Select(r => r.LpnNo).ToList();
        if (pending.Count > 0) throw new ApiError(400, $"{pending.Count} LPN not yet checked: {string.Join(", ", pending.Take(10))}");
        var plant = (await db.Plants.FindAsync(k.PlantCode))!;
        var rule = await Rule(k.PlantCode, k.CustomerCode, k.PartNo);
        var rej = rows.Where(r => r.PdiResult == "REJECT").ToList(); var ok = rows.Where(r => r.PdiResult == "OK").ToList();
        foreach (var r in rej)
        {
            var l = (await db.Lpns.FindAsync(r.LpnNo))!;
            var to = rule?.RejectSubinv ?? plant.RejectSubinv ?? throw new ApiError(400, "Reject sub-inventory not set (Plant master / Sub-inventory rules)");
            NewTxn(l, k, "PDI_REJECT", to, null, user);
            (l.Status, l.ReservedFor, l.PicklistNo) = ("REJECTED", null, k.PicklistNo);
            db.PickListLpns.Remove(r);
        }
        await db.SaveChangesAsync();
        foreach (var line in await db.PickListLines.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync())      // pallets left with no LPN go back
            if (!await db.PickListLpns.AnyAsync(x => x.PicklistNo == k.PicklistNo && x.PalletNo == line.PalletNo) && await db.Pallets.FindAsync(line.PalletNo) is { } pal)
            {
                await dock.ReleasePallet(k, pal, k.PlantCode, user, null, null);
                if (await db.Lpns.AnyAsync(x => x.PalletNo == pal.PalletNo && x.Status == "REJECTED")) Zones.SetLoad(pal, "LOADED", "PDI REJECTED glass");   // not an empty pallet
            }
        (k.PdiBy, k.PdiAt) = (user, DateTime.UtcNow);
        if (rej.Count > 0)
        {
            k.Status = "OPEN";                  // re-pick the replacement qty, confirm, then PDI again for the new LPNs only
            await db.SaveChangesAsync();
            await ProcessTxns(k.PicklistNo);
            var picked = await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo && (x.PdiResult == null || x.PdiResult == "OK")).SumAsync(x => (int?)x.Qty) ?? 0;
            return new() { ["status"] = k.Status, ["rejected"] = rej.Select(r => r.LpnNo).ToList(), ["message"] = $"{rej.Count} LPN rejected -> pick replacement qty {(k.PartQty ?? 0) - picked}" };
        }
        if (rule is null || string.IsNullOrEmpty(rule.OkSubinv)) throw new ApiError(400, $"No sub-inventory rule for customer {k.CustomerCode} / part {k.PartNo} (Masters > Sub-inventory rules)");
        foreach (var r in ok)
        {
            var l = (await db.Lpns.FindAsync(r.LpnNo))!;
            if (l.TxnState == "CONFIRMED" && l.Subinventory == rule.OkSubinv) continue;
            NewTxn(l, k, "PDI_OK", rule.OkSubinv, rule.OkLocator, user);
            l.Status = "PDI_OK";
        }
        k.Status = "PDI_TXN_PENDING";
        await db.SaveChangesAsync();
        await ProcessTxns(k.PicklistNo);
        return new() { ["status"] = k.Status, ["rejected"] = new List<string>(), ["message"] = "PDI OK - sub-inventory transfers sent to EBS" };
    }

    /// <summary>Two-step: EBS accepts -> SENT; EBS on-hand read back matches -> CONFIRMED. Then the pick list moves on (SO).</summary>
    public async Task<Dictionary<string, int>> ProcessTxns(string? picklistNo = null, int maxAttempts = 50)
    {
        var q = db.LpnTxns.Where(t => (t.Status == "PENDING" || t.Status == "SENT" || t.Status == "FAILED") && t.Attempts < maxAttempts);
        if (picklistNo != null) q = q.Where(t => t.PicklistNo == picklistNo);
        var res = new Dictionary<string, int>();
        foreach (var t in await q.ToListAsync())
        {
            var l = await db.Lpns.FindAsync(t.LpnNo); t.Attempts++;
            if (t.Status is "PENDING" or "FAILED")
            {
                var (ok, tid, msg) = await ebs.SubinvTransfer(t);
                if (!ok) { (t.Status, t.Message) = ("FAILED", msg.Length > 300 ? msg[..300] : msg); if (l != null) l.TxnState = "FAILED"; }
                else { (t.Status, t.EbsTxnId, t.AckAt, t.Message) = ("SENT", tid, DateTime.UtcNow, "EBS accepted"); if (l != null) l.TxnState = "SENT"; }
            }
            if (t.Status == "SENT")
            {
                var (ok, _, msg) = await ebs.VerifyOnhand(t);
                if (ok)
                {
                    (t.Status, t.VerifiedAt, t.Message) = ("CONFIRMED", DateTime.UtcNow, "EBS accepted + on-hand verified");
                    if (l != null) { (l.TxnState, l.Subinventory) = ("CONFIRMED", t.ToSubinv); if (t.ToLocator != null) l.Locator = t.ToLocator; }
                }
                else { var m = $"awaiting verification: {msg}"; t.Message = m.Length > 300 ? m[..300] : m; }
            }
            res[t.Status] = res.GetValueOrDefault(t.Status) + 1;
        }
        await db.SaveChangesAsync();
        List<string> pls = picklistNo != null ? [picklistNo] : await db.PickLists.Where(x => x.Status == "PDI_TXN_PENDING").Select(x => x.PicklistNo).ToListAsync();
        foreach (var no in pls)
            if (await db.PickLists.FindAsync(no) is { Status: "PDI_TXN_PENDING" } k) await Advance(k);
        await db.SaveChangesAsync();
        return res;
    }

    async Task Advance(PickList k)
    {
        if (await db.LpnTxns.AnyAsync(t => t.PicklistNo == k.PicklistNo && t.Reason == "PDI_OK" && t.Status != "CONFIRMED")) return;
        k.Status = "SO_PENDING";
        var (ok, so, msg) = await ebs.PostSaleOrder(k);
        if (ok) await OnSoCreated(k, so!);
        else ebs.QueueRetry("EBS_SO", k.PicklistNo, msg);
    }

    public async Task OnSoCreated(PickList k, string so)
    {
        k.SoNumber = so;
        if (k.PartNo != null && k.BlanketId is { } bid && await db.BlanketOrders.FindAsync(bid) is { } bo) bo.ReleasedQty += k.PartQty ?? 0;
        k.Status = k.PartNo != null ? "READY" : "OPEN";
    }
}
