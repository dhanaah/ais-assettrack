using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Pallets;

/// <summary>Pallets that do not have their QR label yet, known by the pallet number on their pallet card (RW2336).
/// A card scan with an unknown number creates the pallet as PENDING (waiting in the console's New pallets list);
/// the first scan of its QR label (AIS-AAC-RW-02336-...) binds and locks it. Developed by RYZ Systems</summary>
public static class CardPallets
{
    /// <summary>1-4 letters then 1-6 digits (RW2336, A7, ABCD123456)</summary>
    public static readonly Regex NoRe = new(@"^([A-Z]{1,4})(\d{1,6})$");
    static readonly Regex LpnRe = new(@"^([A-Z]{1,4}\d{1,6})\.[A-Z0-9]+$");

    public record CardInfo(string CardNo, string? Plant);

    /// <summary>Pallet number from any of the three pallet-card codes: QR1 "LPN&lt;tab&gt;subinv...", QR2 "part@model@wo@qty@LPN@OEM AAC@date@RW2336",
    /// QR3 "LPN". The LPN is "pallet no.card no". Returns null for anything else (pallet QR, gate pass, plain card number).</summary>
    public static CardInfo? Parse(string? scanned)
    {
        var s = (scanned ?? "").Trim().ToUpperInvariant();
        if (s.Length == 0 || s.StartsWith('{') || s.StartsWith("AIS")) return null;
        if (s.Contains('@'))
        {
            var f = s.Split('@').Select(x => x.Trim()).ToArray();
            string? no = f.Select(x => LpnRe.Match(x)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            if (no is null && NoRe.IsMatch(f[^1])) no = f[^1];
            if (no is null) return null;
            string? plant = f.Select(x => Regex.Match(x, @"^(?:OEM|OES|AFM|EXP)\s+([A-Z]{3})$")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            return new CardInfo(no, plant);
        }
        var first = s.Split(['\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        var lm = LpnRe.Match(first);
        return lm.Success ? new CardInfo(lm.Groups[1].Value, null) : null;
    }

    /// <summary>The part card number (P12266894914) inside any of the three pallet-card codes</summary>
    public static string? PartCardNo(string? scanned)
    {
        var s = (scanned ?? "").Trim().ToUpperInvariant();
        if (Parse(s) is null) return null;
        var lpn = s.Contains('@') ? s.Split('@').Select(x => x.Trim()).FirstOrDefault(x => LpnRe.IsMatch(x))
                                  : s.Split(['\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return lpn is null || !lpn.Contains('.') ? null : lpn[(lpn.IndexOf('.') + 1)..];
    }

    /// <summary>The pallet key of a card pallet: plant where its cards are printed + card number (numbers repeat across plants)</summary>
    public static string Key(string plant, string cardNo) => $"{plant}-{cardNo}";

    /// <summary>The pallet behind a pallet-card scan, created as PENDING when the number is new. Null when the scan is not a pallet card.</summary>
    public static async Task<Pallet?> FromCard(AppDb db, string? scanned, string scanPlant, string zone, string? user, string? device, string point)
    {
        var ci = Parse(scanned); if (ci is null) return null;
        var (plant, key, pal) = await Existing(db, ci, scanPlant);
        if (pal != null)
        {
            if (pal.RegState is "PENDING" or "CARD") { pal.SeenCount = (pal.SeenCount ?? 0) + 1; pal.UpdatedAt = DateTime.UtcNow; }
            return pal;
        }
        var m = NoRe.Match(ci.CardNo);
        var type = await db.PalletTypes.FindAsync(m.Groups[1].Value) is { Active: true } pt ? pt.Code : await DefaultType(db);
        pal = new Pallet
        {
            PalletNo = key, HomePlant = plant, PalletType = type, Status = "AVAILABLE", LocationPlant = scanPlant, Zone = zone, ZoneAt = DateTime.UtcNow,
            LoadState = "LOADED", CardNo = ci.CardNo, RegState = "PENDING", SeenCount = 1, FirstSeenAt = DateTime.UtcNow,
            Notes = $"first seen on pallet card at {point}",
        };
        db.Pallets.Add(pal);
        db.PalletHistory.Add(new PalletHistory { PalletNo = key, EventType = "CARD_REGISTER", ToStatus = pal.Status, PlantCode = scanPlant, UserId = user,
            DeviceId = device, Remarks = $"new pallet {ci.CardNo} seen on pallet card at {point} - waiting for confirmation" });
        return pal;
    }

    /// <summary>The pallet a card names, without creating or counting anything</summary>
    public static async Task<(string Plant, string Key, Pallet? Pal)> Existing(AppDb db, CardInfo ci, string scanPlant)
    {
        var plant = ci.Plant is { } cp && await db.Plants.FindAsync(cp) != null ? cp : scanPlant;
        var key = Key(plant, ci.CardNo);
        var pal = db.Pallets.Local.FirstOrDefault(x => x.PalletNo == key) ?? await db.Pallets.FindAsync(key) ?? await LabelledTwin(db, plant, ci.CardNo);
        return (plant, key, pal);
    }

    public static async Task<string?> DefaultType(AppDb db) =>
        await db.PalletTypes.Where(x => x.IsDefault == true && x.Active).Select(x => x.Code).FirstOrDefaultAsync();

    /// <summary>A pallet already registered from its QR label (AIS-AAC-RW-02336-...) is the same pallet as card RW2336 of AAC</summary>
    static async Task<Pallet?> LabelledTwin(AppDb db, string plant, string cardNo)
    {
        var m = NoRe.Match(cardNo); if (!m.Success) return null;
        var t = m.Groups[1].Value; var ser = int.Parse(m.Groups[2].Value);
        var like = $"AIS-{plant}-{t}-%";
        foreach (var p in await db.Pallets.Where(x => EF.Functions.Like(x.PalletNo, like)).ToListAsync())
            if (GcsApply.PalletIdRe.Match(p.PalletNo) is { Success: true } pm && pm.Groups[2].Value == t && int.Parse(pm.Groups[3].Value) == ser) return p;
        return null;
    }

    /// <summary>First scan of a QR label whose plant + type + serial match a card pallet: bind it (the lock). Called wherever a scan is resolved.</summary>
    public static async Task<Pallet?> BindByLabel(AppDb db, string labelId, string? user)
    {
        var m = GcsApply.PalletIdRe.Match(labelId.ToUpperInvariant()); if (!m.Success) return null;
        var plant = m.Groups[1].Value; var t = m.Groups[2].Value; var ser = int.Parse(m.Groups[3].Value);
        var cands = await db.Pallets.Where(x => x.HomePlant == plant && x.CardNo != null && x.CardNo.StartsWith(t) && x.CurrentTag == null).ToListAsync();
        var pal = cands.FirstOrDefault(x => NoRe.Match(x.CardNo!) is { Success: true } cm && cm.Groups[1].Value == t && int.Parse(cm.Groups[2].Value) == ser);
        if (pal is null) return null;
        Bind(db, pal, labelId.ToUpperInvariant(), user, "QR_LABEL_AUTO");
        return pal;
    }

    public static void Bind(AppDb db, Pallet pal, string tag, string? user, string reason)
    {
        pal.CurrentTag = tag; pal.RegState = "TAGGED"; pal.UpdatedAt = DateTime.UtcNow;
        db.TagHistory.Add(new TagHistory { PalletNo = pal.PalletNo, OldTag = null, NewTag = tag, Reason = reason, UserId = user });
        db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "QR_BIND", PlantCode = pal.LocationPlant ?? pal.HomePlant, UserId = user,
            Remarks = $"card pallet {pal.CardNo} bound to QR {tag} - locked" });
    }

    /// <summary>The lock: the pallet card says one pallet, the QR on the same pallet says another</summary>
    public static string? Mismatch(Pallet cardPallet, Pallet qrPallet) =>
        cardPallet.PalletNo == qrPallet.PalletNo ? null
        : $"MISMATCH: pallet card {cardPallet.CardNo ?? cardPallet.PalletNo} but the QR on this pallet belongs to {Loading.ShortRef(qrPallet.PalletNo)} - card on the wrong pallet or tag moved. Not recorded; keep aside, call supervisor";
}
