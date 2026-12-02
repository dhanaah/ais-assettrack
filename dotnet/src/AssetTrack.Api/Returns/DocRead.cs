using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Returns;

/// <summary>Customer's manual return document (photo read on the HHT) -> pallet numbers matched to the AIS ledger - same rules as
/// docread.py: full QR number, type + serial (F-2948, NF7944), number only, usual reading slips (O/0, I/1, S/5, B/8, Z/2, G/6), one wrong
/// digit = "probable"; type-only counts (F - 4, FLAT PALLET 6) and the total the customer wrote. Optional AI reading of the photo on
/// the server when IT sets an AI key (appsettings "Ai": ApiKey / Url / Model, or PALLET_AI_*). Developed by RYZ Systems</summary>
public class DocRead(AppDb db, GcsApply apply, IConfiguration conf, IHttpClientFactory http, ILogger<DocRead> log)
{
    static string Dig(string s) => new(s.Select(ch => ch switch { 'O' or 'Q' or 'D' => '0', 'I' or 'L' or '|' => '1', 'S' => '5', 'B' => '8', 'Z' => '2', 'G' => '6', _ => ch }).ToArray());
    static readonly Regex Full = new(@"AIS\s*[-. ]?\s*[A-Z]{2,6}\s*[-. ]\s*([A-Z]{1,8})\s*[-. ]\s*([0-9OILSBZG]{3,8})");
    static readonly Regex Typed = new(@"(?<![A-Z0-9])([A-Z]{1,4})\s*[-./ ]?\s*([0-9][0-9OILSBZG]{2,6}|[OILSBZG][0-9][0-9OILSBZG]{1,5})(?![0-9])");
    static readonly HashSet<string> Labels = ["NO", "DC", "DN", "INV", "BILL", "PO", "SO", "QTY", "NOS", "TOTAL", "DATE", "DT", "VEH", "PH", "MOB", "CELL", "TEL", "GST", "PIN",
        "CODE", "REF", "CH", "CHL", "GP", "LR", "RS", "AMT", "KG", "KGS", "WT", "SL", "SR", "S", "SNO", "PAGE", "PG"];
    static readonly Regex Num = new(@"(?<![A-Z0-9])(\d{3,7})(?![0-9])");
    static readonly Regex[] Totals =
    [
        new(@"TOTAL[^0-9\n]{0,25}?(\d{1,3})(?!\d)"),
        new(@"(?:NO\.?\s*OF\s*)?(?:EMPTY\s*)?(?:PALLETS?|PLTS?|TROLLEYS?|BINS?)\s*(?:QTY|NOS?)?\s*[:=\-]?\s*(\d{1,3})(?![\d/.-])"),
        new(@"(?<![\d/.-])(\d{1,3})\s*(?:NOS\.?|PCS\.?|NUMBERS)?\s*(?:OF\s*)?(?:EMPTY\s*)?(?:PALLETS?|PLTS?|TROLLEYS?|BINS?)\b"),
        new(@"\bQTY\.?\s*[:=\-]?\s*(\d{1,3})(?![\d/.-])"),
        new(@"(?<![\d/.-])(\d{1,3})\s*NOS\b"),
    ];
    const string AiPrompt = "Photo of a customer's document for returnable pallets sent back to the glass maker AIS (layout differs per customer; " +
        "may be printed or handwritten, may be a table). List every PALLET identification written on it, one per line, exactly " +
        "as written (examples: F-2948, NF7944, RW 1392, AIS-CHN-F-02948-0010001, or bare numbers in a pallet / trolley / bin " +
        "column). Do NOT list document numbers, dates, vehicle numbers, phone numbers, quantities or part numbers. " +
        "If a number is unclear, give your best reading. If pallets are written only by type with a quantity (e.g. F - 4, Flat pallet 6), " +
        "write one line per type as TYPE QTY NOS. Last line: TOTAL=<pallet count stated on the document, or ?>";

    public record Tok(string Raw, string? Type, int Serial);
    static (string Type, int Serial)? Key(string pno) => GcsApply.PalletIdRe.Match(pno ?? "") is { Success: true } m ? (m.Groups[2].Value, int.Parse(m.Groups[3].Value)) : null;

