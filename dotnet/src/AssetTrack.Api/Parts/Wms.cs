using System.Globalization;
using AssetTrack.Api.Data;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Parts;

/// <summary>WMS on-hand stock (Excel / CSV upload or EBS pull) applied as a full snapshot per plant - same rules as lpn.py:
/// in-process LPNs (picked / PDI / transfer pending) keep their status, only their WMS view is recorded; reserved LPNs keep the
/// reservation; LPNs no longer in WMS become MISSING (or are flagged). Developed by RYZ Systems</summary>
public class Wms(AppDb db, Zones zones)
{
    static readonly string[] InProcess = ["PICKED", "PDI_OK"];
    public record WRow(string Lpn, string PartNo, int Qty, string? Subinv, string? Locator, string? PalletNo, string? Desc);

    public static List<Dictionary<string, object?>> Read(string name, byte[] data)
    {
        var o = new List<Dictionary<string, object?>>();
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var lines = System.Text.Encoding.UTF8.GetString(data).TrimStart('﻿').Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) return o;
            var hdr = SplitCsv(lines[0]);
            foreach (var l in lines.Skip(1)) { var c = SplitCsv(l); o.Add(hdr.Select((h, i) => (h, v: (object?)c.ElementAtOrDefault(i))).ToDictionary(x => x.h, x => x.v)); }
            return o;
        }
        XLWorkbook wb;
        try { wb = new XLWorkbook(new MemoryStream(data)); } catch { throw new ApiError(400, "Not a valid .xlsx file - upload the WMS stock as .xlsx or .csv"); }
        using (wb)
        {
            List<string>? hdr = null;
            foreach (var r in wb.Worksheets.First().RowsUsed())
            {
                var vals = r.Cells(1, r.LastCellUsed()?.Address.ColumnNumber ?? 1).Select(c => c.IsEmpty() ? null : (object?)c.Value.ToString(CultureInfo.InvariantCulture)).ToList();
                if (hdr is null)
                {
                    if (vals.Any(v => (v?.ToString() ?? "").Trim().ToUpperInvariant().Replace(" ", "_") is "LPN" or "LPN_NO" or "LICENSE_PLATE_NUMBER")) hdr = vals.Select(v => (v?.ToString() ?? "").Trim()).ToList();
                    continue;
                }
                if (vals.Any(v => v is not null && v.ToString() != "")) o.Add(hdr.Select((h, i) => (h, v: vals.ElementAtOrDefault(i))).GroupBy(x => x.h).ToDictionary(g => g.Key, g => g.First().v));
            }
            if (hdr is null) throw new ApiError(400, "Header row with LPN column not found");
        }
        return o;
    }

    static List<string> SplitCsv(string line)
    {
        var o = new List<string>(); var cur = new System.Text.StringBuilder(); var q = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (q) { if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; } else if (ch == '"') q = false; else cur.Append(ch); }
            else if (ch == '"') q = true; else if (ch == ',') { o.Add(cur.ToString()); cur.Clear(); } else cur.Append(ch);
        }
        o.Add(cur.ToString()); return o;
    }

    public static WRow? Norm(Dictionary<string, object?> r)
    {
        var k = r.Where(x => x.Key != null).GroupBy(x => x.Key.Trim().ToUpperInvariant().Replace(" ", "_")).ToDictionary(g => g.Key, g => g.First().Value);
        string? G(params string[] names) { foreach (var n in names) if (k.TryGetValue(n, out var v) && v is not null && v.ToString()!.Trim() != "") return v.ToString()!.Trim(); return null; }
        var lpn = G("LPN", "LPN_NO", "LICENSE_PLATE_NUMBER", "LPN_NUMBER"); var part = G("PART_NO", "ITEM", "ITEM_CODE", "SEGMENT1", "PART");
        if (lpn is null || part is null) return null;
        var qty = double.TryParse(G("QTY", "QUANTITY", "ONHAND", "ON_HAND_QTY", "PRIMARY_QUANTITY"), NumberStyles.Any, CultureInfo.InvariantCulture, out var q) ? (int)q : 0;
        return new(lpn, part, qty, G("SUBINVENTORY", "SUBINV", "SUBINVENTORY_CODE"), G("LOCATOR", "LOCATOR_CODE"), G("PALLET_NO", "PALLET", "PALLET_NUMBER"), G("PART_DESC", "DESCRIPTION", "ITEM_DESCRIPTION", "DESC"));
    }

    public async Task<Dictionary<string, object?>> Status(string plant)
    {
        var pl = await db.Plants.FindAsync(plant);
        var last = await db.WmsUploads.Where(x => x.PlantCode == plant).OrderByDescending(x => x.Ts).FirstOrDefaultAsync();
        var hours = pl?.WmsStaleHours is > 0 ? pl.WmsStaleHours.Value : 4;
        double? age = last is null ? null : (DateTime.UtcNow - last.Ts).TotalHours;
        return new() { ["plant"] = plant, ["last_upload"] = last?.Ts, ["source"] = last?.Source, ["age_hours"] = age is null ? null : Math.Round(age.Value, 1),
            ["limit_hours"] = hours, ["stale"] = age is null || age > hours, ["batch_id"] = last?.BatchId };
    }

    public async Task<Dictionary<string, object?>> Apply(string plant, List<Dictionary<string, object?>> raw, string source, string? user)
    {
        var rows = new Dictionary<string, WRow>(); var bad = 0;
        foreach (var r in raw) { if (Norm(r) is { } n) rows[n.Lpn] = n; else bad++; }
        if (rows.Count == 0) throw new ApiError(400, "No valid rows - need at least LPN and PART_NO columns");
        var batch = $"WMS-{plant}-{DateTime.UtcNow:yyMMdd}-{await db.NextSeq(plant + ":WMS"):D5}";
        var now = DateTime.UtcNow; int nNew = 0, upd = 0, prot = 0; var warn = new List<string>();
        var existing = await db.Lpns.Where(x => x.PlantCode == plant).ToDictionaryAsync(x => x.LpnNo);
        var keys = rows.Keys.Where(x => !existing.ContainsKey(x)).ToList(); var other = new Dictionary<string, string>();
        foreach (var ch in keys.Chunk(1000)) foreach (var x in await db.Lpns.Where(l => ch.Contains(l.LpnNo)).Select(l => new { l.LpnNo, l.PlantCode }).ToListAsync()) other[x.LpnNo] = x.PlantCode;
        foreach (var (no, r) in rows)
        {
            if (!existing.TryGetValue(no, out var l))
            {
                if (other.TryGetValue(no, out var op)) { warn.Add($"{no}: belongs to plant {op}, skipped"); continue; }
                l = new Lpn { LpnNo = no, PlantCode = plant, PartNo = r.PartNo }; db.Lpns.Add(l); nNew++;
            }
            else upd++;
            (l.WmsBatch, l.WmsSeenAt, l.WmsMissing, l.WmsSubinv) = (batch, now, false, r.Subinv);
            if (InProcess.Contains(l.Status) || l.TxnState is "PENDING" or "SENT")
            {
                prot++;
                if (l.PartNo != r.PartNo || l.Qty != r.Qty) warn.Add($"{no}: in process ({l.Status}) - WMS shows {r.PartNo} x{r.Qty}, app keeps {l.PartNo} x{l.Qty}");
                continue;
            }
            if (l.Status is "DISPATCHED" or "REJECTED" && l.TxnState == "CONFIRMED")
            {
                if (l.Status == "DISPATCHED") warn.Add($"{no}: dispatched in app but still in WMS stock ({r.Subinv})");
                l.Subinventory = r.Subinv; continue;
            }
            if (l.Status == "RESERVED" && l.PartNo != r.PartNo)
            {
                warn.Add($"{no}: reserved for {l.ReservedFor} but WMS now shows part {r.PartNo} - reservation released");
                (l.Status, l.ReservedFor, l.ReservedAt) = ("AVAILABLE", null, null);
            }
            if (l.Status == "MISSING") l.Status = "AVAILABLE";
            (l.PartNo, l.Qty, l.Subinventory, l.Locator) = (r.PartNo, r.Qty, r.Subinv, r.Locator);
            if (r.Desc != null) l.PartDesc = r.Desc;
            if (r.PalletNo != null)
            {
                if (l.PalletNo != null && l.PalletNo != r.PalletNo) warn.Add($"{no}: pallet changed {l.PalletNo} -> {r.PalletNo}");
                l.PalletNo = r.PalletNo;
            }
            if (l.Qty <= 0 && l.Status == "AVAILABLE") l.Status = "MISSING";
            l.UpdatedAt = now;
        }
        var missing = 0;
        foreach (var (no, l) in existing)
        {
            if (rows.ContainsKey(no)) continue;
            if (l.Status == "AVAILABLE") { l.Status = "MISSING"; missing++; }
            else if (l.Status == "RESERVED") { l.WmsMissing = true; missing++; warn.Add($"{no}: RESERVED for {l.ReservedFor} but not in WMS stock - check before picking"); }
            else if (InProcess.Contains(l.Status)) { l.WmsMissing = true; warn.Add($"{no}: {l.Status} on {l.PicklistNo} but not in WMS stock"); }
        }
        await db.SaveChangesAsync();
        foreach (var pno in rows.Values.Select(r => r.PalletNo).Where(x => x != null).Distinct())       // pallets carrying stock = LOADED
            if (await db.Pallets.FindAsync(pno) is { } pal) await zones.RefreshLoad(pal);
        db.WmsUploads.Add(new WmsUpload { BatchId = batch, PlantCode = plant, Source = source, Rows = rows.Count, NewLpns = nNew, Updated = upd, Missing = missing,
            Protected = prot, UserId = user, Summary = string.Join("\n", warn.Take(500)) });
        return new() { ["batch_id"] = batch, ["rows"] = rows.Count, ["bad_rows"] = bad, ["new"] = nNew, ["updated"] = upd, ["missing"] = missing,
            ["protected"] = prot, ["warnings"] = warn.Take(200).ToList() };
    }

    public async Task<int> BlanketOpenQty(BlanketOrder bo, string? excludePl = null)
    {
        var pending = await db.PickLists.Where(x => x.BlanketId == bo.Id && x.SoNumber == null && x.Status != "CANCELLED" && x.PicklistNo != (excludePl ?? "")).SumAsync(x => (int?)x.PartQty) ?? 0;
        return bo.ScheduleQty - bo.ReleasedQty - pending;
    }
}
