using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Pallets;

/// <summary>Dock scan / unscan from the HHT (same rules as lpn.py dock_scan): in any order - a part card (LPN) fetches its pallet,
/// a pallet fetches its part cards. Pick lists: FG parts (customer / stock transfer, own or Dispatch Bench), GCS loading sheets
/// (only the part cards and pallets in the GCS file), empty return to the home plant, pallet-only. Missed scans are recorded and,
/// where safe, corrected. Runs inside the event's transaction (saves are rolled back when the scan is refused). Developed by RYZ Systems</summary>
public class Dock(AppDb db, Loading loading, Zones zones)
{
    static readonly string[] PartTypes = ["CUSTOMER", "STOCK_TRANSFER"];
    static readonly string[] DispatchZones = ["FGWH", "DISPATCH", "PACKING"];
    static bool IsBench(PickList k) => k.Source is "DISPATCH_BENCH" or "HMIL_BENCH";
    static bool IsGcs(PickList k) => k.Source == "GCS";
    static string Short(string? s) => s is null ? "" : s.Length > 40 ? s[..40] : s;

    /// <summary>('LPN', lpn, pallet) / ('PALLET', null, pallet) / (null, null, null).</summary>
    public async Task<(string? Kind, Lpn? L, Pallet? Pal)> ResolveAny(string scanned)
    {
        var l = await zones.Card(scanned);
        if (l != null) return ("LPN", l, l.PalletNo is { } pn ? await db.Pallets.FindAsync(pn) : null);
        var pal = await loading.Resolve(scanned.Trim());
        return pal != null ? ("PALLET", null, pal) : (null, null, null);
    }

    static bool LooksLikeLpn(string s)
    {
        s = (s ?? "").Trim();
        if (CardPallets.Parse(s) != null) return true;                   // any of the 3 pallet-card codes
        return s.Length is > 2 and <= 40 && !s.StartsWith('{') && !s.StartsWith("AIS1|") && !s.StartsWith("AIS-") && !s.StartsWith("RTS|") && !s.StartsWith("CHL|")
               && Loading.ParsePalletQr(s) is null;
    }

    async Task<int> PickedQty(string no)
    {
        await db.SaveChangesAsync();
        return await db.PickListLpns.Where(x => x.PicklistNo == no && (x.PdiResult == null || x.PdiResult == "OK")).SumAsync(x => (int?)x.Qty) ?? 0;
    }

    async Task<string?> CheckDock(Pallet pal, string plant, string? user, string? device, string reference)
    {
        var st = pal.Status;
        if (st is "AT_CUSTOMER" or "IN_RETURN" or "IN_TRANSIT" && pal.HomePlant == plant)
        {
            var where = st == "AT_CUSTOMER" ? $"customer {pal.CustomerCode}" : st == "IN_TRANSIT" ? "another plant" : "return slip";
            var msg = zones.Miss(pal, plant, "DOCK", st == "AT_CUSTOMER" ? "RETURN_SLIP" : "YARD_IN", "AVAILABLE", "AUTO_CORRECTED",
                $"{pal.PalletNo} was {st} ({where}) but is physically at dock - return not scanned; received now", user, device, reference);
            PalletRules.Move(db, pal, "AVAILABLE", "AUTO_RECEIVE_MISSED_SCAN", user, device, plant: plant, reference: reference, remarks: msg, force: true);
            Zones.SetLoad(pal, "EMPTY"); Zones.SetZone(pal, "YARD");
            return msg;
        }
        if (st == "ALLOCATED" && pal.PicklistNo != null && await db.PickLists.FindAsync(pal.PicklistNo) is { Status: "DISPATCHED" or "CANCELLED" } old)
        {
            var msg = zones.Miss(pal, plant, "DOCK", old.Status == "DISPATCHED" ? "OUT_GATE" : "DOCK_SCAN", "AVAILABLE", "AUTO_CORRECTED",
                $"{pal.PalletNo} still ALLOCATED to {old.PicklistNo} ({old.Status}); released", user, device, reference);
            PalletRules.Move(db, pal, "AVAILABLE", "AUTO_RELEASE_MISSED_SCAN", user, device, plant: plant, reference: reference, remarks: msg, force: true);
            return msg;
        }
        return null;
    }