    async Task<Dictionary<string, string>> TypeAliases()
    {
        var al = new Dictionary<string, string>();
        foreach (var c in (await db.Pallets.Select(p => p.PalletNo).ToListAsync()).Select(Key).Where(k => k != null).Select(k => k!.Value.Type).Distinct()) al[c] = c;
        foreach (var pt in await db.PalletTypes.ToListAsync())
        {
            var code = (pt.Code ?? "").ToUpperInvariant(); if (code.Length == 0) continue;
            al[code] = code;
            var d = Regex.Replace((pt.Description ?? "").ToUpperInvariant(), "[^A-Z ]+", " ");
            d = Regex.Replace(d, @"\b(PALLETS?|PLTS?|TYPE|RETURNABLE|EMPTY)\b", " ");
            d = Regex.Replace(d, @"\s+", " ").Trim();
            if (d.Length >= 3) al[d] = code;
        }
        return al;
    }

    /// <summary>Pallets written by type only ('F - 4', 'NF:2 NOS', '4 NOS F'); returns counts and the text with those parts blanked.</summary>
    public static (Dictionary<string, int>, string) TypeCounts(string text, Dictionary<string, string> aliases)
    {
        var t = (text ?? "").ToUpperInvariant(); var o = new Dictionary<string, int>();
        if (aliases.Count == 0) return (o, t);
        var alt = string.Join("|", aliases.Keys.OrderByDescending(a => a.Length).Select(a => Regex.Escape(a).Replace("\\ ", "\\s*")));
        const string unit = @"(?:NOS?\.?|PCS\.?|PALLETS?|PLTS?)";
        var fwd = new Regex($@"(?<![A-Z0-9])({alt})(?:\s*(?:PALLETS?|PLTS?|TYPE))?\s*[-:=X*×]?\s*(\d{{1,3}})\s*({unit})?(?![0-9A-Z/.-])");
        var rev = new Regex($@"(?<![0-9A-Z/.-])(\d{{1,3}})\s*{unit}?\s*(?:OF\s*)?({alt})(?:\s*(?:PALLETS?|PLTS?))?(?![A-Z0-9])");
        var spans = new List<(int A, int B)>();
        foreach (Match m in fwd.Matches(t))
        {
            var n = int.Parse(m.Groups[2].Value);
            if ((m.Groups[2].Value.Length <= 2 || m.Groups[3].Success) && n is > 0 and < 500 && aliases.TryGetValue(Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim(), out var code))
            { o[code] = o.GetValueOrDefault(code) + n; spans.Add((m.Index, m.Index + m.Length)); }
        }
        foreach (Match m in rev.Matches(t))
        {
            if (spans.Any(s => s.A <= m.Index && m.Index < s.B)) continue;
            var n = int.Parse(m.Groups[1].Value);
            if (aliases.TryGetValue(Regex.Replace(m.Groups[2].Value, @"\s+", " ").Trim(), out var code)
                && (n is > 0 and < 500 && Regex.IsMatch(m.Value, $@"\d\s*{unit}") || Regex.IsMatch(m.Value, "PALLETS?|PLTS?")))
            { o[code] = o.GetValueOrDefault(code) + n; spans.Add((m.Index, m.Index + m.Length)); }
        }
        var chars = t.ToCharArray();
        foreach (var (a, b) in spans) for (var i = a; i < b; i++) chars[i] = ' ';
        return (o, new string(chars));
    }

    public static List<Tok> Tokens(string text, HashSet<string> types)
    {
        var t = (text ?? "").ToUpperInvariant();
        t = Regex.Replace(t, @"\b[A-Z]{2}\s?-?\d{1,2}\s?-?[A-Z]{1,3}\s?-?\d{3,4}\b", " ");                              // vehicle numbers
        t = Regex.Replace(t, @"\b(?:PIN|PINCODE)?\s*[-:]?\s*\b\d{3}\s\d{3}\b", " ");                                   // PIN code 602 117
        t = Regex.Replace(t, @"\b(?:DC|D\.C\.|CHALLAN|INVOICE|INV|PO|GP|LR|GR|BILL|REF|GSTIN|PIN|MOB(?:ILE)?|PH(?:ONE)?)\s*(?:NO\.?|NUMBER|#)?\s*[:.\-]?\s*[A-Z0-9/\-]*\d[A-Z0-9/\-]*", " ");
        t = Regex.Replace(t, @"\b\d{1,2}[-/.]\d{1,2}[-/.]\d{2,4}\b|\b\d{1,2}[-/. ](JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[A-Z]*[-/. ]\d{2,4}\b|\b\d{1,2}:\d{2}(:\d{2})?\b", " ");
        var o = new List<Tok>(); var used = new List<(int A, int B)>();
        foreach (Match m in Full.Matches(t))
        {
            var num = Dig(m.Groups[2].Value);
            if (num.All(char.IsDigit)) { o.Add(new(m.Value.Trim(), types.Contains(m.Groups[1].Value) ? m.Groups[1].Value : null, int.Parse(num))); used.Add((m.Index, m.Index + m.Length)); }
        }
        foreach (Match m in Typed.Matches(t))
        {
            if (used.Any(s => s.A <= m.Index && m.Index < s.B)) continue;
            string? typ = m.Groups[1].Value; var num = Dig(m.Groups[2].Value);
            if (!num.All(char.IsDigit)) continue;
            if (!types.Contains(typ) && Labels.Contains(typ)) { used.Add((m.Index, m.Index + m.Length)); continue; }   // "DC No 7781": a document field
            if (!types.Contains(typ)) typ = typ.Length >= 2 && types.Contains(typ[^2..]) ? typ[^2..] : types.Contains(typ[^1..]) ? typ[^1..] : null;
            o.Add(new(m.Value.Trim(), typ, int.Parse(num))); used.Add((m.Index, m.Index + m.Length));
        }
        foreach (Match m in Num.Matches(t))
        {
            if (used.Any(s => s.A <= m.Index && m.Index < s.B)) continue;
            o.Add(new(m.Groups[1].Value, null, int.Parse(m.Groups[1].Value)));
        }
        var seen = new HashSet<(string?, int)>();
        return o.Where(x => seen.Add((x.Type, x.Serial))).ToList();
    }

