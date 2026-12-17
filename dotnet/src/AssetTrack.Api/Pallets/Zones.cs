using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Pallets;

/// <summary>In-plant zones and other-plant receipt - same rules as lpn.py. FGWH is the centre for finished goods:
/// Production -> FGWH -> Main Dispatch / Packing -> customer; FGWH -> Production only with a reason (rejection / damage / lot-out).
/// Empty pallets: Yard &lt;-&gt; Production, Yard -> Packing, every area back to the Yard. A skipped move is recorded and corrected.
/// Developed by RYZ Systems</summary>
public class Zones(AppDb db, Loading loading)
{
    public static readonly string[] All = ["YARD", "PRODUCTION", "FGWH", "DISPATCH", "PACKING"];
    static readonly (string, string)[] Moves = [("YARD", "PRODUCTION"), ("PRODUCTION", "FGWH"), ("FGWH", "DISPATCH"), ("FGWH", "PACKING"), ("FGWH", "PRODUCTION"),
        ("YARD", "PACKING"), ("PACKING", "YARD"), ("DISPATCH", "YARD"), ("PRODUCTION", "YARD"), ("FGWH", "YARD")];
    static readonly Dictionary<(string, string), string> NoMove = new()
    {
        [("PRODUCTION", "DISPATCH")] = "Production -> Main Dispatch is not allowed - finished goods go to FGWH first",
        [("PRODUCTION", "PACKING")] = "Production -> Packing is not allowed - finished goods go to FGWH first",
        [("DISPATCH", "PACKING")] = "No movement between Main Dispatch and Packing - both ship to customers",
        [("PACKING", "DISPATCH")] = "No movement between Main Dispatch and Packing - both ship to customers",
    };
    static readonly string[] ReturnReasons = ["REJECTION", "DAMAGE", "LOT_OUT"];
    static readonly Dictionary<string, string> MoveLoad = new() { ["PRODUCTION"] = "EMPTY", ["FGWH"] = "LOADED", ["DISPATCH"] = "LOADED", ["PACKING"] = "LOADED", ["YARD"] = "EMPTY" };
    public static readonly string[] ReceiptZones = ["FGWH", "PACKING"];
    public static List<string> RouteNames => Moves.Select(m => $"{m.Item1}>{m.Item2}").Order().ToList();
    static readonly string[] LiveLpn = ["AVAILABLE", "RESERVED", "PICKED", "PDI_OK"];
    static readonly Dictionary<string, string> Role = new()
    {
        ["DOCK_SCAN"] = "FGWH", ["OUT_GATE"] = "SEC_OUT", ["RETURN_SLIP"] = "SEC_IN", ["YARD_IN"] = "YARD", ["PDI"] = "QA",
        ["MOVE_YARD_PRODUCTION"] = "YARD", ["MOVE_PRODUCTION_FGWH"] = "FGWH", ["MOVE_PRODUCTION_PACKING"] = "FGWH", ["MOVE_FGWH_PACKING"] = "FGWH",
        ["MOVE_FGWH_DISPATCH"] = "FGWH", ["MOVE_FGWH_PRODUCTION"] = "FGWH", ["MOVE_PACKING_YARD"] = "YARD", ["MOVE_DISPATCH_YARD"] = "YARD",
    };

    public static void SetZone(Pallet pal, string? zone) { pal.Zone = zone; pal.ZoneAt = DateTime.UtcNow; }
    public static void SetLoad(Pallet pal, string state, string? reference = null)
    {
        if (pal.LoadState != state || reference != null && pal.LoadRef != reference)
        {
            pal.LoadState = state; pal.LoadRef = string.IsNullOrEmpty(reference) ? null : reference.Length > 60 ? reference[..60] : reference; pal.LoadChangedAt = DateTime.UtcNow;
        }
    }