    /// <summary>Scan point expects the pallet in one of the zones: each skipped move is recorded, the zone corrected.</summary>
    List<string> ZoneCheck(Pallet pal, string[] expected, string plant, string detected, string? user, string? device, string reference)
    {
        var cur = pal.Zone ?? "YARD";
        if (expected.Contains(cur)) return [];
        List<(string, string)>? best = null;
        foreach (var z in expected) if (Zones.RouteOf(cur, z) is { } r && (best is null || r.Count < best.Count)) best = r;
        var alerts = new List<string>();
        foreach (var (a, b) in best ?? [(cur, expected[0])])
            alerts.Add(zones.Miss(pal, plant, detected, $"MOVE_{a}_{b}", $"zone {string.Join("/", expected)}", "AUTO_CORRECTED",
                $"{pal.PalletNo} shown in {cur}; move {a} -> {b} was not scanned", user, device, reference));
        Zones.SetZone(pal, best is { Count: > 0 } ? best[^1].Item2 : expected[0]);
        return alerts;
    }

    async Task AllocPallet(PickList k, Pallet pal, string plant, string? user, string? device, string? eventId, List<string> alerts)
    {
        if (pal.Status == "ALLOCATED" && pal.PicklistNo == k.PicklistNo) return;
        if (await zones.ReturnedToProductionPublic(pal))
            throw new ApiError(400, $"{pal.PalletNo} was returned to Production (rejection / damage / lot-out) - move it back to FGWH first, keep it off the vehicle");
        if (await db.Lpns.AnyAsync(x => x.PalletNo == pal.PalletNo && x.Status == "REJECTED"))
            throw new ApiError(400, $"{pal.PalletNo} carries PDI-rejected glass - send it FGWH -> Production (Rejection) or unload it, keep it off the vehicle");
        if (await CheckDock(pal, plant, user, device, k.PicklistNo) is { } a) alerts.Add(a);
        if (pal.Status == "AVAILABLE" && pal.HomePlant == plant) alerts.AddRange(ZoneCheck(pal, DispatchZones, plant, "DOCK", user, device, k.PicklistNo));
        if (pal.HomePlant != plant) throw new ApiError(400, $"Foreign pallet: {pal.PalletNo} belongs to {pal.HomePlant}");
        if (pal.Status != "AVAILABLE") throw new ApiError(400, $"Pallet {pal.PalletNo} is {pal.Status}" + (pal.PicklistNo != null ? $" ({pal.PicklistNo})" : ""));
        if (pal.CurrentTag != null && await db.Tags.FindAsync(pal.CurrentTag) is { Status: "RETIRED" } t) throw new ApiError(400, $"Tag {t.TagNo} is retired");
        if (!IsBench(k) && !IsGcs(k))
        {
            await db.SaveChangesAsync();
            if (await db.PickListLines.CountAsync(x => x.PicklistNo == k.PicklistNo) >= k.Qty) throw new ApiError(400, $"Pallet quantity {k.Qty} already reached");
        }
        PalletRules.Move(db, pal, "ALLOCATED", "DOCK_SCAN", user, device, eventId, plant, reference: k.PicklistNo);
        pal.PicklistNo = k.PicklistNo;
        db.PickListLines.Add(new PickListLine { PicklistNo = k.PicklistNo, PalletNo = pal.PalletNo, UserId = user, DeviceId = device });
    }