    static bool OneOff(int a, int b)
    {
        string sa = a.ToString(), sb = b.ToString();
        if (sa.Length == sb.Length) return sa.Zip(sb).Count(z => z.First != z.Second) == 1;
        if (Math.Abs(sa.Length - sb.Length) == 1)
        {
            var (s, l) = sa.Length < sb.Length ? (sa, sb) : (sb, sa);
            return Enumerable.Range(0, l.Length).Any(i => l.Remove(i, 1) == s);
        }
        return false;
    }

    public static int? StatedTotal(string text)
    {
        var t = (text ?? "").ToUpperInvariant();
        foreach (var rx in Totals)
        {
            var vals = rx.Matches(t).Select(m => int.Parse(m.Groups[1].Value)).Where(v => v is > 0 and < 1000).ToList();
            if (vals.Count > 0) return vals.Max();
        }
        return null;
    }

    public async Task<Dictionary<string, object?>> Match(string plant, string customer, string text)
    {
        var atCust = (await db.Pallets.Where(p => p.CustomerCode == customer && p.Status == "AT_CUSTOMER").ToListAsync()).Where(p => Key(p.PalletNo) != null).ToList();
        var types = (await db.Pallets.Select(p => p.PalletNo).ToListAsync()).Select(Key).Where(k => k != null).Select(k => k!.Value.Type).ToHashSet();
        var byKey = atCust.GroupBy(p => Key(p.PalletNo)!.Value).ToDictionary(g => g.Key, g => g.First());
        var (tcount, restText) = TypeCounts(text, await TypeAliases());
        var toks = Tokens(restText, types);
        var matched = new List<object>(); var probable = new List<object>(); var other = new List<object>(); var unread = new List<string>(); var taken = new HashSet<string>();
        void Add(List<object> l, Pallet p, Tok t, string how) { taken.Add(p.PalletNo); l.Add(new { pallet_no = p.PalletNo, @ref = Loading.ShortRef(p.PalletNo), raw = t.Raw, how }); }
        var rest = new List<Tok>();
        foreach (var t in toks)                       // 1. exact type + serial at this customer
            if (t.Type != null && byKey.TryGetValue((t.Type, t.Serial), out var p) && !taken.Contains(p.PalletNo)) Add(matched, p, t, "exact"); else rest.Add(t);
        var rest2 = new List<Tok>();
        foreach (var t in rest)                       // 2. number only, one pallet at the customer with that serial
        {
            var c = atCust.Where(p => Key(p.PalletNo)!.Value.Serial == t.Serial && !taken.Contains(p.PalletNo)).ToList();
            if (c.Count == 1) Add(t.Type is null ? matched : probable, c[0], t, t.Type is null ? "number" : "type differs"); else rest2.Add(t);
        }
        var cache = new Dictionary<string, string?>();
        foreach (var t in rest2)
        {
            if (t.Type != null && await apply.PalletFromRef($"{t.Type}{t.Serial}", plant, cache) is { } pno && await db.Pallets.FindAsync(pno) is { } pal && !taken.Contains(pal.PalletNo))
            {   // 3. own pallet, but the ledger has it elsewhere
                taken.Add(pal.PalletNo);
                other.Add(new { pallet_no = pal.PalletNo, @ref = Loading.ShortRef(pal.PalletNo), raw = t.Raw, how = "ledger elsewhere", status = pal.Status, customer = pal.CustomerCode });
                continue;
            }
            var c = atCust.Where(p => !taken.Contains(p.PalletNo) && (t.Type is null || Key(p.PalletNo)!.Value.Type == t.Type) && OneOff(Key(p.PalletNo)!.Value.Serial, t.Serial)).ToList();
            if (c.Count == 1) Add(probable, c[0], t, "one digit differs");             // 4. one digit misread
            else if (t.Type != null || t.Serial.ToString().Length >= 4) unread.Add(t.Raw);
        }
        var held = atCust.GroupBy(p => Key(p.PalletNo)!.Value.Type).ToDictionary(g => g.Key, g => g.Count());
        var read = matched.Count + probable.Count + other.Count + unread.Count;
        var stated = StatedTotal(restText);
        var kind = read > 0 && tcount.Count == 0 ? "list" : tcount.Count > 0 && read == 0 ? "types" : tcount.Count > 0 ? "mixed" : stated != null ? "total" : "none";
        return new()
        {
            ["matched"] = matched, ["probable"] = probable, ["other"] = other, ["unread"] = unread.Take(40).ToList(), ["read"] = read, ["at_customer"] = atCust.Count,
            ["type_counts"] = tcount.OrderBy(x => x.Key).Select(x => new { type = x.Key, doc_qty = x.Value, at_customer = held.GetValueOrDefault(x.Key) }).ToList(),
            ["stated_total"] = stated ?? (tcount.Count > 0 ? tcount.Values.Sum() : null), ["doc_kind"] = kind,
        };
    }

