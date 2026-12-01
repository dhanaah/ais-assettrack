using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using QRCoder;
using static AssetTrack.Api.Documents.Mm;

namespace AssetTrack.Api.Documents;

/// <summary>Returnable pallet DELIVERY CHALLAN (GST Rule 55): ORIGINAL / DUPLICATE / TRIPLICATE in one PDF, summary by pallet type
/// (HSN, qty, declared value, weight), purpose / return clause, every pallet number, signs. Same layout as challanprint.py.
/// Developed by RYZ Systems</summary>
public class ChallanPdf(AppDb db, IWebHostEnvironment env)
{
    static readonly string[] CopyTitles = ["ORIGINAL FOR CONSIGNEE", "DUPLICATE FOR TRANSPORTER", "TRIPLICATE FOR CONSIGNOR"];

    public async Task<byte[]> Build(PickList pk, User? user, int? copies = null)
    {
        FontResolver.Install();
        var plant = await db.Plants.FindAsync(pk.PlantCode);
        var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == pk.CustomerCode && x.PlantCode == pk.PlantCode);
        var toPlant = pk.ToPlant != null ? await db.Plants.FindAsync(pk.ToPlant) : null;
        var lines = await db.PickListLines.Where(x => x.PicklistNo == pk.PicklistNo).OrderBy(x => x.ScannedAt).ToListAsync();
        var pnos = lines.Select(l => l.PalletNo).ToList();
        var pals = await db.Pallets.Where(x => pnos.Contains(x.PalletNo)).ToDictionaryAsync(x => x.PalletNo);
        var dt = pk.DispatchType;
        var holding = cust?.HoldingLimitDays ?? plant?.HoldingDaysDefault ?? 30;
        string cName, cAddr, cGstin, cState;
        if (dt is "EMPTY_RETURN" or "STOCK_TRANSFER" && toPlant != null)
            (cName, cAddr, cGstin, cState) = (toPlant.Name, toPlant.Address ?? toPlant.City ?? "", toPlant.Gstin ?? "", toPlant.State ?? "");
        else
            (cName, cAddr, cGstin, cState) = (cust?.Name ?? pk.CustomerName ?? pk.CustomerCode,
                string.Join(", ", new[] { cust?.ShipTo, cust?.City }.Where(x => !string.IsNullOrEmpty(x))) is { Length: > 0 } a ? a : pk.CustomerLocation ?? "",
                cust?.Gstin ?? "", cust?.State ?? "");
        var title = dt == "EMPTY_RETURN" ? "Delivery Challan - Return of Empty Pallets" : "Delivery Challan - Returnable Pallets";
        var purpose = dt == "EMPTY_RETURN"
            ? $"Return of empty returnable pallets owned by AIS {pk.ToPlant} after unloading of material. Not a sale - no consideration involved."
            : $"Returnable packing material (pallets) sent with finished glass{(dt == "STOCK_TRANSFER" ? " (stock transfer)" : "")}. Not a sale - no consideration involved. " +
              $"To be returned within {holding} days; pallets not returned in time or returned damaged are chargeable as per agreement.";
        var byType = new SortedDictionary<string, int>();
        foreach (var l in lines)
        {
            var t = (pals.GetValueOrDefault(l.PalletNo)?.PalletType ?? (l.PalletNo.Count(c => c == '-') == 4 ? l.PalletNo.Split('-')[2] : "PALLET")).ToUpperInvariant();
            byType[t] = byType.GetValueOrDefault(t) + 1;
        }
        var keys = byType.Keys.ToList();
        var tm = await db.PalletTypes.Where(x => keys.Contains(x.Code)).ToDictionaryAsync(x => x.Code);
        var defHsn = plant?.PalletHsn ?? "";
        var summary = byType.Select(kv =>
        {
            var m = tm.GetValueOrDefault(kv.Key);
            var spec = new List<string>();
            if (m != null && (m.LengthMm != null || m.WidthMm != null || m.HeightMm != null)) spec.Add($"{m.LengthMm?.ToString() ?? "-"}x{m.WidthMm?.ToString() ?? "-"}x{m.HeightMm?.ToString() ?? "-"} mm");
            if (m?.WeightKg is > 0) spec.Add($"{m.WeightKg:0.##} kg");
            if (!string.IsNullOrEmpty(m?.Colour)) spec.Add(m.Colour);
            return (Desc: $"{(string.IsNullOrEmpty(m?.Description) ? "Returnable pallet" : m.Description)} - {kv.Key}", Sub: string.Join("  ·  ", spec),
                    Hsn: string.IsNullOrEmpty(m?.Hsn) ? defHsn : m.Hsn, Type: kv.Key, Qty: kv.Value, Val: m?.Value, Tot: m?.Value * kv.Value, Kg: m?.WeightKg * kv.Value);
        }).ToList();
        var hasVal = summary.Any(r => r.Val != null); var totalVal = summary.Sum(r => r.Tot ?? 0);
        var missingVal = summary.Where(r => r.Val is null).Select(r => r.Type).ToList();
        double? totalKg = summary.Any(r => r.Kg != null) ? summary.Sum(r => r.Kg ?? 0) : null;
        var invs = (await db.PickListItems.Where(x => x.PicklistNo == pk.PicklistNo && x.InvoiceNo != null).Select(x => x.InvoiceNo!).ToListAsync()).Distinct().ToList();
        var nCopies = Math.Clamp(copies ?? plant?.ChallanCopies ?? 3, 1, 3);
        var fz = Math.Clamp(plant?.GcsFontPct ?? 88, 70, 110) / 100.0;
        double RH = M(5.0) * fz, PRH = M(4.4) * fz;
        byte[]? qr = pk.ChallanNo is null ? null : new BitmapByteQRCode(new QRCodeGenerator().CreateQrCode($"CHL|{pk.ChallanNo}|{pk.PicklistNo}|{lines.Count}", QRCodeGenerator.ECCLevel.M)).GetGraphic(6);
        var logoPath = Path.Combine(env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), "brand", "ais-logo.jpg");
        var cdate = pk.GpDate ?? pk.UpdatedAt; var now = DateTime.Now;
        var who = user != null ? $"{user.FullName} ({user.UserId})" : "—";
        var grey = XColor.FromArgb(64, 64, 64);
        var pen = new XPen(Ink, 0.6); var pen16 = new XPen(Ink, 1.6); var pen8 = new XPen(Ink, 0.8); var pen5 = new XPen(Ink, 0.5);

        var doc = new PdfDocument(); doc.Info.Title = $"Challan {pk.ChallanNo}"; doc.Info.Author = "AIS AssetTrack - Developed by RYZ Systems";
        var copyPages = new List<(PdfPage Page, int Copy)>();
        XGraphics g = null!; double W = 0, H = 0, x0 = M(12), tw = 0, BOTTOM = M(22); var copy = 0;

        double Top(bool first)
        {
            var page = doc.AddPage(); page.Size = PdfSharp.PageSize.A4; g = XGraphics.FromPdfPage(page); copyPages.Add((page, copy));
            W = page.Width.Point; H = page.Height.Point; tw = W - M(24);
            var y = M(11);
            Text(g, $"Challan number: {pk.ChallanNo ?? "pending"}", x0 + M(2), y, 11);
            Text(g, CopyTitles[copy], x0 + tw / 2 + M(10), y, 9, true, Red, 'c');
            var hh = first ? M(34) : M(22); var top = y + M(2.5);
            g.DrawRectangle(pen16, x0, top, tw, hh); g.DrawRectangle(pen, x0 + M(1.5), top + M(1.5), tw - M(3), hh - M(3));
            var (lw, qw) = first ? (M(46), M(32)) : (M(30), M(22));
            g.DrawLine(pen, x0 + M(1.5) + lw, top + M(1.5), x0 + M(1.5) + lw, top + hh - M(1.5));
            g.DrawLine(pen, x0 + tw - M(1.5) - qw, top + M(1.5), x0 + tw - M(1.5) - qw, top + hh - M(1.5));
            if (File.Exists(logoPath))
            {
                using var img = XImage.FromFile(logoPath);
                double bw = lw - M(6), bh = hh - M(9), f = Math.Min(bw / img.PointWidth, bh / img.PointHeight);
                g.DrawImage(img, x0 + M(1.5) + (lw - img.PointWidth * f) / 2, top + M(1.5) + (hh - M(3) - img.PointHeight * f) / 2, img.PointWidth * f, img.PointHeight * f);
            }
            var mid = x0 + M(1.5) + lw + (tw - M(3) - lw - qw) / 2; var maxw = tw - lw - qw - M(7);
            if (first)
            {
                Text(g, "Asahi India Glass Ltd", mid, top + M(9), 17, align: 'c');
                Text(g, title, mid, top + M(15.5), 12.5, true, align: 'c', maxW: maxw);
                Text(g, plant?.Address ?? plant?.Name ?? pk.PlantCode, mid, top + M(20.5), 8.5, align: 'c', maxW: maxw);
                Text(g, $"GSTIN {plant?.Gstin ?? "—"}   ·   Rule 55 CGST Rules - Returnable, Not for Sale", mid, top + M(29.5), 8.5, true, align: 'c', maxW: maxw);
            }
            else
            {
                Text(g, $"{title}  (continued)", mid, top + M(9), 11, true, align: 'c', maxW: maxw);
                Text(g, $"Vehicle {pk.VehicleNo ?? "—"}   ·   To M/s {cName}", mid, top + M(15), 8.5, align: 'c', maxW: maxw);
            }
            var qx = x0 + tw - M(1.5) - qw / 2;
            if (qr != null)
            {
                using var ms = new MemoryStream(qr); using var qi = XImage.FromStream(ms); var qs = qw - M(5);
                g.DrawImage(qi, x0 + tw - M(1.5) - qw + M(2.5), top + M(2.5), qs, qs);
                if (first) Text(g, "Challan QR", qx, top + hh - M(3), 6.5, align: 'c');
            }
            else
            {
                Text(g, "NO QR", qx, top + M(8), 9, true, Red, 'c'); Text(g, "loading not", qx, top + M(13), 7, c: Red, align: 'c');
                Text(g, "finished", qx, top + M(17), 7, c: Red, align: 'c'); Text(g, "NOT VALID AT THE OUT GATE", qx, top + hh - M(3), 6.5, true, Red, 'c');
            }
            return top + hh + M(3);
        }

        double Details(double y)
        {
            (string, string)[] left = [("Challan No:", pk.ChallanNo ?? "pending"), ("Challan Date:", cdate.ToString("dd-MMM-yy HH:mm")), ("To M/s:", cName.ToUpperInvariant()),
                ("Address:", cAddr), ("GSTIN:", cGstin), ("Place of Supply:", cState.Length > 0 ? cState : pk.CustomerLocation ?? "")];
            (string, string)[] right = [("Gate Pass No:", pk.GcsNo ?? ""), ("Vehicle No:", pk.VehicleNo ?? ""), ("Vehicle Type:", pk.VehicleType ?? ""),
                ("Transporter:", pk.TransporterName ?? pk.TransporterCode ?? ""), ("Invoice(s):", invs.Count > 0 ? string.Join(", ", invs) : pk.InvoiceNo ?? ""), ("E-way Bill:", pk.EwaybillNo ?? "")];
            var h = 6 * M(5.6) * fz + M(5);
            g.DrawRectangle(pen16, x0, y, tw, h); g.DrawRectangle(pen, x0 + M(1.5), y + M(1.5), tw - M(3), h - M(3));
            var yy = y + M(6.5);
            for (var k = 0; k < 6; k++)
            {
                Text(g, left[k].Item1, x0 + M(5), yy, 9.5, c: grey);
                Text(g, left[k].Item2, x0 + M(35), yy, 10, true, left[k].Item1 == "Challan No:" ? Red : XColors.Black, maxW: M(76));
                Text(g, right[k].Item1, x0 + M(118), yy, 9.5, c: grey);
                Text(g, right[k].Item2, x0 + M(145), yy, 10, true, maxW: M(38));
                yy += M(5.6) * fz;
            }
            return y + h + M(4);
        }

        double[] cw = [10, 66, 22, 24, 18, 22, 24];
        (string, string)[] heads = [("Sl", ""), ("Description of Goods", ""), ("HSN", "Code"), ("Pallet", "Type"), ("Qty", "(Nos)"), ("Value /", "Pallet (Rs)"), ("Total", "Value (Rs)")];
        int[] rightCols = [0, 4, 5, 6];
        double Head(double y)
        {
            var hh = M(9) * fz; var x = x0;
            g.DrawRectangle(new XSolidBrush(Grey), x0, y, tw, hh); g.DrawRectangle(pen8, x0, y, tw, hh);
            for (var k = 0; k < cw.Length; k++)
            {
                var w = M(cw[k]); if (k > 0) g.DrawLine(pen8, x, y, x, y + hh);
                var (a, b) = heads[k];
                if (b.Length > 0) { Text(g, a, x + w / 2, y + M(4) * fz, 8, true, align: 'c'); Text(g, b, x + w / 2, y + M(7.7) * fz, 8, true, align: 'c'); }
                else Text(g, a, x + w / 2, y + M(5.8) * fz, 8, true, align: 'c');
                x += w;
            }
            return y + hh;
        }
        double RowT(double y, string[] v, string sub = "", bool bold = false)
        {
            var rh = RH * (sub.Length > 0 ? 1.75 : 1); var x = x0; var b = y + RH - M(1.5) * fz;
            for (var k = 0; k < v.Length; k++)
            {
                var w = M(cw[k]); g.DrawLine(pen5, x, y, x, y + rh);
                if (v[k].Length > 0)
                {
                    if (rightCols.Contains(k) || bold && k == 3) Text(g, v[k], x + w - M(1.5), b, 8.5, bold, align: 'r', maxW: w - M(2.5));
                    else Text(g, v[k], x + M(1.5), b, 8.5, bold, maxW: w - M(2.5));
                }
                if (k == 1 && sub.Length > 0) Text(g, sub, x + M(1.5), b + M(3.6) * fz, 7, c: XColor.FromArgb(89, 89, 89), maxW: w - M(2.5));
                x += w;
            }
            g.DrawLine(pen5, x0 + tw, y, x0 + tw, y + rh); g.DrawLine(pen5, x0, y + rh, x0 + tw, y + rh);
            return y + rh;
        }
        void Footer()
        {
            Text(g, $"AIS AssetTrack v{Program.Version} · pick list {pk.PicklistNo} · printed {now:dd-MMM-yy HH:mm} · Developed by RYZ Systems", x0, H - M(13.5), 6.8, c: XColor.FromArgb(102, 102, 102));
            Text(g, "Returnable packing material - property of Asahi India Glass Ltd. Not for sale.", x0, H - M(9.5), 6.8, c: Red);
        }
        double NewPage() { Footer(); g.Dispose(); return Top(false); }
        string Money(double? v) => v is null ? "" : v.Value.ToString("N2");

        for (copy = 0; copy < nCopies; copy++)
        {
            var y = Details(Top(true));
            y = Head(y);
            for (var k = 0; k < summary.Count; k++)
            {
                if (y + RH * 1.75 > H - BOTTOM) y = Head(NewPage());
                var r = summary[k];
                y = RowT(y, [(k + 1).ToString(), r.Desc, r.Hsn, r.Type, r.Qty.ToString(), Money(r.Val), Money(r.Tot)], r.Sub);
            }
            y = RowT(y, ["", "", "", "Total:", lines.Count.ToString(), "", hasVal ? Money(totalVal) : ""], bold: true);
            if (missingVal.Count > 0) { y += M(4.5); Text(g, $"Value not set in the Pallet Type master for: {string.Join(", ", missingVal)}", x0 + M(2), y, 7.5, c: Red); }
            if (hasVal) { y += M(6); Text(g, "Value (In Words):", x0 + M(2), y, 9.5, c: grey); Text(g, "Rupees " + AmountInWords(totalVal), x0 + M(35), y, 9.5, true, maxW: tw - M(36)); }
            if (totalKg is > 0) { y += M(5); Text(g, "Total Pallet Weight:", x0 + M(2), y, 9.5, c: grey); Text(g, $"{totalKg:N1} kg", x0 + M(35), y, 9.5, true); }
            y += M(6);
            var plines = new List<string>(); var cur = "";
            foreach (var wd in purpose.Split(' '))
            {
                var t = (cur + " " + wd).Trim();
                if (g.MeasureString(t, F(8.5)).Width <= tw - M(22)) cur = t; else { plines.Add(cur); cur = wd; }
            }
            plines.Add(cur);
            Text(g, "Purpose:", x0 + M(2), y, 8.5, true);
            for (var li = 0; li < plines.Count; li++) Text(g, plines[li], x0 + M(18), y + li * M(4) * fz, 8.5);
            y += plines.Count * M(4) * fz + M(4);
            const int ncol = 4; var colw = tw / ncol;
            double PalHead(double yy, bool cont = false)
            {
                g.DrawRectangle(new XSolidBrush(Grey), x0, yy, tw, M(6) * fz); g.DrawRectangle(pen8, x0, yy, tw, M(6) * fz);
                Text(g, $"PALLET NUMBERS ({lines.Count}){(cont ? "  (continued)" : "")}", x0 + M(2), yy + M(4.2) * fz, 8.5, true);
                return yy + M(6) * fz;
            }
            if (y + M(6) + PRH > H - BOTTOM) y = NewPage();
            y = PalHead(y);
            var i0 = 0;
            while (i0 < lines.Count)
            {
                var rows = Math.Min(Math.Max(1, (int)((H - BOTTOM - y) / PRH)), (int)Math.Ceiling((lines.Count - i0) / (double)ncol));
                var chunk = lines.Skip(i0).Take(rows * ncol).ToList();
                for (var j = 0; j < chunk.Count; j++)
                {
                    int ci = j / rows, ri = j % rows; double x = x0 + ci * colw, yy = y + (ri + 1) * PRH - M(1.3) * fz;
                    Text(g, (i0 + j + 1).ToString(), x + M(8), yy, 7.5, c: XColor.FromArgb(115, 115, 115), align: 'r');
                    Text(g, chunk[j].PalletNo, x + M(10), yy, 7.8, true, maxW: colw - M(11));
                }
                g.DrawRectangle(pen5, x0, y, tw, rows * PRH);
                for (var ci = 1; ci < ncol; ci++) g.DrawLine(pen5, x0 + ci * colw, y, x0 + ci * colw, y + rows * PRH);
                i0 += chunk.Count; y += rows * PRH;
                if (i0 < lines.Count) y = PalHead(NewPage(), true);
            }
            y += M(6);
            var sh = M(28) * Math.Max(fz, 0.85);
            if (y + sh > H - BOTTOM) y = NewPage();
            (string, string, string, string)[] signs = [("PREPARED BY", "Logistics · AssetTrack login", who, cdate.ToString("dd-MMM-yy HH:mm")),
                ("SECURITY", "Checked at OUT gate", "", ""), ("RECEIVED BY", "Consignee / driver - name & seal", "", "")];
            var sw = tw / 3;
            for (var k = 0; k < 3; k++)
            {
                var x = x0 + k * sw; var (label, sub, name, when) = signs[k];
                g.DrawRectangle(pen8, x, y, sw, sh);
                Text(g, label, x + M(2), y + M(4.5), 8.5, true); Text(g, sub, x + M(2), y + M(8), 6.5, c: XColor.FromArgb(102, 102, 102));
                if (name.Length > 0) Text(g, name, x + M(2), y + M(13.5), 8.5, maxW: sw - M(4));
                if (when.Length > 0) Text(g, when, x + M(2), y + M(17.5), 8);
                Text(g, "Sign: ______________________", x + M(2), y + sh - M(3.5), 8);
            }
            Footer(); g.Dispose();
        }
        foreach (var grp in copyPages.GroupBy(x => x.Copy))                // every copy numbered 1 .. N
        {
            var pages = grp.ToList();
            for (var p = 0; p < pages.Count; p++)
            {
                using var gg = XGraphics.FromPdfPage(pages[p].Page);
                Text(gg, $"{p + 1} of {pages.Count}", x0 + tw - M(2), M(11), 11, align: 'r');
                Text(gg, $"Page {p + 1} of {pages.Count}", x0 + tw, pages[p].Page.Height.Point - M(13.5), 8, true, align: 'r');
            }
        }
        using var outp = new MemoryStream(); doc.Save(outp); return outp.ToArray();
    }
}