    async Task<bool> PickLpn(PickList k, Lpn l, Pallet pal, string? user)
    {
        if (l.PlantCode != k.PlantCode) throw new ApiError(400, $"LPN {l.LpnNo} belongs to plant {l.PlantCode}");
        if (IsGcs(k))                    // part card at the vehicle: the Bench already picked / PDI'd / invoiced it
        {
            if (l.Status == "PICKED" && l.PicklistNo == k.PicklistNo) return false;
            if (l.Status == "DISPATCHED") throw new ApiError(400, $"LPN {l.LpnNo} already dispatched ({l.PicklistNo})");
            if (l.PicklistNo != null && l.PicklistNo != k.PicklistNo && l.Status == "PICKED") throw new ApiError(400, $"LPN {l.LpnNo} is loaded on {l.PicklistNo}");
            if (l.Status == "RESERVED" && l.ReservedFor != null && l.ReservedFor != k.PicklistNo && l.ReservedFor.StartsWith("GCS-"))
                throw new ApiError(400, $"LPN {l.LpnNo} belongs to GCS {(await db.PickLists.FindAsync(l.ReservedFor))?.GcsNo ?? l.ReservedFor} - wrong vehicle");
            (l.Status, l.PicklistNo, l.ReservedFor, l.PalletNo, l.UpdatedAt) = ("PICKED", k.PicklistNo, k.PicklistNo, pal.PalletNo, DateTime.UtcNow);
            db.PickListLpns.Add(new PickListLpn { PicklistNo = k.PicklistNo, LpnNo = l.LpnNo, PalletNo = pal.PalletNo, PartNo = l.PartNo, Qty = l.Qty, UserId = user, PdiResult = "OK" });
            return true;
        }
        var bench = IsBench(k);
        if (bench && l.ReservedFor != k.PicklistNo && l.PicklistNo != k.PicklistNo)
            throw new ApiError(400, $"LPN {l.LpnNo} is not on Dispatch Bench trip {k.ExtRef}" + (l.ReservedFor != null ? $" (it is on {l.ReservedFor})" : ""));
        if (!bench && l.PartNo != k.PartNo) throw new ApiError(400, $"LPN {l.LpnNo} is part {l.PartNo}; pick list needs {k.PartNo}");
        if (l.Status == "PICKED" && l.PicklistNo == k.PicklistNo) return false;
        if (l.Status == "RESERVED" && l.ReservedFor != k.PicklistNo) throw new ApiError(400, $"LPN {l.LpnNo} is reserved for {l.ReservedFor}");
        if (l.Status is not ("AVAILABLE" or "RESERVED")) throw new ApiError(400, $"LPN {l.LpnNo} is {l.Status}" + (l.PicklistNo != null ? $" ({l.PicklistNo})" : ""));
        if (l.WmsMissing) throw new ApiError(400, $"LPN {l.LpnNo} not in latest WMS stock - upload WMS / check");
        var picked = await PickedQty(k.PicklistNo); var need = k.PartQty ?? 0;
        if (picked + l.Qty > need) throw new ApiError(400, $"LPN {l.LpnNo} qty {l.Qty} exceeds pick list balance ({need - picked})");
        if (l.Status == "AVAILABLE")    // swap: free a not-yet-picked reservation so the reserved total stays within need
        {
            var res = await db.Lpns.Where(x => x.ReservedFor == k.PicklistNo && x.Status == "RESERVED").OrderBy(x => x.Qty).ToListAsync();
            var over = picked + l.Qty + res.Sum(x => x.Qty) - need;
            foreach (var x in res) { if (over <= 0) break; (x.Status, x.ReservedFor, x.ReservedAt) = ("AVAILABLE", null, null); over -= x.Qty; }
        }
        (l.Status, l.PicklistNo, l.ReservedFor, l.PalletNo, l.UpdatedAt) = ("PICKED", k.PicklistNo, k.PicklistNo, pal.PalletNo, DateTime.UtcNow);
        db.PickListLpns.Add(new PickListLpn { PicklistNo = k.PicklistNo, LpnNo = l.LpnNo, PalletNo = pal.PalletNo, PartNo = l.PartNo, Qty = l.Qty, UserId = user });
        return true;
    }

    async Task Refresh(Pallet pal) { await db.SaveChangesAsync(); await zones.RefreshLoad(pal); }