    string? Ai(string key, string env) => conf[$"Ai:{key}"] is { Length: > 0 } v ? v : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e : null;
    public bool AiEnabled => Ai("ApiKey", "PALLET_AI_API_KEY") != null;

    /// <summary>AI vision reading of the photo (Messages API format); null when not set up or not reachable - never stops the gate.</summary>
    async Task<string?> AiText(byte[] image, string mediaType = "image/jpeg")
    {
        if (Ai("ApiKey", "PALLET_AI_API_KEY") is not { } key || image.Length == 0) return null;
        try
        {
            var c = http.CreateClient("ai"); c.Timeout = TimeSpan.FromSeconds(45);
            var req = new HttpRequestMessage(HttpMethod.Post, Ai("Url", "PALLET_AI_URL") ?? "https://api.anthropic.com/v1/messages")
            {
                Content = JsonContent.Create(new
                {
                    model = Ai("Model", "PALLET_AI_MODEL") ?? "claude-sonnet-5-5", max_tokens = 1500,
                    messages = new[] { new { role = "user", content = new object[] {
                        new { type = "image", source = new { type = "base64", media_type = mediaType, data = Convert.ToBase64String(image) } },
                        new { type = "text", text = AiPrompt } } } },
                }),
            };
            req.Headers.Add("x-api-key", key); req.Headers.Add("anthropic-version", "2023-06-01");
            var r = await c.SendAsync(req); r.EnsureSuccessStatusCode();
            var j = await r.Content.ReadFromJsonAsync<JsonObject>();
            return string.Join("\n", (j?["content"] as JsonArray ?? []).Where(b => b?["type"]?.ToString() == "text").Select(b => b!["text"]?.ToString()));
        }
        catch (Exception e) { log.LogWarning("AI document reading failed: {E}", e.Message); return null; }
    }

    public async Task<Dictionary<string, object?>> Read(string plant, string customer, string deviceText, byte[]? image)
    {
        var ai = image is { Length: > 0 } ? await AiText(image) : null; int? aiTotal = null;
        if (ai != null)
        {
            var m = Regex.Match(ai.ToUpperInvariant(), @"TOTAL\s*=\s*(\d+)"); if (m.Success) aiTotal = int.Parse(m.Groups[1].Value);
            ai = Regex.Replace(ai, @"(?im)^\s*TOTAL\s*=.*$", "");
        }
        var text = string.Join("\n", new[] { deviceText, ai }.Where(x => !string.IsNullOrEmpty(x)));
        var res = await Match(plant, customer, text);
        res["ai"] = ai != null; res["ai_enabled"] = AiEnabled; res["stated_total"] = aiTotal ?? res["stated_total"]; res["text"] = text.Length > 20000 ? text[..20000] : text;
        return res;
    }
}