    public string Miss(Pallet? pal, string? plant, string detected, string missed, string expected, string action, string message,
        string? user, string? device, string? cur = null, string? lpn = null)
    {
        db.ScanMisses.Add(new ScanMiss
        {
            PlantCode = plant, PalletNo = pal?.PalletNo, LpnNo = lpn, DetectedAt = detected, MissedPoint = missed, FoundStatus = pal?.Status,
            ExpectedStatus = expected, LastRef = pal?.ChallanRef ?? pal?.PicklistNo, CurrentRef = cur, Action = action,
            Message = message.Length > 300 ? message[..300] : message, UserId = user, DeviceId = device, ResponsibleRole = Role.GetValueOrDefault(missed),
        });
        return $"MISSED SCAN ({missed}): {message}";
    }

    async Task<List<Lpn>> Live(string palletNo) => await db.Lpns.Where(l => l.PalletNo == palletNo && LiveLpn.Contains(l.Status)).ToListAsync();

    public async Task RefreshLoad(Pallet pal)
    {
        var live = await Live(pal.PalletNo);
        if (live.Count > 0)
        {
            var parts = string.Join(",", live.Select(l => l.PartNo).Distinct().Order());
            SetLoad(pal, "LOADED", $"{(parts.Length > 40 ? parts[..40] : parts)} x{live.Sum(l => l.Qty)} ({live.Count} LPN)");
        }
        else if (pal.LoadState == "LOADED" && pal.Status is "AVAILABLE" or "ALLOCATED") SetLoad(pal, "EMPTY");
    }

    /// <summary>The scanned code is a pallet card (LPN / part card on the pallet), not the pallet QR.</summary>
    public async Task<Lpn?> Card(string scanned)
    {
        var s = (scanned ?? "").Trim();
        return await db.Lpns.FindAsync(s) ?? (CardPallets.PartCardNo(s) is { } pc ? await db.Lpns.FindAsync(pc) : null)
               ?? (s.Contains('.') && !s.StartsWith('{') && !s.StartsWith("AIS1|") ? await db.Lpns.FindAsync(s[(s.LastIndexOf('.') + 1)..].ToUpperInvariant()) : null);
    }
    public async Task<bool> IsPalletQr(string scanned) => await loading.Resolve(scanned) != null || Loading.ParsePalletQr(scanned.Trim()) != null;

    public static List<(string, string)>? RouteOf(string frm, string to) => Route(frm, to);
    public Task<bool> ReturnedToProductionPublic(Pallet pal) => ReturnedToProduction(pal);

    static List<(string, string)>? Route(string frm, string to)
    {
        if (frm == to) return [];
        var seen = new HashSet<string> { frm }; var q = new Queue<(string, List<(string, string)>)>(); q.Enqueue((frm, []));
        while (q.Count > 0)
        {
            var (cur, path) = q.Dequeue();
            foreach (var (a, b) in Moves)
                if (a == cur && seen.Add(b))
                {
                    var np = new List<(string, string)>(path) { (a, b) };
                    if (b == to) return np;
                    q.Enqueue((b, np));
                }
        }
        return null;
    }

    async Task<bool> ReturnedToProduction(Pallet pal)
    {
        if (pal.Zone != "PRODUCTION") return false;
        var h = await db.PalletHistory.Where(x => x.PalletNo == pal.PalletNo && x.EventType.StartsWith("MOVE_")).OrderByDescending(x => x.Id).FirstOrDefaultAsync();
        return h?.EventType == "MOVE_FGWH_PRODUCTION";
    }

