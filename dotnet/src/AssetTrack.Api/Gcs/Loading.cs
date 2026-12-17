using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Gcs;

/// <summary>Security loads the vehicle pallet by pallet against the GCS; when every pallet the GCS names is on, loading finishes by
/// itself: challan number, status APPROVED, signed gate QR. Same rules as documents.py load_pallet / confirm. Developed by RYZ Systems</summary>
public class Loading(AppDb db, PdiMatch match, ServerOptions opt, AssetTrack.Api.Documents.PlantPrinter printer, AssetTrack.Api.Integration.Ebs ebs)
{
    static string? Cut(string? v, int n) => string.IsNullOrEmpty(v) ? null : v.Length > n ? v[..n] : v;
    static readonly Regex CardRe = new(@"^P\d{8,}$");

    /// <summary>AIS-CHN-F-02948-0000100 -> F-02948.</summary>
    public static string ShortRef(string? no) =>
        GcsApply.PalletIdRe.Match((no ?? "").ToUpperInvariant()) is { Success: true } m ? $"{m.Groups[2].Value}-{m.Groups[3].Value}" : no ?? "";

    public record QrInfo(string PalletNo, string? Owner, string? Type, DateTime? Mfg);

    /// <summary>Pallet label QR: JSON {"uniquePalletID":"AIS-AAB-ANF-00001-0000001",...} or the plain ID.</summary>
    public static QrInfo? ParsePalletQr(string? scanned)
    {
        var s = (scanned ?? "").Trim();
        if (s.Length == 0) return null;
        if (s.StartsWith('{'))
        {
            try
            {
                var d = JsonDocument.Parse(s).RootElement;
                string? G(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var pid = (G("uniquePalletID") ?? G("palletID") ?? G("pallet_no") ?? "").Trim().ToUpperInvariant();
                if (pid.Length == 0) return null;
                var m = GcsApply.PalletIdRe.Match(pid);
                DateTime? mfg = DateTime.TryParse((G("mfgDate") ?? "").PadRight(10)[..10], out var md) ? md : null;
                return new(pid, (G("ownerPlant") ?? (m.Success ? m.Groups[1].Value : null))?.ToUpperInvariant(),
                           (G("palletType") ?? (m.Success ? m.Groups[2].Value : null))?.ToUpperInvariant(), mfg);
            }
            catch (JsonException) { return null; }
        }
        var mm = GcsApply.PalletIdRe.Match(s.ToUpperInvariant());
        return mm.Success ? new(s.ToUpperInvariant(), mm.Groups[1].Value, mm.Groups[2].Value, null) : null;
    }

    public async Task<Pallet?> Resolve(string scanned)
    {
        var s = scanned.Trim();
        if (s.StartsWith('{') && ParsePalletQr(s) is { } q) s = q.PalletNo;
        if (await db.Tags.FindAsync(s) is { PalletNo: { } tp }) return await db.Pallets.FindAsync(tp);     // tag master first (as resolve_tag)
        return await db.Pallets.FindAsync(s) ?? await db.Pallets.FirstOrDefaultAsync(x => x.CurrentTag == s)
               ?? await AssetTrack.Api.Pallets.CardPallets.BindByLabel(db, s, null);      // first scan of the QR of a card pallet: bind + lock
    }

    public async Task<Pallet?> RegisterFromQr(QrInfo info, string plant, string user)
    {
        if (info.Owner is null || await db.Plants.FindAsync(info.Owner) is null || await db.Pallets.FindAsync(info.PalletNo) != null) return null;
        var own = info.Owner == plant;
        var pal = new Pallet { PalletNo = info.PalletNo, HomePlant = info.Owner, PalletType = info.Type, Status = own ? "AVAILABLE" : "HELD", LocationPlant = plant,
                               Zone = "YARD", LoadState = "EMPTY", PurchaseDate = info.Mfg, Notes = "registered from pallet QR at " + plant };
        db.Pallets.Add(pal);
        db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "QR_REGISTER", ToStatus = pal.Status, PlantCode = plant, UserId = user,
                                                 Remarks = $"new pallet label scanned (owner {info.Owner}, type {pal.PalletType})" });
        return pal;
    }

    /// <summary>Pallet registered after its GCS came: GCS lines naming it by type + serial (RW.3100) now point at it.</summary>
    async Task RelinkPallet(Pallet pal)
    {
        var m = GcsApply.PalletIdRe.Match(pal.PalletNo); if (!m.Success) return;
        var t = m.Groups[2].Value; var ser = int.Parse(m.Groups[3].Value);
        var open = await db.PickLists.Where(x => x.Status == "OPEN").Select(x => x.PicklistNo).ToListAsync();
        foreach (var g in await db.GcsLpns.Where(x => x.PalletNo == null && x.PalletRef != null && open.Contains(x.PicklistNo)).ToListAsync())
            if (Regex.Match(g.PalletRef!.Trim().ToUpperInvariant(), @"^([A-Z0-9]*?[A-Z])[.\- ]?0*(\d+)$") is { Success: true } mm && mm.Groups[1].Value == t && int.Parse(mm.Groups[2].Value) == ser)
                g.PalletNo = pal.PalletNo;
    }

    public static string Sig(string body, string secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)))[..8];

    /// <summary>AIS1|GCS|&lt;gcs&gt;|&lt;plant&gt;|&lt;customer&gt;|&lt;vehicle&gt;|&lt;pallets&gt;|&lt;yyMMddHHmm&gt;|&lt;sig8&gt; - same as the Python server.</summary>
    public string GcsQr(PickList k, int pallets)
    {
        var body = $"AIS1|GCS|{k.GcsNo}|{k.PlantCode}|{k.CustomerCode}|{k.VehicleNo ?? ""}|{pallets}|{k.UpdatedAt:yyMMddHHmm}";
        return $"{body}|{Sig(body, opt.JwtSecret)}";
    }

    public async Task<Dictionary<string, object?>> Row(PickList k)
    {
        var lines = await db.PickListLines.Where(x => x.PicklistNo == k.PicklistNo).OrderBy(x => x.ScannedAt).ToListAsync();
        var pals = lines.Select(l => new Dictionary<string, object?> { ["pallet_no"] = l.PalletNo, ["short"] = ShortRef(l.PalletNo), ["loaded"] = l.LoadedAt != null }).ToList();
        var have = lines.Select(l => l.PalletNo).ToHashSet();
        var gl = await db.GcsLpns.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync();
        var exp = gl.Where(g => g.PalletNo != null).Select(g => g.PalletNo!).Distinct().Order().ToList();
        var refs = gl.Where(g => g.PalletNo == null && g.PalletRef != null).Select(g => g.PalletRef!.Trim().ToUpperInvariant()).Distinct().Order().ToList();
        pals.AddRange(exp.Where(x => !have.Contains(x)).Select(x => new Dictionary<string, object?> { ["pallet_no"] = x, ["short"] = ShortRef(x), ["loaded"] = false }));
        pals.AddRange(refs.Select(x => new Dictionary<string, object?> { ["pallet_no"] = x, ["short"] = x, ["loaded"] = false }));
        var loaded = pals.Count(x => (bool)x["loaded"]!);
        var isGcs = k.Source == "GCS"; var isBench = BenchPull.BenchSources.Contains(k.Source);
        int? expected = exp.Count + refs.Count is > 0 and var n ? n : !isGcs && !isBench && k.Qty > 0 ? k.Qty : null;
        bool pdiOk = true; string? pdiMsg = null; string? trip = null;
        if ((isGcs || isBench) && k.Status == "OPEN")
        {
            var rc = await match.Reconcile(k);
            pdiOk = (bool)rc["ok"]!; pdiMsg = pdiOk ? null : string.Join("; ", (List<string>)rc["issues"]!); trip = (string?)rc["trip_no"];
        }
        return new()
        {
            ["picklist_no"] = k.PicklistNo, ["gcs_no"] = k.GcsNo, ["challan_no"] = k.ChallanNo, ["vehicle_no"] = k.VehicleNo, ["customer_code"] = k.CustomerCode,
            ["to_plant"] = k.ToPlant, ["dispatch_type"] = k.DispatchType, ["status"] = k.Status, ["total"] = Math.Max(pals.Count, expected ?? 0), ["loaded"] = loaded,
            ["expected"] = expected, ["can_finish"] = isGcs && k.Status == "OPEN" && loaded > 0 && pdiOk, ["pallets"] = pals,
            ["pdi_ok"] = pdiOk, ["pdi_msg"] = pdiMsg, ["bench_trip"] = trip
        };
    }

    public async Task<Dictionary<string, object?>> Load(PickList k, string scanned, Principal p, HttpContext ctx, AuthService auth)
    {
        var no = k.PicklistNo; scanned = scanned.Trim();
        if ((k.Remarks ?? "").StartsWith("GCS CANCELLED in ERP"))
            throw new ApiError(400, $"GCS {k.GcsNo ?? no} was CANCELLED in the ERP - HOLD VEHICLE; admin: Remove it on the GCS inbox page");
        if (k.Status is "DISPATCHED" or "CANCELLED" or "CLOSED") throw new ApiError(400, $"Load is {k.Status}");
        if (CardRe.IsMatch(scanned.ToUpperInvariant()) || await db.GcsLpns.AnyAsync(x => x.LpnNo == scanned.ToUpperInvariant()))
            throw new ApiError(400, "Vehicle loading: scan the pallet QR, not the pallet card");
        var pal = await Resolve(scanned);
        if (pal is null)
        {
            var info = ParsePalletQr(scanned);
            if (info != null && await db.Plants.FindAsync(info.Owner ?? "") is null)
                throw new ApiError(400, $"Pallet QR owner plant {info.Owner ?? "?"} is not in the Plant master - keep it off the vehicle");
            pal = info is null ? null : await RegisterFromQr(info, k.PlantCode, p.User.UserId);
            if (pal is null) throw new ApiError(400, $"Unknown pallet QR {scanned[..Math.Min(40, scanned.Length)]} - keep it off the vehicle");
            await RelinkPallet(pal);
            auth.Audit(p, "QR_REGISTER_AT_LOADING", "pallet", pal.PalletNo, ctx, newValue: new { gcs = k.GcsNo });
            await db.SaveChangesAsync();
        }
        var l = await db.PickListLines.FirstOrDefaultAsync(x => x.PicklistNo == no && x.PalletNo == pal.PalletNo);
        var isGcs = k.Source == "GCS";
        if ((isGcs || BenchPull.BenchSources.Contains(k.Source)) && l?.LoadedAt is null)
        {
            await RelinkPallet(pal); await db.SaveChangesAsync();
            var onPal = await db.GcsLpns.Where(x => x.PicklistNo == no && x.PalletNo == pal.PalletNo).Select(x => x.LpnNo).ToListAsync();
            var named = await db.GcsLpns.CountAsync(x => x.PicklistNo == no);
            var why = onPal.Count > 0 || named == 0 ? await match.CardBlock(k, onPal) : null;
            if (why != null)
            {
                auth.Audit(p, "LOAD_BLOCKED_PDI", "picklist", no, ctx, newValue: new { pallet = pal.PalletNo, why });
                await db.SaveChangesAsync();
                throw new ApiError(400, $"{ShortRef(pal.PalletNo)}: {why}");
            }
        }
        if (l is null && k.Status == "OPEN" && isGcs)
        {
            var gl = await db.GcsLpns.Where(x => x.PicklistNo == no).ToListAsync();
            var exp = gl.Where(g => g.PalletNo != null).Select(g => g.PalletNo).ToHashSet();
            var refs = gl.Where(g => g.PalletNo == null && g.PalletRef != null).ToList();
            if ((exp.Count > 0 || refs.Count > 0) && !exp.Contains(pal.PalletNo))
            {
                var openNos = await db.PickLists.Where(x => x.Status == "OPEN" && x.PicklistNo != no).Select(x => x.PicklistNo).ToListAsync();
                var other = await db.GcsLpns.Where(x => x.PalletNo == pal.PalletNo && openNos.Contains(x.PicklistNo)).Select(x => x.PicklistNo).FirstOrDefaultAsync();
                var og = other is null ? null : (await db.PickLists.FindAsync(other))?.GcsNo;
                throw new ApiError(400, $"Pallet {ShortRef(pal.PalletNo)} is NOT in GCS {k.GcsNo}" + (og != null ? $" - it belongs to GCS {og}" : "") + " - keep it off the vehicle");
            }
            l = new PickListLine { PicklistNo = no, PalletNo = pal.PalletNo, UserId = p.User.UserId };
            db.PickListLines.Add(l);
            foreach (var g in gl.Where(g => g.PalletNo == pal.PalletNo))
                if (!await db.PickListLpns.AnyAsync(x => x.PicklistNo == no && x.LpnNo == g.LpnNo))
                    db.PickListLpns.Add(new PickListLpn { PicklistNo = no, LpnNo = g.LpnNo, PalletNo = pal.PalletNo, PartNo = g.PartNo, Qty = g.Qty ?? 0, UserId = p.User.UserId });
            if (pal.Status != "ALLOCATED")
                db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "DOCK_SCAN", FromStatus = pal.Status, ToStatus = "ALLOCATED",
                                                         PlantCode = k.PlantCode, RefDoc = k.GcsNo ?? no, UserId = p.User.UserId });
            pal.Status = "ALLOCATED"; pal.PicklistNo = no; pal.UpdatedAt = DateTime.UtcNow;
        }
        if (l is null) throw new ApiError(400, $"{ShortRef(pal.PalletNo)} is not prepared for this vehicle - keep it off");
        var dup = l.LoadedAt != null;
        if (!dup)
        {
            l.LoadedAt = DateTime.UtcNow; l.LoadedBy = p.User.UserId;
            auth.Audit(p, "VEHICLE_LOAD", "picklist", no, ctx, newValue: new { pallet = pal.PalletNo });
            await db.SaveChangesAsync();
        }
        var r = await Row(k);
        r["pallet_no"] = pal.PalletNo; r["short"] = ShortRef(pal.PalletNo); r["duplicate"] = dup; r["alerts"] = Array.Empty<string>();
        if (!dup && (bool)r["can_finish"]! && r["expected"] is int e && (int)r["loaded"]! >= e)
        {
            try
            {
                var fin = await Finish(k, p, ctx, auth);
                r["finished"] = true; r["status"] = k.Status; r["challan_no"] = k.ChallanNo; r["gcs_qr"] = fin["gcs_qr"]; r["can_finish"] = false;
            }
            catch (ApiError ex) { r["finished"] = false; r["finish_error"] = ex.Message; }
        }
        return r;
    }

    /// <summary>Finish loading a GCS: PDI must be clean, challan number (app series; Oracle challan in a later step), APPROVED, gate QR.</summary>
    public async Task<Dictionary<string, object?>> Finish(PickList k, Principal p, HttpContext ctx, AuthService auth)
    {
        var no = k.PicklistNo;
        if ((k.Remarks ?? "").StartsWith("GCS CANCELLED in ERP"))
            throw new ApiError(400, $"GCS {k.GcsNo ?? no} was CANCELLED in the ERP - HOLD VEHICLE; admin: Remove it on the GCS inbox page");
        if (k.Source != "GCS") throw new ApiError(400, "Finish loading is for a GCS loading sheet");
        if (k.Status is not ("OPEN" or "SO_PENDING")) throw new ApiError(400, $"Pick list is {k.Status}");
        var scanned = await db.PickListLines.CountAsync(x => x.PicklistNo == no);
        if (scanned < 1) throw new ApiError(400, "Scan at least one pallet");
        var rc = await match.Reconcile(k);
        if (!(bool)rc["ok"]!) throw new ApiError(400, "PDI check sheet does not match the GCS - " + string.Join("; ", (List<string>)rc["issues"]!) + " - no challan / gate pass");
        var plant = (await db.Plants.FindAsync(k.PlantCode))!;
        var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == k.CustomerCode && x.PlantCode == k.PlantCode);
        var source = (cust?.ChallanSourceOverride ?? plant.ChallanSource ?? "APP").ToUpperInvariant();
        if (k.ChallanNo is null)
        {
            if (source == "ORACLE")
            {
                var (ok, cno, msg) = await ebs.CreateChallan(k);
                if (!ok) { await db.SaveChangesAsync(); throw new ApiError(502, $"Oracle challan failed: {msg}"); }   // keep the log line
                k.ChallanNo = cno;
            }
            else k.ChallanNo = $"{plant.AppChallanSeries ?? plant.Code + "/"}{await db.NextSeq(plant.Code + ":CH"):D5}";
            foreach (var pn in await db.PickListLines.Where(x => x.PicklistNo == no).Select(x => x.PalletNo).ToListAsync())
                if (await db.Pallets.FindAsync(pn) is { } pal) pal.ChallanRef = k.ChallanNo;
        }
        k.Qty = scanned; k.Status = "APPROVED"; k.UpdatedAt = DateTime.UtcNow;
        auth.Audit(p, "GCS_LOADING_COMPLETE", "picklist", no, ctx, newValue: new { pallets = scanned, challan_no = k.ChallanNo, gcs = k.GcsNo });
        await db.SaveChangesAsync();
        var d = Data.Row.Of(k); d["gcs_qr"] = GcsQr(k, scanned); d["scanned"] = scanned;
        d["print"] = printer.Queue(k.PicklistNo, p.User.Id, (string)d["gcs_qr"]!, plant);   // gate pass + challan on the plant printer
        return d;
    }
}
