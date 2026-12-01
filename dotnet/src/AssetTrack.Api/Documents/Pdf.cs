using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace AssetTrack.Api.Documents;

/// <summary>Fonts for PDFsharp: Arial on the Windows / IIS server; Liberation / DejaVu Sans on Linux (build server tests).
/// PDFsharp and QRCoder are MIT licensed - free for any company size. Developed by RYZ Systems</summary>
public class FontResolver : IFontResolver
{
    static readonly string[] Dirs = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts"), "/usr/share/fonts"];
    static readonly (string reg, string bold)[] Names = [("arial.ttf", "arialbd.ttf"), ("LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf"), ("DejaVuSans.ttf", "DejaVuSans-Bold.ttf")];
    static readonly Dictionary<string, byte[]> Cache = new();

    static string? Find(string file) => Dirs.Where(Directory.Exists)
        .SelectMany(d => Directory.EnumerateFiles(d, file, new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true })).FirstOrDefault();

    public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new(bold ? "AT-Bold" : "AT-Regular");

    public byte[] GetFont(string faceName)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(faceName, out var b)) return b;
            foreach (var (reg, bold) in Names)
                if (Find(faceName == "AT-Bold" ? bold : reg) is { } f) return Cache[faceName] = File.ReadAllBytes(f);
            throw new InvalidOperationException("No font found for PDFs (Arial / Liberation Sans / DejaVu Sans)");
        }
    }

    public static void Install() { if (GlobalFontSettings.FontResolver is not FontResolver) GlobalFontSettings.FontResolver = new FontResolver(); }
}

public static class Mm
{
    public static double M(double mm) => mm * 72 / 25.4;
    public static XFont F(double size, bool bold = false) => new("Arial", size, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
    public static readonly XColor Ink = XColor.FromArgb(41, 51, 82), Grey = XColor.FromArgb(209, 214, 222), Red = XColor.FromArgb(199, 15, 46);

    public static void Text(XGraphics g, string? t, double x, double y, double size, bool bold = false, XColor? c = null, char align = 'l', double maxW = 0)
    {
        t ??= "";
        var f = F(size, bold);
        if (maxW > 0) while (size > 5.5 && g.MeasureString(t, f).Width > maxW) { size -= 0.5; f = F(size, bold); }
        var w = g.MeasureString(t, f).Width;
        var xx = align == 'r' ? x - w : align == 'c' ? x - w / 2 : x;
        g.DrawString(t, f, new XSolidBrush(c ?? XColors.Black), xx, y);
    }

    static readonly string[] Ones = "Zero One Two Three Four Five Six Seven Eight Nine Ten Eleven Twelve Thirteen Fourteen Fifteen Sixteen Seventeen Eighteen Nineteen".Split(' ');
    static readonly string[] Tens = "_ _ Twenty Thirty Forty Fifty Sixty Seventy Eighty Ninety".Split(' ');
    static string W99(long n) => n < 20 ? Ones[n] : Tens[n / 10] + (n % 10 == 0 ? "" : " " + Ones[n % 10]);
    static string Words(long n)
    {
        if (n == 0) return "Zero";
        var o = new List<string>();
        foreach (var (div, name) in new[] { (10_000_000L, "Crore"), (100_000L, "Lakh"), (1000L, "Thousand"), (100L, "Hundred") })
            if (n >= div) { var q = n / div; n %= div; o.Add($"{(q >= 100 ? Words(q) : W99(q))} {name}"); }
        if (n > 0) o.Add(W99(n));
        return string.Join(" ", o);
    }
    /// <summary>Indian numbering (crore, lakh): 364294.91 -> "Three Lakh Sixty Four Thousand Two Hundred Ninety Four and paise Ninety One only".</summary>
    public static string AmountInWords(double v)
    {
        var r = (long)v; var p = (long)Math.Round((v - r) * 100);
        return Words(r) + (p > 0 ? $" and paise {W99(p)}" : "") + " only";
    }
}