    /// <summary>Loaded pallet from another AIS plant -> FGWH / Packing, IN_WIP (material being used).</summary>
    public async Task<(string, List<string>)> ReceiveFromPlant(Pallet pal, string zone, string plant, string? user, string? device, string? eventId, string? reference = null)
    {
        zone = zone.ToUpperInvariant();
        if (!ReceiptZones.Contains(zone)) throw new ApiError(400, "Other-plant material is received at FGWH or Packing only");
        if (pal.HomePlant == plant) throw new ApiError(400, $"{pal.PalletNo} is our own pallet - use Yard in-ward / internal move");
        var alerts = new List<string>();
        if (pal.Status is "HELD" or "IN_WIP" && pal.LocationPlant == plant) return ($"{pal.PalletNo} already received ({pal.Zone})", alerts);
        if (pal.Status is "AT_CUSTOMER" or "IN_TRANSIT" && pal.ChallanRef != null
            && !await db.GateEntries.AnyAsync(x => x.PlantCode == plant && x.Kind == "CHALLAN" && x.RefNo == pal.ChallanRef))
            throw new ApiError(400, $"Challan {pal.ChallanRef} of {pal.PalletNo} is not endorsed at the IN gate - HOLD, send the vehicle to the IN gate");
        if (pal.Status is not ("AT_CUSTOMER" or "IN_TRANSIT"))
            alerts.Add(Miss(pal, plant, $"RECEIPT_{zone}", "OUT_GATE", "dispatched by home plant", "ALERT",
                $"{pal.PalletNo} received from {pal.HomePlant} but its dispatch was not scanned there (was {pal.Status})", user, device, reference));
        else if (pal.CustomerCode != null && pal.CustomerCode != plant)
            alerts.Add(Miss(pal, plant, $"RECEIPT_{zone}", "WRONG_DESTINATION", $"dispatched to {plant}", "ALERT",
                $"{pal.PalletNo} was dispatched to {pal.CustomerCode} but arrived at {plant}", user, device, reference));
        var src = pal.ChallanRef;
        PalletRules.Move(db, pal, "IN_WIP", $"PLANT_RECEIPT_{zone}", user, device, eventId, plant, reference: reference ?? src, remarks: $"from {pal.HomePlant}", force: true);
        pal.CustomerCode = null;
        SetZone(pal, zone); SetLoad(pal, "LOADED", $"from {pal.HomePlant} {src}".Trim());
        return ($"{pal.PalletNo} received at {zone} from {pal.HomePlant} (LOADED, in WIP)", alerts);
    }

