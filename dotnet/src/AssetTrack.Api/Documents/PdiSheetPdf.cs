using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using static AssetTrack.Api.Documents.Mm;

namespace AssetTrack.Api.Documents;

/// <summary>PDI check sheet (Dispatch Planning Bench layout, landscape A4), live from AssetTrack: every part card of the Bench trip with
/// PDI result, inspector, check points, plus pallet number, GCS invoice and loaded time. Grouped by invoice. Same as pdisheet.py.
/// Developed by RYZ Systems</summary>
public class PdiSheetPdf(AppDb db, PdiMatch match, GcsApply apply)
{
    static readonly Dictionary<string, string> PdiText = new() { ["OK"] = "Accepted", ["PENDING"] = "Pending", ["HOLD"] = "Hold", ["REJECT"] = "Rejected", ["PLANNED"] = "" };
    static readonly Dictionary<string, XColor> PdiColor = new()
    {
        ["Accepted"] = XColor.FromArgb(20, 128, 61), ["Rejected"] = XColor.FromArgb(186, 28, 28), ["Removed"] = XColor.FromArgb(186, 28, 28),
        ["Hold"] = XColor.FromArgb(181, 84, 10), ["Pending"] = XColor.FromArgb(28, 79, 217), ["no Bench trip"] = XColor.FromArgb(186, 28, 28),
    };
    public record SheetRow(string Item, string Seg, string Lpn, string Ref, string Pallet, string Picked, string Pdi, string Insp, string Checks, string Invoice, string Qty, string Loaded);

    public async Task<(Dictionary<string, string> Head, List<SheetRow> Rows)> Rows(PickList k)
    {
        var t = await match.TripOf(k);
        var recs = new[] { k.PicklistNo, k.LinkedPicklist, t?.PicklistNo }.Where(x => x != null).Select(x => x!).Distinct().ToList();
        var recPks = await db.PickLists.Where(x => recs.Contains(x.PicklistNo)).ToListAsync();
        var g = recPks.FirstOrDefault(y => (y.Source ?? "") == "GCS");
        var gcsRows = new List<GcsLpn>();
        foreach (var x in recs) if (gcsRows.Count == 0) gcsRows = await db.GcsLpns.Where(r => r.PicklistNo == x).ToListAsync();
        var gl = gcsRows.GroupBy(r => r.LpnNo).ToDictionary(r => r.Key, r => r.First());
        var lines = await db.PickListLines.Where(x => recs.Contains(x.PicklistNo)).ToListAsync();
        var loaded = lines.GroupBy(l => l.PalletNo).ToDictionary(l => l.Key, l => l.Last());
        var bound = (await db.PickListLpns.Where(x => recs.Contains(x.PicklistNo) && x.PalletNo != null).ToListAsync())
            .GroupBy(b => b.LpnNo).ToDictionary(b => b.Key, b => b.Last().PalletNo!);
        Dictionary<string, BenchTripCard> cards = t is null ? new() : (await db.BenchTripCards.Where(c => c.TripNo == t.PicklistNo).ToListAsync()).GroupBy(c => c.LpnNo).ToDictionary(c => c.Key, c => c.Last());
        var cache = new Dictionary<string, string?>(); var rows = new List<SheetRow>();
        foreach (var lpn in cards.Keys.Concat(gl.Keys).Distinct())
        {
            var c = cards.GetValueOrDefault(lpn); var r = gl.GetValueOrDefault(lpn);
            var rf = r?.PalletRef ?? c?.PalletRef;
            var pno = r?.PalletNo ?? bound.GetValueOrDefault(lpn) ?? await apply.PalletFromRef(rf, k.PlantCode, cache);
            var st = c is null ? null : c.PdiStatus ?? "OK";
            var pdi = c is null ? (t is null ? "no Bench trip" : "not on sheet")
                : c.RemovedAt != null ? (st == "REJECT" ? "Rejected" : "Removed") : PdiText.GetValueOrDefault(st!, st!);
            var ln = pno != null ? loaded.GetValueOrDefault(pno) : null;
            rows.Add(new(c?.PartNo ?? r?.PartNo ?? "", c?.Segment ?? "", lpn, rf ?? "", pno ?? "", c != null && st == "PLANNED" ? "" : c != null ? "Yes" : "",
                pdi, c?.Inspector ?? "", string.Join(" | ", new[] { c?.Checks, c?.PdiReason }.Where(x => !string.IsNullOrEmpty(x))),
                r?.InvoiceNo ?? "", (c?.Qty ?? r?.Qty)?.ToString() ?? "", ln?.LoadedAt is { } la ? la.ToLocalTime().ToString("HH:mm") : ln != null ? "scanned" : ""));
        }
        rows = rows.OrderBy(x => x.Invoice == "").ThenBy(x => x.Invoice).ThenBy(x => x.Item).ThenBy(x => x.Lpn).ToList();
        var trip = t ?? k;
        var m = t != null ? Regex.Match(trip.Remarks ?? "", @"Bench trip (\S+)") : Match.Empty;
        var head = new Dictionary<string, string>
        {
            ["bench_no"] = t?.ExtRef ?? "", ["trip"] = m.Success ? "Trip " + m.Groups[1].Value : "", ["vehicle"] = k.VehicleNo ?? trip.VehicleNo ?? "",
            ["customer"] = k.CustomerCode ?? trip.CustomerCode ?? "", ["gcs"] = g?.GcsNo ?? k.GcsNo ?? "", ["status"] = k.Status,
            ["so"] = (t != null ? trip.SoNumber : null) ?? k.SoNumber ?? "", ["plant"] = k.PlantCode, ["picklist"] = k.PicklistNo,
            ["segment"] = rows.FirstOrDefault(x => x.Seg != "")?.Seg ?? "",
        };
        return (head, rows);
    }