    public async Task<(string, List<string>)> Scan(PickList k, string scanned, string plant, string? palletScan, string? user, string? device, string? eventId)
    {
        var alerts = new List<string>();
        if (k.Status != "OPEN") throw new ApiError(400, $"Pick list is {k.Status}");
        var (kind, l, pal) = await ResolveAny(scanned);
        if (kind is null && IsGcs(k) && LooksLikeLpn(scanned))       // a card we have never seen: Bench stock is not mirrored here
        {
            var s = scanned.Trim(); var lno = CardPallets.PartCardNo(s) ?? (s.Contains('.') ? s[(s.LastIndexOf('.') + 1)..].ToUpperInvariant() : s);
            l = new Lpn { LpnNo = lno.Length > 40 ? lno[..40] : lno, PlantCode = plant, PartNo = "?", Qty = 0, Subinventory = "GCS" };
            db.Lpns.Add(l); kind = "LPN";
        }
        if (pal is null && palletScan is null && await CardPallets.FromCard(db, scanned, plant, "FGWH", user, device, "dock") is { } cpal)
        {                                             // pallet without QR yet: the pallet number on its card is the pallet
            pal = cpal; kind ??= "PALLET";
            if (l != null && l.PalletNo is null) l.PalletNo = cpal.PalletNo;
        }
        if (kind == "LPN" && IsGcs(k))               // check against the part cards listed in the GCS file
        {
            var exp = db.GcsLpns.Where(x => x.PicklistNo == k.PicklistNo);
            if (await exp.AnyAsync() && !await exp.AnyAsync(x => x.LpnNo == l!.LpnNo))
            {
                var other = await (from g in db.GcsLpns join p in db.PickLists on g.PicklistNo equals p.PicklistNo
                                   where g.LpnNo == l!.LpnNo && p.Status == "OPEN" select p).FirstOrDefaultAsync();
                if (other != null) throw new ApiError(400, $"Part card {l!.LpnNo} belongs to GCS {other.GcsNo} - wrong vehicle");
                throw new ApiError(400, $"Part card {l!.LpnNo} is NOT in GCS {k.GcsNo} - not PDI passed for this vehicle. STOP: do PDI first, keep it off the vehicle");
            }
        }
        if (IsGcs(k) && kind is "PALLET" or "LPN")    // the GCS file names the pallets by type + serial
        {
            var chk = pal;
            if (palletScan != null && (await ResolveAny(palletScan)).Pal is { } p2) chk = p2;
            if (chk != null)
            {
                var other = await (from g in db.GcsLpns join p in db.PickLists on g.PicklistNo equals p.PicklistNo
                                   where g.PalletNo == chk.PalletNo && g.PicklistNo != k.PicklistNo && p.Status == "OPEN" select p).FirstOrDefaultAsync();
                var mine = await db.GcsLpns.AnyAsync(x => x.PicklistNo == k.PicklistNo && x.PalletNo == chk.PalletNo);
                if (other != null && !mine) throw new ApiError(400, $"Pallet {Loading.ShortRef(chk.PalletNo)} belongs to GCS {other.GcsNo} - wrong vehicle");
                if (!mine && await db.GcsLpns.AnyAsync(x => x.PicklistNo == k.PicklistNo && x.PalletNo != null)) alerts.Add($"Pallet {Loading.ShortRef(chk.PalletNo)} is NOT in GCS {k.GcsNo} - check");
            }
        }
        if (palletScan != null)                        // operator scanned both: links the LPN to the pallet
        {
            var (k2, l2, p2) = await ResolveAny(palletScan);
            if (k2 == "PALLET" && CardPallets.Parse(scanned) is { } ci && (await CardPallets.Existing(db, ci, plant)).Pal is { } cardPal
                && CardPallets.Mismatch(cardPal, p2!) is { } mm) throw new ApiError(400, mm);       // the lock
            if (kind == "PALLET" && k2 == "LPN") { kind = "LPN"; l = l2; }
            else if (k2 == "PALLET")
            {
                if (l?.PalletNo != null && l.PalletNo != p2!.PalletNo) alerts.Add($"LPN {l.LpnNo} re-linked {l.PalletNo} -> {p2.PalletNo}");
                pal = p2;
            }
        }
        if (kind is null) throw new ApiError(400, $"Unknown LPN / tag {Short(scanned)}");

        if (k.DispatchType == "EMPTY_RETURN")
        {
            if (kind != "PALLET") throw new ApiError(400, "Empty return: scan the pallet, not an LPN");
            if (pal!.HomePlant != k.ToPlant) throw new ApiError(400, $"{pal.PalletNo} belongs to {pal.HomePlant}, this return is for {k.ToPlant}");
            if (pal.Status is not ("HELD" or "IN_WIP") || pal.LocationPlant != plant) throw new ApiError(400, $"{pal.PalletNo} is {pal.Status} at {pal.LocationPlant ?? "-"} - not available for return");
            if (pal.LoadState == "LOADED")
            {
                if (await db.Lpns.AnyAsync(x => x.PalletNo == pal.PalletNo && (x.Status == "AVAILABLE" || x.Status == "RESERVED" || x.Status == "PICKED")))
                    throw new ApiError(400, $"{pal.PalletNo} still LOADED ({pal.LoadRef}) - consume / unload before returning");
                alerts.Add(zones.Miss(pal, plant, "EMPTY_RETURN", "WIP_EMPTY", "EMPTY", "AUTO_CORRECTED",
                    $"{pal.PalletNo} shown LOADED but scanned for empty return - WIP consumption not recorded", user, device, k.PicklistNo));
            }
            if (k.LoadPoint == "YARD") alerts.AddRange(ZoneCheck(pal, ["YARD"], plant, "YARD_RETURN", user, device, k.PicklistNo));
            else
            {
                await db.SaveChangesAsync();
                if (await db.PickListLines.CountAsync(x => x.PicklistNo == k.PicklistNo) >= k.Qty) throw new ApiError(400, $"Pallet quantity {k.Qty} already reached");
            }
            PalletRules.Move(db, pal, "ALLOCATED", "EMPTY_RETURN_SCAN", user, device, eventId, plant, reference: k.PicklistNo, force: true);
            pal.PicklistNo = k.PicklistNo; Zones.SetLoad(pal, "EMPTY");
            db.PickListLines.Add(new PickListLine { PicklistNo = k.PicklistNo, PalletNo = pal.PalletNo, UserId = user, DeviceId = device });
            return ($"{pal.PalletNo} EMPTY -> {k.ToPlant}", alerts);
        }
        if (!PartTypes.Contains(k.DispatchType))      // pallet-only (legacy)
        {
            if (kind != "PALLET") throw new ApiError(400, "This pick list is pallet-only; scan the pallet");
            await AllocPallet(k, pal!, plant, user, device, eventId, alerts);
            return (pal!.PalletNo, alerts);
        }
        if (kind == "LPN")
        {
            if (pal is null) throw new ApiError(400, $"LPN {l!.LpnNo} not linked to a pallet - scan the pallet together with the LPN");
            await AllocPallet(k, pal, plant, user, device, eventId, alerts);
            await PickLpn(k, l!, pal, user);
            await Refresh(pal);
            return ($"LPN {l!.LpnNo} ({l.PartNo} x{l.Qty}) on {pal.PalletNo}", alerts);
        }
        // pallet scanned -> its part cards
        var lq = await db.Lpns.Where(x => x.PalletNo == pal!.PalletNo && (x.Status == "AVAILABLE" || x.Status == "RESERVED")).ToListAsync();
        var lp = IsGcs(k) ? lq.Where(x => !(x.ReservedFor != null && x.ReservedFor != k.PicklistNo && x.ReservedFor.StartsWith("GCS-"))).ToList()
               : IsBench(k) ? lq.Where(x => x.ReservedFor == k.PicklistNo).ToList() : lq.Where(x => x.PartNo == k.PartNo).ToList();
        if (IsGcs(k) && lp.Count > 0)
        {
            var expL = await db.GcsLpns.Where(x => x.PicklistNo == k.PicklistNo).Select(x => x.LpnNo).ToListAsync();
            var extra = lp.Where(x => expL.Count > 0 && !expL.Contains(x.LpnNo)).Select(x => x.LpnNo).ToList();
            if (extra.Count > 0) throw new ApiError(400, $"Pallet {Loading.ShortRef(pal!.PalletNo)} carries part card(s) {string.Join(", ", extra.Take(5))} NOT in GCS {k.GcsNo} - not PDI passed for this vehicle. STOP");
        }
        if (lp.Count == 0 && IsGcs(k))               // loading by pallet tag only: part cards may come later or not at all
        {
            await AllocPallet(k, pal!, plant, user, device, eventId, alerts);
            Zones.SetLoad(pal!, "LOADED", $"GCS {k.GcsNo}");
            return ($"{pal!.PalletNo} loaded on GCS {k.GcsNo}", alerts);
        }
        if (lp.Count == 0)
        {
            var others = await db.Lpns.Where(x => x.PalletNo == pal!.PalletNo && (x.Status == "AVAILABLE" || x.Status == "RESERVED" || x.Status == "PICKED")).Select(x => x.PartNo).ToListAsync();
            if (others.Count > 0) throw new ApiError(400, $"{pal!.PalletNo} carries {string.Join(", ", others.Distinct().Order())} - not part {k.PartNo}");
            throw new ApiError(400, $"No LPN linked to {pal!.PalletNo} - scan the LPN label (pallet will link)");
        }
        await AllocPallet(k, pal!, plant, user, device, eventId, alerts);
        var done = new List<string>();
        foreach (var x in lp) if (await PickLpn(k, x, pal!, user)) done.Add(x.LpnNo);
        await Refresh(pal!);
        return ($"{pal!.PalletNo}: {done.Count} LPN ({string.Join(", ", done)})", alerts);
    }