    public async Task<(string, List<string>)> Move(Pallet pal, string toZone, string plant, string? load, string? user, string? device, string? eventId, string? remarks)
    {
        toZone = toZone.ToUpperInvariant(); load = string.IsNullOrEmpty(load) ? null : load.ToUpperInvariant();
        if (!All.Contains(toZone)) throw new ApiError(400, $"Zone must be one of {string.Join(", ", All)}");
        var alerts = new List<string>(); var st = pal.Status;
        if (st is "DISCONTINUED" or "DAMAGED" or "UNDER_REPAIR") throw new ApiError(400, $"{pal.PalletNo} is {st}");
        if (st == "ALLOCATED") throw new ApiError(400, $"{pal.PalletNo} is on pick list {pal.PicklistNo} - remove it at dock first");
        if (pal.LocationPlant != plant || st is "AT_CUSTOMER" or "IN_RETURN" or "IN_TRANSIT")        // arriving from outside the plant
        {
            var foreign = pal.HomePlant != plant;
            if (foreign && st is "AT_CUSTOMER" or "IN_TRANSIT" && (pal.CustomerCode is null || pal.CustomerCode == plant))
            {
                if (!ReceiptZones.Contains(toZone)) throw new ApiError(400, $"{pal.PalletNo} is other-plant material ({pal.HomePlant}) - receive it at FGWH or Packing");
                return await ReceiveFromPlant(pal, toZone, plant, user, device, eventId);
            }
            var a = Miss(pal, plant, $"MOVE_{toZone}", st == "AT_CUSTOMER" ? "RETURN_SLIP" : "YARD_IN", $"at {plant}", "AUTO_CORRECTED",
                $"{pal.PalletNo} was {st} at {pal.LocationPlant ?? pal.CustomerCode ?? "-"}; inward not scanned", user, device);
            alerts.Add(a);
            PalletRules.Move(db, pal, foreign ? "HELD" : "AVAILABLE", "AUTO_RECEIVE_MISSED_SCAN", user, device, plant: plant, remarks: a, force: true);
            SetLoad(pal, "EMPTY"); SetZone(pal, "YARD");
        }
        var frm = pal.Zone ?? "YARD";
        if (frm == toZone) return ($"{pal.PalletNo} already in {toZone}", alerts);
        var live = await Live(pal.PalletNo);
        if (frm == "PRODUCTION" && toZone != "FGWH" && live.Count > 0 && await ReturnedToProduction(pal))
            throw new ApiError(400, $"{pal.PalletNo} was returned to Production with parts on it - unload its part cards first, or move it back to FGWH");
        if (NoMove.TryGetValue((frm, toZone), out var no) && !(frm == "PRODUCTION" && toZone == "PACKING" && load == "EMPTY")) throw new ApiError(400, no);
        if (frm is "DISPATCH" or "PACKING" && toZone == "PRODUCTION" && live.Count > 0)
            throw new ApiError(400, $"{pal.PalletNo} carries parts - finished goods go back to Production only through FGWH (with a reason)");
        if (frm == "FGWH" && toZone == "PRODUCTION")
        {
            var why = (remarks ?? "").ToUpperInvariant().Replace("-", "_").Replace(" ", "_");
            if (!ReturnReasons.Any(why.Contains)) throw new ApiError(400, "FGWH -> Production: give the reason - Rejection, Damage or Lot-out");
            load = "LOADED";                              // a return of finished goods: the parts stay on the pallet
        }
        if (!Moves.Contains((frm, toZone)) && Route(frm, toZone) is { Count: > 0 } r)
        {
            foreach (var (a, b) in r[..^1])
                alerts.Add(Miss(pal, plant, $"MOVE_{toZone}", $"MOVE_{a}_{b}", $"zone {r[^1].Item1}", "AUTO_CORRECTED", $"{pal.PalletNo} shown in {frm}; move {a} -> {b} was not scanned", user, device));
            frm = r[^1].Item1;
        }
        var newLoad = load ?? MoveLoad[toZone];
        if (toZone == "YARD")
        {
            if (live.Any(l => l.Status is "PICKED" or "PDI_OK")) throw new ApiError(400, $"{pal.PalletNo} carries picked LPNs - cannot go to Pallet Yard");
            if (load == "LOADED") throw new ApiError(400, "Pallet Yard takes EMPTY pallets only - unload first");
            foreach (var l in live) l.PalletNo = null;                     // parts were unloaded in packing: stale link dropped
            foreach (var l in await db.Lpns.Where(x => x.PalletNo == pal.PalletNo && x.Status == "REJECTED").ToListAsync()) l.PalletNo = null;
            if (live.Count > 0) alerts.Add($"{live.Count} LPN unlinked from {pal.PalletNo} (Yard = empty only)");
            newLoad = "EMPTY";
        }
        if (toZone != "YARD" && pal.HomePlant != plant && pal.Status == "HELD") PalletRules.Move(db, pal, "IN_WIP", "MOVE_TO_WIP", user, device, plant: plant, force: true);
        if (toZone == "YARD" && pal.Status == "IN_WIP") PalletRules.Move(db, pal, "HELD", "WIP_EMPTY_BACK", user, device, plant: plant, force: true);
        db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = $"MOVE_{frm}_{toZone}", FromStatus = pal.Status, ToStatus = pal.Status,
            PlantCode = plant, UserId = user, DeviceId = device, EventId = eventId, Remarks = remarks });
        SetZone(pal, toZone);
        if (newLoad == "LOADED" && live.Count > 0 && toZone != "YARD") await RefreshLoad(pal);
        else SetLoad(pal, newLoad, newLoad == "LOADED" ? pal.LoadRef : null);
        pal.UpdatedAt = DateTime.UtcNow;
        return ($"{pal.PalletNo}: {frm} -> {toZone} ({pal.LoadState})", alerts);
    }
}
