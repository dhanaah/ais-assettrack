using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AssetTrack.Api.Gcs;

/// <summary>Reads GCS files from the ERP (CSV / JSON / TXT): fields found by name, the same rules as gcs.py.
/// One row = Dictionary field -> text. Developed by RYZ Systems</summary>
public static class GcsReader
{
    public static readonly Dictionary<string, string[]> Fields = new()
    {
        ["gcs_no"] = ["gcs_no", "gcs no", "gcs number", "gcs", "gate pass no", "gate pass number", "gatepass number", "gate pass", "gatepass no", "gp no"],
        ["vehicle_no"] = ["vehicle_no", "vehicle no", "vehicle num", "vehicle number", "vehicle", "truck no", "truck", "lorry no"],
        ["vehicle_type"] = ["vehicle_type", "vehicle type", "truck type", "vehicle size", "vehicle model", "type of vehicle"],
        ["customer_code"] = ["customer_code", "customer code", "customer", "consignee code", "ship to code", "ship_to"],
        ["customer_name"] = ["customer_name", "customer name", "to m s", "to", "consignee", "ship to"],
        ["customer_location"] = ["customer_location", "customer location", "cust location", "location", "ship to location", "delivery location", "destination", "customer city", "delivery address"],
        ["invoice_no"] = ["invoice_no", "invoice no", "invoice number", "invoice", "inv no", "inv number"],
        ["invoice_date"] = ["invoice_date", "invoice date", "inv date", "invoice dt", "inv dt", "trx date", "trx_date", "bill date", "invoice_dt"],
        ["so_number"] = ["so_number", "so no", "sale order", "sales order", "order no"],
        ["part_no"] = ["part_no", "part no", "item", "item code", "item no", "part"],
        ["part_desc"] = ["part_desc", "item description", "description", "item desc", "part name", "part description"],
        ["part_qty"] = ["part_qty", "line quantity", "line qty", "act qty", "actual qty", "total qty", "total quantity", "qty", "quantity", "invoice qty"],
        ["cust_part"] = ["cust_part", "cust item number", "customer item number", "cust item no", "cust part", "customer part", "customer part no", "cust part no", "customer part number"],
        ["cases"] = ["cases", "case", "no of cases", "no of case", "case count"],
        ["qty_per_case"] = ["qty_per_case", "quantity per case", "qty case", "qty per case", "std pack", "pack qty", "standard pack"],
        ["pallets"] = ["pallets", "pallet qty", "no of pallets", "pallet count"],
        ["transporter"] = ["transporter", "transporter code", "transporter name"],
        ["gp_date"] = ["gp_date", "date", "gate pass date", "gatepass date", "gcs date", "gp date"],
        ["gp_time"] = ["gp_time", "entry time", "time", "gate pass time", "gcs time"],
        ["remarks"] = ["remarks", "remark"],
        ["gr_lr_no"] = ["gr_lr_no", "gr number", "gr lr no", "gr no", "lr no", "lr number"],
        ["lpn_no"] = ["lpn_no", "lpn number", "lpn no", "lpn", "part card", "part card no"],
        ["status"] = ["status", "gcs status", "gate pass status"],
        ["cancelled_date"] = ["cancelled date", "cancel date"],
        ["cancelled_remarks"] = ["cancelled remarks", "cancel remarks"],
        ["driver_mobile"] = ["driver contact no", "driver contact", "driver mobile", "driver phone"],
        ["transport_mode"] = ["transport mode"],
        ["subinventory"] = ["subinventory", "sub inventory", "subinv"],
        ["sales_type"] = ["sales_type", "sales type", "sale type"],
        ["amount"] = ["amount", "line amount", "line value", "value", "taxable value"],
        ["pallet_type"] = ["pallet_type", "pallet type"],
        ["to_plant"] = ["to_plant", "to plant", "dest plant", "destination plant"],
        ["dispatch_type"] = ["dispatch_type", "type", "order type"],
        ["ewaybill_no"] = ["ewaybill_no", "e-way bill", "eway bill", "ewb no", "e way bill no"],
        ["plant"] = ["plant", "plant code", "org", "from plant"],
        ["pdi_sign"] = ["pdi_sign", "pdi by", "pdi", "pdi user", "pdi checked by", "qc by", "quality by", "pdi name"],
        ["supervisor_sign"] = ["supervisor_sign", "shift supervisor", "supervisor", "shift incharge", "shift in-charge", "planned by", "bench user", "created by"],
        ["pdi_login"] = ["pdi login", "pdi id", "pdi user id"],
        ["supervisor_login"] = ["supervisor login", "supervisor id", "shift supervisor id", "bench login"],
    };

