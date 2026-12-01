using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssetTrack.Api.Documents;
using AssetTrack.Api.Parts;
using AssetTrack.Api.Security;
using ClosedXML.Excel;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using static AssetTrack.Api.Documents.Mm;

namespace AssetTrack.Api.Endpoints;

public record TableIn(List<string> columns, List<List<JsonElement>> rows, string title = "AssetTrack", string? subtitle = null);

/// <summary>Master data Excel (template / data / upload / delete) and the Excel / PDF download of any table shown on the web -
/// same routes as masterio.py and exports.py. Developed by RYZ Systems</summary>
public static partial class MasterIoEndpoints
{
    const string Xl = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}([ T]\d{2}:\d{2}(:\d{2})?(\.\d+)?)?")] private static partial Regex Iso();
    static string FileName(string title, string ext) => $"{(Regex.Replace(title, "[^A-Za-z0-9]+", "_").Trim('_') is { Length: > 0 } t ? (t.Length > 60 ? t[..60] : t) : "AssetTrack")}_{DateTime.Now:dd-MMM-yy_HHmm}.{ext}";

    /// <summary>Numbers stay numbers; ISO dates become real dates; codes with a leading 0 stay text.</summary>
    static object? Val(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined: return null;
            case JsonValueKind.Number: return e.GetDouble();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
        }
        var s = e.ToString().Trim();
        if (Iso().IsMatch(s) && DateTime.TryParse(s.Length > 19 ? s[..19] : s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        var t = s.Replace(",", "");
        if (Regex.IsMatch(t, @"^-?\d+(\.\d+)?$") && !(t.Length > 1 && t.StartsWith('0') && !t.Contains('.')) && t.Length < 15) return double.Parse(t, CultureInfo.InvariantCulture);
        return s;
    }
    static string Show(object? v) => v switch
    {
        null => "", DateTime d => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "dd-MMM-yy" : "dd-MMM-yy HH:mm", CultureInfo.InvariantCulture),
        double x => x.ToString(CultureInfo.InvariantCulture), _ => v.ToString() ?? "",
    };

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");
        g.MapGet("/masters/{kind}/template.xlsx", async (string kind, HttpContext ctx, AuthService auth) =>
        {
            var p = await auth.Current(ctx); MasterIo.Allow(p, kind);
            return Results.File(MasterIo.Xlsx(kind, [], true), Xl, $"AssetTrack_{MasterIo.SpecOf(kind).Title.Replace(' ', '_')}_Template.xlsx");
        });
        g.MapGet("/masters/{kind}/data.xlsx", async (string kind, HttpContext ctx, AuthService auth, MasterIo io) =>
        {
            var p = await auth.Current(ctx);
            return Results.File(await io.Current(kind, p), Xl, $"AssetTrack_{MasterIo.SpecOf(kind).Title.Replace(' ', '_')}_{DateTime.Now:dd-MMM-yy}.xlsx");
        });
        g.MapPost("/masters/{kind}/upload", async (string kind, HttpContext ctx, AuthService auth, MasterIo io) =>
        {
            var p = await auth.Current(ctx);
            var form = await ctx.Request.ReadFormAsync(); var f = form.Files["file"] ?? throw new ApiError(400, "file required");
            using var ms = new MemoryStream(); await f.CopyToAsync(ms);
            return Results.Ok(await io.Upload(kind, f.FileName, ms.ToArray(), p, ctx));
        }).DisableAntiforgery();
        g.MapDelete("/masters/{kind}/{key}", async (string kind, string key, string? plant, HttpContext ctx, AuthService auth, MasterIo io) =>
            Results.Ok(await io.Delete(kind, key, plant, await auth.Current(ctx), ctx)));

        g.MapPost("/export/xlsx", async (TableIn body, HttpContext ctx, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet(Regex.Replace(body.title, @"[\[\]\*\?/\\:]", "") is { Length: > 0 } t ? (t.Length > 31 ? t[..31] : t) : "Data");
            ws.Cell(1, 1).Value = $"AIS AssetTrack - {body.title}"; ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(1, 1).Style.Font.FontSize = 13; ws.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#1E3A8A");
            ws.Cell(2, 1).Value = $"{body.subtitle}  Downloaded {DateTime.Now:dd-MMM-yy HH:mm} by {p.User.UserId} · Developed by RYZ Systems"; ws.Cell(2, 1).Style.Font.Italic = true; ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#64748B");
            const int hdr = 4; var widths = body.columns.Select(h => h.Length + 2).ToArray();
            for (var c = 0; c < body.columns.Count; c++)
            {
                var cell = ws.Cell(hdr, c + 1); cell.Value = body.columns[c];
                cell.Style.Font.Bold = true; cell.Style.Font.FontColor = XLColor.White; cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E3A8A");
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; cell.Style.Alignment.WrapText = true;
            }
            for (var r = 0; r < body.rows.Count; r++)
                for (var c = 0; c < Math.Min(body.rows[r].Count, body.columns.Count); c++)
                {
                    var v = Val(body.rows[r][c]); var cell = ws.Cell(hdr + 1 + r, c + 1);
                    switch (v)
                    {
                        case null: break;
                        case DateTime d: cell.Value = d; cell.Style.DateFormat.Format = d.TimeOfDay == TimeSpan.Zero ? "dd-mmm-yy" : "dd-mmm-yy hh:mm"; break;
                        case double x: cell.Value = x; break;
                        case bool b: cell.Value = b; break;
                        default: cell.SetValue(v.ToString()); break;
                    }
                    widths[c] = Math.Max(widths[c], Math.Min(50, body.rows[r][c].ToString().Length + 2));
                }
            for (var c = 0; c < widths.Length; c++) ws.Column(c + 1).Width = Math.Max(9, widths[c]);
            ws.SheetView.FreezeRows(hdr);
            if (body.columns.Count > 0) ws.Range(hdr, 1, hdr + Math.Max(1, body.rows.Count), body.columns.Count).SetAutoFilter();
            using var ms = new MemoryStream(); wb.SaveAs(ms);
            return Results.File(ms.ToArray(), Xl, FileName(body.title, "xlsx"));
        });

        g.MapPost("/export/pdf", async (TableIn body, HttpContext ctx, AuthService auth, IWebHostEnvironment env) =>
        {
            var p = await auth.Current(ctx);
            FontResolver.Install();
            var n = Math.Max(1, body.columns.Count); var fs = n <= 8 ? 8 : n <= 12 ? 7 : 6;
            var rows = body.rows.Select(r => Enumerable.Range(0, n).Select(i => i < r.Count ? Show(Val(r[i])) : "").ToArray()).ToList();
            var doc = new PdfDocument(); doc.Info.Title = body.title; doc.Info.Author = "AIS AssetTrack - Developed by RYZ Systems";
            var logo = Path.Combine(env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), "brand", "ais-logo.jpg");
            var when = DateTime.Now.ToString("dd-MMM-yy HH:mm", CultureInfo.InvariantCulture);
            XGraphics gr = null!; double W = 0, H = 0, y = 0;
            var lens = Enumerable.Range(0, n).Select(i => Math.Min(40, Math.Max(4, Math.Max(i < body.columns.Count ? body.columns[i].Length : 0, rows.Take(300).Select(r => r[i].Length).DefaultIfEmpty(0).Max())))).ToArray();
            double[] cw = null!; var rh = M(fs * 0.62 + 2.2);
            var pages = new List<PdfPage>();
            void Head()
            {
                var x = M(10);
                gr.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x1E, 0x3A, 0x8A)), x, y, W - M(20), rh);
                for (var i = 0; i < n; i++) { Text(gr, i < body.columns.Count ? body.columns[i] : "", x + cw[i] / 2, y + rh - M(1.3), fs, true, XColors.White, 'c', cw[i] - M(1)); x += cw[i]; }
                y += rh;
            }
            void NewPage()
            {
                gr?.Dispose();
                var pg = doc.AddPage(); pg.Size = PdfSharp.PageSize.A4; pg.Orientation = PdfSharp.PageOrientation.Landscape; pages.Add(pg);
                gr = XGraphics.FromPdfPage(pg); W = pg.Width.Point; H = pg.Height.Point;
                cw ??= lens.Select(l => (W - M(20)) * l / lens.Sum()).ToArray();
                if (File.Exists(logo)) { using var img = XImage.FromFile(logo); var f = Math.Min(M(22) / img.PointWidth, M(15) / img.PointHeight); gr.DrawImage(img, M(10), M(4), img.PointWidth * f, img.PointHeight * f); }
                Text(gr, body.title, M(36), M(11), 13, true, XColor.FromArgb(0x1E, 0x3A, 0x8A));
                Text(gr, (string.IsNullOrEmpty(body.subtitle) ? "" : body.subtitle + "  ·  ") + $"{body.rows.Count} rows  ·  downloaded {when} by {p.User.UserId}", M(36), M(16), 8, c: XColor.FromArgb(0x64, 0x74, 0x8B));
                y = M(23); Head();
            }
            NewPage();
            if (rows.Count == 0) Text(gr, "No rows", M(10), y + M(6), 9);
            for (var r = 0; r < rows.Count; r++)
            {
                if (y + rh > H - M(12)) NewPage();
                if (r % 2 == 1) gr.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xF1, 0xF5, 0xF9)), M(10), y, W - M(20), rh);
                var x = M(10);
                for (var i = 0; i < n; i++)
                {
                    gr.DrawRectangle(new XPen(XColor.FromArgb(0x94, 0xA3, 0xB8), 0.3), x, y, cw[i], rh);
                    Text(gr, rows[r][i], x + M(1), y + rh - M(1.3), fs, maxW: cw[i] - M(2)); x += cw[i];
                }
                y += rh;
            }
            gr.Dispose();
            for (var i = 0; i < pages.Count; i++)
            {
                using var gg = XGraphics.FromPdfPage(pages[i]);
                Text(gg, $"AIS AssetTrack v{Program.Version} · Developed by RYZ Systems", M(10), pages[i].Height.Point - M(7), 7, c: XColor.FromArgb(0x64, 0x74, 0x8B));
                Text(gg, $"Page {i + 1} of {pages.Count}", pages[i].Width.Point - M(10), pages[i].Height.Point - M(7), 7, c: XColor.FromArgb(0x64, 0x74, 0x8B), align: 'r');
            }
            using var ms = new MemoryStream(); doc.Save(ms);
            return Results.File(ms.ToArray(), "application/pdf", FileName(body.title, "pdf"));
        });
    }
}
