using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using QRCoder;
using static AssetTrack.Api.Documents.Mm;

namespace AssetTrack.Api.Documents;

/// <summary>"Finished Goods Materials Gate Pass" - same layout as the ERP gate pass + AssetTrack: OUT-gate QR (or NO GATE QR
/// preview), returnable pallet challan, pallets loaded, PDI / Logistics / Security signs, "X of Y". Developed by RYZ Systems</summary>
public class GatePassPdf(AppDb db, IWebHostEnvironment env)
{
    public record Item(int LineNo, string? InvoiceNo, DateTime? InvoiceDate, string? PartNo, string? CustPart, int? Cases, int? QtyPerCase, int? Qty, double? Amount, string? PalletType, int Loaded);

    /// <summary>Invoice lines with the quantity loaded (part cards scanned, filled line by line per item).</summary>
    public async Task<List<Item>> ItemsLoaded(string no)
    {
        var items = await db.PickListItems.Where(x => x.PicklistNo == no).OrderBy(x => x.LineNo).ToListAsync();
        var left = new Dictionary<string, int>();
        foreach (var r in await db.PickListLpns.Where(x => x.PicklistNo == no && (x.PdiResult == null || x.PdiResult == "OK")).ToListAsync())
            left[(r.PartNo ?? "").ToUpperInvariant()] = left.GetValueOrDefault((r.PartNo ?? "").ToUpperInvariant()) + r.Qty;
        return items.Select(it =>
        {
            var k = (it.PartNo ?? "").ToUpperInvariant(); var need = it.Qty ?? 0;
            var got = need > 0 ? Math.Min(left.GetValueOrDefault(k), need) : left.GetValueOrDefault(k);
            left[k] = left.GetValueOrDefault(k) - got;
            return new Item(it.LineNo, it.InvoiceNo, it.InvoiceDate, it.PartNo, it.CustPart, it.Cases, it.QtyPerCase, it.Qty, it.Amount, it.PalletType, got);
        }).ToList();
    }