    public static string Norm(string? k) => Regex.Replace((k ?? "").ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    public static Dictionary<string, string> Lookup(IEnumerable<KeyValuePair<string, string?>> d)
    {
        var nd = new Dictionary<string, string?>();
        foreach (var (k, v) in d) nd.TryAdd(Norm(k), v?.Trim());
        var outp = new Dictionary<string, string>();
        foreach (var (field, names) in Fields)
            foreach (var n in names)
                if (nd.TryGetValue(Norm(n), out var v) && !string.IsNullOrEmpty(v) && v != "-") { outp[field] = v; break; }
        return outp;
    }

    public static Dictionary<string, string> ParseText(string text)
    {
        var d = new List<KeyValuePair<string, string?>>();
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line, @"^\s*([A-Za-z][A-Za-z .\-/]{1,30}?)\s*[:#\-]\s*(.+?)\s*$");
            if (m.Success && d.All(x => x.Key != m.Groups[1].Value)) d.Add(new(m.Groups[1].Value, m.Groups[2].Value));
        }
        var o = Lookup(d);
        if (!o.ContainsKey("gcs_no")) { var m = Regex.Match(text, @"\b(GCS[-/ ]?[A-Z0-9][A-Z0-9\-/]{3,})\b", RegexOptions.IgnoreCase); if (m.Success) o["gcs_no"] = m.Groups[1].Value.Replace(" ", ""); }
        if (!o.ContainsKey("vehicle_no")) { var m = Regex.Match(text, @"\b([A-Z]{2}\s?\d{1,2}\s?[A-Z]{1,3}\s?\d{3,4})\b"); if (m.Success) o["vehicle_no"] = m.Groups[1].Value; }
        return o;
    }

    static string Str(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "", JsonValueKind.Number => e.GetRawText(),
        JsonValueKind.True => "True", JsonValueKind.False => "False", _ => ""
    };
    static IEnumerable<KeyValuePair<string, string?>> Flat(JsonElement o) =>
        o.EnumerateObject().Where(p => p.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Null))
         .Select(p => new KeyValuePair<string, string?>(p.Name, Str(p.Value)));

    /// <summary>One file may hold one GCS (json / txt) or many (csv, json list).</summary>
    public static List<Dictionary<string, string>> ParseFile(string name, byte[] data)
    {
        var low = name.ToLowerInvariant();
        var text = Encoding.UTF8.GetString(data).TrimStart('﻿');
        if (low.EndsWith(".json"))
        {
            var j = JsonDocument.Parse(text).RootElement;
            if (j.ValueKind == JsonValueKind.Object && Lookup(Flat(j)).ContainsKey("gcs_no"))
                foreach (var key in new[] { "items", "lines" })
                    if (j.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var head = Flat(j).ToList();
                        return arr.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).Select(r => Lookup(head.Concat(Flat(r)).GroupBy(x => x.Key).Select(g => g.Last()))).ToList();
                    }
            IEnumerable<JsonElement> rows = j.ValueKind == JsonValueKind.Array ? j.EnumerateArray() : [j];
            if (j.ValueKind == JsonValueKind.Object)
                foreach (var key in new[] { "gcs", "items", "rows" })
                    if (j.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array) { rows = arr.EnumerateArray(); break; }
            return rows.Where(r => r.ValueKind == JsonValueKind.Object).Select(r => Lookup(Flat(r))).ToList();
        }
        var firstLine = text.Split('\n')[0];
        if (low.EndsWith(".csv") || low.EndsWith(".txt") && firstLine.Contains(','))
        {
            var lines = Csv(text);
            if (lines.Count == 0) return [];
            var hdr = lines[0];
            return lines.Skip(1).Where(r => r.Any(c => c.Length > 0))
                .Select(r => Lookup(hdr.Select((h, i) => new KeyValuePair<string, string?>(h, i < r.Count ? r[i] : null)))).ToList();
        }
        if (low.EndsWith(".pdf")) throw new InvalidOperationException("PDF gate passes come in a later .NET step - drop the CSV / JSON");
        return [ParseText(text)];
    }

    /// <summary>RFC-4180 CSV (quotes, commas and line breaks inside quotes).</summary>
    public static List<List<string>> Csv(string s)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var f = new StringBuilder(); var q = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (q) { if (ch == '"') { if (i + 1 < s.Length && s[i + 1] == '"') { f.Append('"'); i++; } else q = false; } else f.Append(ch); continue; }
            if (ch == '"') q = true;
            else if (ch == ',') { row.Add(f.ToString()); f.Clear(); }
            else if (ch == '\n') { row.Add(f.ToString().TrimEnd('\r')); f.Clear(); rows.Add(row); row = []; }
            else f.Append(ch);
        }
        if (f.Length > 0 || row.Count > 0) { row.Add(f.ToString().TrimEnd('\r')); rows.Add(row); }
        return rows;
    }

    // ------------------------------------------------------------------ values
    public static int? Int(string? v) => double.TryParse((v ?? "").Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && v != "" ? (int)Math.Truncate(d) : null;
    public static double? Dbl(string? v) => double.TryParse((v ?? "").Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && v != "" ? d : null;

    static readonly string[] DateFmts = ["yyyy-MM-dd", "d-M-yyyy", "d/M/yyyy", "d-MMM-yyyy", "d.M.yyyy", "d/M/yy", "d-MMM-yy", "d-M-yy", "d.M.yy",
                                         "yyyy/M/d", "d MMM yyyy", "d MMM yy", "d-MMMM-yyyy", "d MMMM yyyy", "yyyyMMdd", "M/d/yyyy"];

    /// <summary>Any ERP date layout: 09/10/2026, 21-OCT-26, 2026-10-21T11:03:52, 20261021, Excel day number ... day first.</summary>
    public static DateTime? Date(string? v)
    {
        var t = (v ?? "").Trim();
        if (t.Length == 0 || t is "-" or "NA" or "N/A" or "0") return null;
        if (Regex.IsMatch(t, @"^\d{5}(\.\d+)?$"))
        {
            var n = double.Parse(t, CultureInfo.InvariantCulture);
            return n is > 20000 and < 80000 ? new DateTime(1899, 12, 30).AddDays((int)n) : null;
        }
        var d = Regex.Split(t, @"[T ](?=\d{1,2}:\d{2})")[0].Trim();
        var ti = CultureInfo.InvariantCulture;   // Sep (not en-GB "Sept"), month names in any case
        foreach (var f in DateFmts)
            if (DateTime.TryParseExact(d, f, ti, DateTimeStyles.AllowWhiteSpaces, out var x))
            {
                if (f.Contains("yy") && !f.Contains("yyyy") && x.Year < 1900) continue;
                if (f.Contains("yyyy") && Regex.Match(d, @"\d+").Success && !Regex.IsMatch(d, @"\d{4}")) continue;   // "09/10/26" never year 26
                if (x.Year >= 1900) return x;
            }
        return null;
    }

    public static (int h, int m, int s)? Time(string? v)
    {
        var t = (v ?? "").Trim().Split(' ')[^1];
        var p = t.Split(':');
        if (p.Length < 2 || !p.All(x => int.TryParse(x, out _))) return null;
        return (int.Parse(p[0]), int.Parse(p[1]), p.Length > 2 ? int.Parse(p[2]) : 0);
    }

    /// <summary>Cancelled in the ERP: a real cancel date (2000 on) or STATUS exactly CANCEL / CANCELED / CANCELLED.</summary>
    public static bool IsCancelled(Dictionary<string, string> f)
    {
        if (f.TryGetValue("cancelled_date", out var cd) && Date(cd) is { Year: >= 2000 }) return true;
        return Regex.IsMatch((f.GetValueOrDefault("status") ?? "").ToUpperInvariant(), @"^\s*CANCEL(L?ED)?\s*$");
    }

    public static int? LineQty(Dictionary<string, string> r)
    {
        var q = Int(r.GetValueOrDefault("part_qty"));
        if (q is null && Int(r.GetValueOrDefault("cases")) is int c and not 0 && Int(r.GetValueOrDefault("qty_per_case")) is int p and not 0) q = c * p;
        return q;
    }

    /// <summary>Rows -> (header, invoice lines) per GCS; header = first non-empty value of each field.</summary>
    public static List<(Dictionary<string, string> Head, List<Dictionary<string, string>> Items)> GroupRows(List<Dictionary<string, string>> rows)
    {
        var outp = new List<(Dictionary<string, string>, List<Dictionary<string, string>>)>(); var idx = new Dictionary<string, int>();
        foreach (var r in rows)
        {
            var g = (r.GetValueOrDefault("gcs_no") ?? "").Trim().ToUpperInvariant();
            if (g.Length == 0) continue;
            if (!idx.TryGetValue(g, out var i)) { idx[g] = i = outp.Count; outp.Add((new Dictionary<string, string>(r), new())); }
            var (head, items) = outp[i];
            foreach (var (k, v) in r) head.TryAdd(k, v);
            if (new[] { "invoice_no", "part_no", "part_qty" }.Any(k => !string.IsNullOrEmpty(r.GetValueOrDefault(k)))) items.Add(r);
        }
        return outp;
    }

    /// <summary>'F.2948.P10266528972' -> ('P10266528972', 'F.2948').</summary>
    public static (string Lpn, string? PalletRef) LpnParts(string? label)
    {
        var s = (label ?? "").Trim().ToUpperInvariant();
        var i = s.LastIndexOf('.');
        if (i < 0) return (s[..Math.Min(40, s.Length)], null);
        var tail = s[(i + 1)..]; var head = s[..i];
        return (tail[..Math.Min(40, tail.Length)], head.Length == 0 ? null : head[..Math.Min(30, head.Length)]);
    }

    public record Line(Dictionary<string, string> Row, int? Qty, int? Cases, int? QtyPerCase, double? Amount, int? Pallets);

    /// <summary>One gate-pass line per invoice + item: cases, qty, amount added up; qty per case kept when the same on every row.</summary>
    public static List<Line> MergeLines(List<Dictionary<string, string>> rows, Dictionary<string, string> head)
    {
        var outp = new List<(Dictionary<string, string> R, int? Q, double? C, HashSet<int?> Qpc, double? A, double? P)>();
        var idx = new Dictionary<string, int>();
        foreach (var r in rows)
        {
            var k = string.Join("\u0001", new[] { "invoice_no", "invoice_date", "so_number", "part_no", "cust_part", "pallet_type" }
                .Select(x => r.GetValueOrDefault(x) is { Length: > 0 } v ? v : head.GetValueOrDefault(x) ?? ""));
            if (!idx.TryGetValue(k, out var i))
            {
                idx[k] = outp.Count;
                outp.Add((r, LineQty(r), Dbl(r.GetValueOrDefault("cases")), [Int(r.GetValueOrDefault("qty_per_case"))], Dbl(r.GetValueOrDefault("amount")), Dbl(r.GetValueOrDefault("pallets"))));
                continue;
            }
            var m = outp[i];
            double? Add(double? a, string f) => Dbl(r.GetValueOrDefault(f)) is double v ? (a ?? 0) + v : a;
            var q = LineQty(r);
            m.Qpc.Add(Int(r.GetValueOrDefault("qty_per_case")));
            outp[i] = (m.R, q is null ? m.Q : (m.Q ?? 0) + q, Add(m.C, "cases"), m.Qpc, Add(m.A, "amount"), Add(m.P, "pallets"));
        }
        return outp.Select(m => new Line(m.R, m.Q, m.C is null ? null : (int)m.C, m.Qpc.Count == 1 ? m.Qpc.First() : null, m.A, m.P is null ? null : (int)m.P)).ToList();
    }
}