    public async Task<byte[]> Build(PickList k)
    {
        FontResolver.Install();
        var (head, rows) = await Rows(k);
        string D(string key) => head[key] is { Length: > 0 } v ? v : "-";
        (string N, double W)[] cols = [("Item", 44), ("Seg", 11), ("LPN (part card)", 30), ("Pallet ref", 20), ("Pallet No (AssetTrack)", 36), ("Picked", 12),
            ("PDI", 19), ("Inspector", 22), ("Check points / reason", 45), ("Invoice", 20), ("Loaded", 18)];
        XColor dark = XColor.FromArgb(15, 23, 41), mute = XColor.FromArgb(99, 115, 140), green = XColor.FromArgb(20, 128, 61);
        var doc = new PdfDocument(); doc.Info.Title = $"PDI check sheet {(head["bench_no"] != "" ? head["bench_no"] : head["gcs"] != "" ? head["gcs"] : head["picklist"])}";
        doc.Info.Author = "AIS AssetTrack - Developed by RYZ Systems";
        XGraphics g = null!; double W = 0, H = 0, Mg = M(10), y = 0;
        void Fit(string s, double x, double yy, double w, double size, bool bold, XColor c)
        {
            var f = F(size, bold);
            while (size > 6 && g.MeasureString(s, f).Width > w - M(2)) { size -= 0.3; f = F(size, bold); }   // shrink first, cut last
            while (s.Length > 0 && g.MeasureString(s, f).Width > w - M(2)) s = s[..^1];
            g.DrawString(s, f, new XSolidBrush(c), x, yy);
        }
        void NewPage()
        {
            g?.Dispose();
            var page = doc.AddPage(); page.Size = PdfSharp.PageSize.A4; page.Orientation = PdfSharp.PageOrientation.Landscape;
            g = XGraphics.FromPdfPage(page); W = page.Width.Point; H = page.Height.Point;
            Text(g, "AIS Glass — Picklist / PDI Check Sheet", Mg, Mg + M(6), 16, true, dark);
            if (head["so"] != "")
            {
                g.DrawRectangle(new XPen(dark, 1.2), W - Mg - M(62), Mg - M(1), M(62), M(10));
                Text(g, $"SO No: {head["so"]}", W - Mg - M(59), Mg + M(6), 16, true, dark);
            }
            Text(g, $"Picklist #{D("bench_no")}   {head["trip"]}   Vehicle {D("vehicle")}   Customer {D("customer")}   Segment {D("segment")}   Plant {head["plant"]}",
                Mg, Mg + M(12), 8.5, c: XColor.FromArgb(51, 64, 84));
            Text(g, $"GCS {(head["gcs"] != "" ? head["gcs"] : "- (not received yet)")}   AssetTrack {head["picklist"]} · {head["status"]}   Live from AssetTrack {DateTime.Now:dd-MMM-yyyy HH:mm}",
                Mg, Mg + M(16.5), 8.5, c: mute);
            var top = Mg + M(21);
            g.DrawRectangle(new XSolidBrush(XColor.FromArgb(31, 41, 59)), Mg, top, W - 2 * Mg, M(6));
            var x = Mg;
            foreach (var (n, w) in cols) { Fit(n, x + M(1.2), top + M(4.2), M(w), 7.5, true, XColors.White); x += M(w); }
            y = top + M(6.5);
        }
        NewPage();
        var bottom = H - Mg - M(12);
        string? inv = null; var i = 0;
        foreach (var r in rows)
        {
            var key = r.Invoice != "" ? r.Invoice : "NOT INVOICED";
            if (key != inv)
            {
                inv = key;
                if (y + M(13) > bottom) NewPage();
                var yy = y + M(1.5);
                g.DrawRectangle(new XPen(XColor.FromArgb(181, 84, 10), 0.8), new XSolidBrush(XColor.FromArgb(255, 242, 199)), Mg, yy, W - 2 * Mg, M(6.5));
                var n = rows.Count(x => (x.Invoice != "" ? x.Invoice : "NOT INVOICED") == key);
                Text(g, (r.Invoice != "" ? $"INVOICE {key}" : "NOT INVOICED - not on the GCS (yet)") + $"   ·   {n} card(s)", Mg + M(2), yy + M(4.6), 8.5, true, XColor.FromArgb(120, 54, 15));
                y = yy + M(7.5);
            }
            var h = M(5.6);
            if (y + h > bottom) NewPage();
            if (i % 2 == 1) g.DrawRectangle(new XSolidBrush(XColor.FromArgb(241, 245, 249)), Mg, y, W - 2 * Mg, h);
            string[] vals = [r.Item, r.Seg, r.Lpn, r.Ref, r.Pallet, r.Picked, r.Pdi != "" ? r.Pdi : r.Picked == "" ? "not picked" : "", r.Insp, r.Checks, r.Invoice, r.Loaded];
            var x = Mg;
            for (var c = 0; c < cols.Length; c++)
            {
                var (n, w) = cols[c]; var bold = n is "LPN (part card)" or "PDI" or "Pallet No (AssetTrack)";
                var col = n == "PDI" ? PdiColor.GetValueOrDefault(vals[c], dark) : n == "Loaded" && vals[c] != "" && vals[c] != "scanned" ? green : dark;
                Fit(vals[c], x + M(1.2), y + M(3.9), M(w), 7.2, bold, col); x += M(w);
            }
            y += h; i++;
        }
        if (rows.Count == 0) { Text(g, "No part cards yet (Bench trip not picked, GCS without part cards).", Mg, y + M(6), 9, c: mute); y += M(8); }
        int tot = rows.Count, ok = rows.Count(r => r.Pdi == "Accepted"), rj = rows.Count(r => r.Pdi is "Rejected" or "Hold" or "Removed"),
            ld = rows.Count(r => r.Loaded != "" && r.Loaded != "scanned");
        Text(g, $"Pallets {tot}   PDI OK {ok}   Rejected / Hold {rj}   Waiting {tot - ok - rj}   Loaded on vehicle {ld} / {tot}", Mg, Math.Min(y + M(6), H - Mg - M(6)), 9, true, dark);
        g.Dispose();
        for (var p = 0; p < doc.PageCount; p++)
        {
            using var gg = XGraphics.FromPdfPage(doc.Pages[p]);
            Text(gg, $"Page {p + 1} / {doc.PageCount} · AIS AssetTrack v{Program.Version} · same layout as the Dispatch Planning Bench sheet · Developed by RYZ Systems",
                M(10), doc.Pages[p].Height.Point - M(5), 7, c: XColor.FromArgb(148, 163, 184));
        }
        using var outp = new MemoryStream(); doc.Save(outp); return outp.ToArray();
    }
}