    public async Task ReleasePallet(PickList k, Pallet pal, string plant, string? user, string? device, string? eventId)
    {
        db.PickListLines.RemoveRange(await db.PickListLines.Where(x => x.PicklistNo == k.PicklistNo && x.PalletNo == pal.PalletNo).ToListAsync());
        PalletRules.Move(db, pal, pal.HomePlant != plant ? "HELD" : "AVAILABLE", "DOCK_UNSCAN", user, device, eventId, plant, reference: k.PicklistNo, force: true);
        pal.PicklistNo = null;
        await Refresh(pal);
    }

    public async Task<string> Unscan(PickList k, string scanned, string plant, string? user, string? device, string? eventId)
    {
        if (k.Status != "OPEN") throw new ApiError(400, $"Pick list is {k.Status}; cannot remove");
        var (kind, l, pal) = await ResolveAny(scanned);
        if (kind == "LPN")
        {
            var row = await db.PickListLpns.FirstOrDefaultAsync(x => x.PicklistNo == k.PicklistNo && x.LpnNo == l!.LpnNo) ?? throw new ApiError(400, "LPN not on this pick list");
            db.PickListLpns.Remove(row);
            (l!.Status, l.PicklistNo) = ("RESERVED", null);            // stays reserved for this list
            await db.SaveChangesAsync();
            if (pal != null && !await db.PickListLpns.AnyAsync(x => x.PicklistNo == k.PicklistNo && x.PalletNo == pal.PalletNo))
                await ReleasePallet(k, pal, plant, user, device, eventId);
            return $"LPN {l.LpnNo} removed";
        }
        if (kind == "PALLET")
        {
            if (pal!.PicklistNo != k.PicklistNo || pal.Status != "ALLOCATED") throw new ApiError(400, "Pallet not on this pick list");
            foreach (var row in await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo && x.PalletNo == pal.PalletNo).ToListAsync())
            {
                if (await db.Lpns.FindAsync(row.LpnNo) is { } x) (x.Status, x.PicklistNo) = ("RESERVED", null);
                db.PickListLpns.Remove(row);
            }
            await ReleasePallet(k, pal, plant, user, device, eventId);
            return $"{pal.PalletNo} removed";
        }
        throw new ApiError(400, "Unknown scan");
    }
}
