using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Gcs;

public record GateOutIn(string scanned, bool manual_override = false, string? supervisor_pin = null, string? remarks = null);

/// <summary>OUT gate: Security scans the CHALLAN only; the approved load is dispatched, pallets go AT_CUSTOMER (holding days start).
/// One gate only: the load is claimed in one UPDATE. Developed by RYZ Systems</summary>
public class GateOut(AppDb db)
{
    static readonly Dictionary<string, List<DateTime>> PinFails = new();

    /// <summary>Supervisor of the plant (or central) whose PIN matches; 5 wrong PINs in 10 minutes pause PIN use.</summary>
    public async Task<User?> VerifyPin(string? plant, string? pin)
    {
        if (string.IsNullOrEmpty(pin)) return null;
        var key = plant ?? "*"; var now = DateTime.UtcNow;
        lock (PinFails)
        {
            var f = PinFails.GetValueOrDefault(key)?.Where(t => now - t < TimeSpan.FromMinutes(10)).ToList() ?? [];
            if (f.Count >= 5) throw new ApiError(429, "Too many wrong supervisor PINs - PIN use paused for 10 minutes");
            PinFails[key] = f;
        }
        foreach (var u in await db.Users.Where(x => x.SupervisorAllowed && x.Active && (plant == null || x.PlantCode == plant || x.PlantCode == null)).ToListAsync())
            if (u.SupervisorPinHash != null && AuthService.CheckPw(pin, u.SupervisorPinHash)) return u;
        lock (PinFails) PinFails[key].Add(now);
        return null;
    }

    public async Task<Dictionary<string, object?>> Scan(GateOutIn body, Principal p, HttpContext ctx, AuthService auth)
    {
        var sc = body.scanned.Trim();
        if (sc.StartsWith("AIS1|GCS|")) throw new ApiError(400, "OUT gate: scan the CHALLAN QR, not the GCS");
        if (sc.StartsWith("CHL|")) sc = sc.Split('|')[1];
        var k = await db.PickLists.Where(x => x.PlantCode == p.Plant && x.ChallanNo == sc && x.Status != "LINKED").OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync()
                ?? throw new ApiError(404, $"No load found for challan {sc} - HOLD VEHICLE");
        return await Out(k, body with { scanned = k.ChallanNo! }, p, ctx, auth);
    }

    public async Task<Dictionary<string, object?>> Out(PickList k, GateOutIn body, Principal p, HttpContext ctx, AuthService auth)
    {
        var no = k.PicklistNo;
        if ((k.Remarks ?? "").StartsWith("GCS CANCELLED in ERP"))
            throw new ApiError(400, $"GCS {k.GcsNo ?? no} was CANCELLED in the ERP - HOLD VEHICLE; admin: Remove it on the GCS inbox page");
        if (k.Status != "APPROVED") throw new ApiError(400, $"Vehicle not approved by logistics (status {k.Status})");
        var sc = body.scanned.Trim();
        if (sc.StartsWith("CHL|")) sc = sc.Split('|')[1];
        if (sc != k.ChallanNo && !body.manual_override) throw new ApiError(400, "Scan the CHALLAN of this vehicle - hold vehicle");
        if (body.manual_override && await VerifyPin(k.PlantCode, body.supervisor_pin) is null) throw new ApiError(403, "Supervisor PIN required for manual override");
        var lines = await db.PickListLines.Where(x => x.PicklistNo == no).ToListAsync();
        var wrong = new List<string>();
        foreach (var l in lines)
        {
            var pal = await db.Pallets.FindAsync(l.PalletNo);
            if (pal is null || pal.Status != "ALLOCATED" || pal.PicklistNo != no)
                wrong.Add($"{l.PalletNo} ({pal?.Status ?? "unknown"}{(pal?.PicklistNo is { } other && other != no ? " " + other : "")})");
        }
        if (wrong.Count > 0) throw new ApiError(400, $"{wrong.Count} pallet(s) on this load are no longer on it: {string.Join(", ", wrong.Take(5))} - HOLD VEHICLE, check with logistics");
        if (!body.manual_override && k.LoadPoint != "YARD")
        {
            var notLoaded = lines.Where(l => l.LoadedAt is null).ToList();
            if (notLoaded.Count > 0)
                throw new ApiError(400, $"{notLoaded.Count} of {lines.Count} pallet(s) not loaded by Security: {string.Join(", ", notLoaded.Take(5).Select(l => Loading.ShortRef(l.PalletNo)))} - HOLD VEHICLE");
        }
        // one OUT gate only: claim the load in one step
        var got = await db.PickLists.Where(x => x.PicklistNo == no && x.Status == "APPROVED").ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DISPATCHED"));
        if (got == 0) throw new ApiError(400, "Vehicle already gated out");
        var dest = k.DispatchType == "STOCK_TRANSFER" ? k.ToPlant : k.CustomerCode;
        foreach (var l in lines)
        {
            var pal = (await db.Pallets.FindAsync(l.PalletNo))!;
            db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "GATE_OUT", FromStatus = pal.Status, ToStatus = "AT_CUSTOMER",
                                                     PlantCode = pal.LocationPlant, CustomerCode = dest, RefDoc = k.ChallanNo, UserId = p.User.UserId });
            pal.Status = "AT_CUSTOMER"; pal.CustomerCode = dest; pal.DispatchDate = DateTime.UtcNow; pal.LocationPlant = null; pal.ChallanRef = k.ChallanNo;
            pal.Zone = null; pal.LoadState = "LOADED"; pal.LoadRef = $"{k.PartNo} inv {k.InvoiceNo}"; pal.LoadChangedAt = DateTime.UtcNow; pal.UpdatedAt = DateTime.UtcNow;
        }
        k.Status = "DISPATCHED";
        auth.Audit(p, "GATE_OUT" + (body.manual_override ? "_OVERRIDE" : ""), "picklist", no, ctx, newValue: body with { supervisor_pin = null });
        await db.SaveChangesAsync();
        return Row.Of(k);
    }
}