    public async Task<byte[]> Build(PickList pk, User? user, string? qrText)
    {
        FontResolver.Install();
        var plant = await db.Plants.FindAsync(pk.PlantCode);
        var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == pk.CustomerCode && x.PlantCode == pk.PlantCode);
        var lines = await db.PickListLines.Where(x => x.PicklistNo == pk.PicklistNo).OrderBy(x => x.ScannedAt).ToListAsync();
        var items = await ItemsLoaded(pk.PicklistNo);
        var invs = items.Select(i => i.InvoiceNo).Where(x => x != null).Distinct().ToList();
        var toPlant = pk.ToPlant != null ? await db.Plants.FindAsync(pk.ToPlant) : null;
        var toName = toPlant?.Name ?? cust?.Name ?? pk.CustomerName ?? pk.CustomerCode;
        var loc = pk.CustomerLocation ?? toPlant?.City ?? cust?.City ?? cust?.ShipTo ?? "";
        var salesType = pk.SalesType ?? (pk.DispatchType == "STOCK_TRANSFER" ? "Stock Transfer" : "Sales");
        var gp = pk.GpDate ?? DateTime.Now;
        var who = user != null ? $"{user.FullName} ({user.UserId})" : "—";
        var now = DateTime.Now;
        var F = Math.Clamp(plant?.GcsFontPct ?? 88, 70, 110) / 100.0;
        double RH = M(5.0) * F, PRH = M(4.2) * F;
        var logoPath = Path.Combine(env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), "brand", "ais-logo.jpg");   // JPG: PDFsharp core reads JPEG / BMP
        byte[]? qr = qrText is null ? null : new BitmapByteQRCode(new QRCodeGenerator().CreateQrCode(qrText, QRCodeGenerator.ECCLevel.M)).GetGraphic(6);

        var doc = new PdfDocument(); doc.Info.Title = $"Gate pass {pk.GcsNo}"; doc.Info.Author = "AIS AssetTrack - Developed by RYZ Systems";
        PdfPage page = null!; XGraphics g = null!;
        double W = 0, H = 0, x0 = M(12), tw = 0, BOTTOM = M(22);
        var pen = new XPen(Ink, 0.6); var pen16 = new XPen(Ink, 1.6); var pen8 = new XPen(Ink, 0.8); var pen5 = new XPen(Ink, 0.5);
        string Num(double? v, int d = 0) => v is null ? "" : d > 0 ? v.Value.ToString("N" + d) : v.Value.ToString("N0");
        var grey = XColor.FromArgb(64, 64, 64);

        double Top(bool first)
        {
            page = doc.AddPage(); page.Size = PdfSharp.PageSize.A4; g = XGraphics.FromPdfPage(page);
            W = page.Width.Point; H = page.Height.Point; tw = W - M(24);
            var y = M(11);
            Text(g, $"Gate pass number: {pk.GcsNo}", x0 + M(2), y, 11);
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
            var mid = x0 + M(1.5) + lw + (tw - M(3) - lw - qw) / 2;
            if (first)
            {
                Text(g, "Asahi India Glass Ltd", mid, top + M(9), 17, align: 'c');
                Text(g, "Finished Goods Materials Gate Pass", mid, top + M(15.5), 12.5, true, align: 'c');
                Text(g, plant?.Address ?? plant?.Name ?? pk.PlantCode, mid, top + M(20.5), 8.5, align: 'c', maxW: tw - lw - qw - M(7));
                Text(g, "(Outward Non Returnable)", mid, top + M(30), 11, align: 'c');
            }
            else
            {
                Text(g, "Finished Goods Materials Gate Pass  (continued)", mid, top + M(9), 11, true, align: 'c');
                Text(g, $"Vehicle {pk.VehicleNo ?? "—"}   ·   To M/s {toName}", mid, top + M(15), 8.5, align: 'c', maxW: tw - lw - qw - M(7));
            }
            var qx = x0 + tw - M(1.5) - qw / 2;
            if (qr != null)
            {
                using var ms = new MemoryStream(qr); using var qi = XImage.FromStream(ms);
                var qs = qw - M(5);
                g.DrawImage(qi, x0 + tw - M(1.5) - qw + M(2.5), top + M(2.5), qs, qs);
                if (first) Text(g, "OUT GATE: scan QR", qx, top + hh - M(3), 6.5, align: 'c');
            }
            else
            {
                var cancelled = pk.Status == "CANCELLED";
                Text(g, "NO GATE QR", qx, top + M(8), 9, true, Red, 'c');
                Text(g, cancelled ? "GCS" : "loading not", qx, top + M(13), 7, cancelled, Red, 'c');
                Text(g, cancelled ? "CANCELLED" : "finished", qx, top + M(17), 7, cancelled, Red, 'c');
                Text(g, "NOT VALID AT THE OUT GATE", qx, top + hh - M(3), 6.5, true, Red, 'c');
            }
            return top + hh + M(3);
        }

        double Details(double y)
        {
            (string, string)[] left = [("GatePass Number:", pk.GcsNo ?? ""), ("To M/s:", toName.ToUpperInvariant()), ("Vehicle No:", pk.VehicleNo ?? ""),
                ("Transporter:", pk.TransporterName ?? pk.TransporterCode ?? ""), ("Remarks:", pk.GcsRemarks ?? ""), ("Pallet Challan No:", pk.ChallanNo ?? "pending")];
            (string, string)[] right = [("Date:", gp.ToString("dd-MMM-yy")), ("Location:", loc.ToUpperInvariant()), ("Time:", gp.ToString("HH:mm:ss")),
                ("No of Invoices:", invs.Count > 0 ? invs.Count.ToString() : ""), ("GR/LR No.", pk.GrLrNo ?? ""), ("Sales Type", salesType)];
            var rows = 7; var h = rows * M(5.6) * F + M(5);
            g.DrawRectangle(pen16, x0, y, tw, h); g.DrawRectangle(pen, x0 + M(1.5), y + M(1.5), tw - M(3), h - M(3));
            var yy = y + M(6.5);
            for (var k = 0; k < 6; k++)
            {
                Text(g, left[k].Item1, x0 + M(5), yy, 9.5, c: grey);
                Text(g, left[k].Item2, x0 + M(42), yy, 10, true, left[k].Item1.StartsWith("Pallet") ? Red : XColors.Black, maxW: M(74));
                Text(g, right[k].Item1, x0 + M(118), yy, 9.5, c: grey);
                Text(g, right[k].Item2, x0 + M(150), yy, 10, true, maxW: M(34));
                yy += M(5.6) * F;
            }
            Text(g, "Pallets Loaded:", x0 + M(5), yy, 9.5, c: grey); Text(g, $"{lines.Count}  (returnable)", x0 + M(42), yy, 10, true);
            Text(g, "Vehicle Type:", x0 + M(118), yy, 9.5, c: grey); Text(g, pk.VehicleType ?? "", x0 + M(150), yy, 10, true, maxW: M(34));
            return y + h + M(4);
        }

        double[] cw = [8, 21, 18, 40, 26, 12, 12, 15, 22, 12];
        (string, string)[] heads = [("Sl", ""), ("Inv No.", ""), ("Inv Date", ""), ("Item Code", ""), ("Cust Part No", ""), ("No of", "Case"), ("Qty", "/Case"), ("Act", "Qty"), ("Line Amount", ""), ("Pallet", "Type")];
        int[] rightCols = [0, 1, 2, 5, 6, 7, 8];
        var hasAmt = items.Any(i => i.Amount is > 0);

        double TableHead(double y)
        {
            var hh = M(9) * F; var x = x0;
            g.DrawRectangle(new XSolidBrush(Grey), x0, y, tw, hh); g.DrawRectangle(pen8, x0, y, tw, hh);
            for (var k = 0; k < cw.Length; k++)
            {
                var w = M(cw[k]); if (k > 0) g.DrawLine(pen8, x, y, x, y + hh);
                var (a, b) = heads[k];
                if (b.Length > 0) { Text(g, a, x + w / 2, y + M(4) * F, 8, true, align: 'c'); Text(g, b, x + w / 2, y + M(7.7) * F, 8, true, align: 'c'); }
                else Text(g, a, x + w / 2, y + M(5.8) * F, 8, true, align: 'c');
                x += w;
            }
            return y + hh;
        }

        double TableRow(double y, string[] v, bool bold = false)
        {
            var x = x0;
            for (var k = 0; k < v.Length; k++)
            {
                var w = M(cw[k]); g.DrawLine(pen5, x, y, x, y + RH);
                if (v[k].Length > 0)
                {
                    if (rightCols.Contains(k) || bold && k == 4) Text(g, v[k], x + w - M(1.5), y + RH - M(1.5) * F, 8.5, bold, align: 'r', maxW: w - M(2.5));
                    else Text(g, v[k], x + M(1.5), y + RH - M(1.5) * F, 8.5, bold, maxW: w - M(2.5));
                }
                x += w;
            }
            g.DrawLine(pen5, x0 + tw, y, x0 + tw, y + RH); g.DrawLine(pen5, x0, y + RH, x0 + tw, y + RH);
            return y + RH;
        }

        void Footer()
        {
            Text(g, $"AIS AssetTrack v{Program.Version} · pick list {pk.PicklistNo} · printed {now:dd-MMM-yy HH:mm} · Developed by RYZ Systems", x0, H - M(13.5), 6.8, c: XColor.FromArgb(102, 102, 102));
            Text(g, "The OUT gate accepts only a QR printed by AssetTrack for this gate pass and vehicle.", x0, H - M(9.5), 6.8, c: Red);
        }
        double NewPage() { Footer(); g.Dispose(); return Top(false); }

        var y = Top(true);
        y = Details(y);
        if (items.Count > 0)
        {
            y = TableHead(y);
            for (var k = 0; k < items.Count; k++)
            {
                if (y + RH > H - BOTTOM) y = TableHead(NewPage());
                var it = items[k];
                y = TableRow(y, [(k + 1).ToString(), it.InvoiceNo ?? "", it.InvoiceDate?.ToString("dd-MMM-yy") ?? "", it.PartNo ?? "", it.CustPart ?? "",
                    Num(it.Cases), Num(it.QtyPerCase), Num(it.Qty), Num(it.Amount, 2), it.PalletType ?? ""]);
            }
            if (y + RH + M(9) > H - BOTTOM) y = TableHead(NewPage());
            y = TableRow(y, ["", "", "", "", "Total:", Num(items.Sum(i => i.Cases ?? 0)), Num(items.Sum(i => i.QtyPerCase ?? 0)), items.Sum(i => i.Qty ?? 0).ToString("N2"),
                hasAmt ? Num(items.Sum(i => i.Amount ?? 0), 2) : "", ""], true);
            if (hasAmt)
            {
                y += M(6);
                Text(g, "Amount (In Words):", x0 + M(2), y, 9.5, c: grey);
                Text(g, AmountInWords(items.Sum(i => i.Amount ?? 0)), x0 + M(35), y, 9.5, true, maxW: tw - M(36));
            }
            y += M(7);
        }

        const int ncol = 6; var colw = tw / ncol;
        double PalHead(double yy, bool cont = false)
        {
            g.DrawRectangle(new XSolidBrush(Grey), x0, yy, tw, M(6) * F); g.DrawRectangle(pen8, x0, yy, tw, M(6) * F);
            Text(g, $"RETURNABLE PALLETS LOADED: {lines.Count}{(cont ? "  (continued)" : "")}     ·     Pallet Challan No: {pk.ChallanNo ?? "pending"}", x0 + M(2), yy + M(4.2) * F, 8.5, true);
            return yy + M(6) * F;
        }
        if (y + M(6) + PRH > H - BOTTOM) y = NewPage();
        y = PalHead(y);
        var i0 = 0; var n = lines.Count;
        while (i0 < n)
        {
            var rows = Math.Min(Math.Max(1, (int)((H - BOTTOM - y) / PRH)), (int)Math.Ceiling((n - i0) / (double)ncol));
            var chunk = lines.Skip(i0).Take(rows * ncol).ToList();
            for (var j = 0; j < chunk.Count; j++)
            {
                int ci = j / rows, ri = j % rows;
                double x = x0 + ci * colw, yy = y + (ri + 1) * PRH - M(1.3) * F;
                Text(g, (i0 + j + 1).ToString(), x + M(7), yy, 7, c: XColor.FromArgb(115, 115, 115), align: 'r');
                Text(g, Loading.ShortRef(chunk[j].PalletNo), x + M(9), yy, 7.2, true, maxW: colw - M(10));
            }
            g.DrawRectangle(pen5, x0, y, tw, rows * PRH);
            for (var ci = 1; ci < ncol; ci++) g.DrawLine(pen5, x0 + ci * colw, y, x0 + ci * colw, y + rows * PRH);
            i0 += chunk.Count; y += rows * PRH;
            if (i0 < n) y = PalHead(NewPage(), true);
        }
        if (n == 0) { Text(g, "No pallets scanned", x0 + M(3), y + M(4), 8.5); y += M(6); }
        y += M(6);
        var sh = M(28) * Math.Max(F, 0.85);
        if (y + sh > H - BOTTOM) y = NewPage();
        (string, string, string, string)[] signs = [("PDI", "Planning Bench login", pk.PdiSign ?? "—", ""),
            ("LOGISTICS", "Shift supervisor · Planning Bench login", pk.SupervisorSign ?? "—", ""), ("SECURITY", "Loading verified · HHT login", who, now.ToString("dd-MMM-yy HH:mm"))];
        var sw = tw / 3;
        for (var k = 0; k < 3; k++)
        {
            var x = x0 + k * sw; var (label, sub, name, when) = signs[k];
            g.DrawRectangle(pen8, x, y, sw, sh);
            Text(g, label, x + M(2), y + M(4.5), 8.5, true);
            Text(g, sub, x + M(2), y + M(8), 6.5, c: XColor.FromArgb(102, 102, 102));
            Text(g, name, x + M(2), y + M(13.5), 8.5, maxW: sw - M(4));
            if (when.Length > 0) Text(g, when, x + M(2), y + M(17.5), 8);
            Text(g, "Sign: ______________________", x + M(2), y + sh - M(3.5), 8);
        }
        Footer(); g.Dispose();
        for (var p = 0; p < doc.PageCount; p++)                      // "X of Y" on every page
        {
            using var gg = XGraphics.FromPdfPage(doc.Pages[p]);
            Text(gg, $"{p + 1} of {doc.PageCount}", x0 + tw - M(2), M(11), 11, align: 'r');
            Text(gg, $"Page {p + 1} of {doc.PageCount}", x0 + tw, doc.Pages[p].Height.Point - M(13.5), 8, true, align: 'r');
        }
        using var outp = new MemoryStream(); doc.Save(outp); return outp.ToArray();
    }
}
