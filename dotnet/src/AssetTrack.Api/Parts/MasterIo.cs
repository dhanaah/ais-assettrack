using System.Globalization;
using System.Reflection;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Parts;

/// <summary>Master data in Excel - same as masterio.py: template with two SAMPLE rows and a "How to fill" sheet, current data download,
/// upload (insert / update row by row: a bad row is reported and never spoils the others), delete (a record already used becomes
/// inactive / DISCONTINUED so history stays). Masters: plants, customers, transporters, pallet types, pallets. Developed by RYZ Systems</summary>
public class MasterIo(AppDb db, AuthService auth)
{
    public record Col(string Head, string Field, string Type, bool Req, object S1, object S2);
    public record Spec(string Title, string[] Key, Col[] Cols);

    public static readonly Dictionary<string, Spec> Specs = new()
    {
        ["plants"] = new("Plants", ["code"], [
            new("Code", "code", "str", true, "SAMPLE-A", "SAMPLE-B"), new("Name", "name", "str", true, "AIS Chennai", "AIS Pune (Varale)"),
            new("City", "city", "str", false, "Chennai", "Pune"), new("State", "state", "str", false, "Tamil Nadu", "Maharashtra"),
            new("GSTIN", "gstin", "str", false, "33AAACA0000A1Z1", "27AAACA0000A1Z1"),
            new("Address", "address", "str", false, "Plot F 76-81, Sipcot, Irungattukottai", "Gat 312, Varale, Talegaon"),
            new("Pallet Prefix", "pallet_prefix", "str", false, "CHN", "PUN"),
            new("Tag From", "tag_from", "int", false, 10001, 20001), new("Tag To", "tag_to", "int", false, 19999, 29999),
            new("Challan Source (APP/ORACLE)", "challan_source", "str", false, "APP", "ORACLE"),
            new("App Challan Series", "app_challan_series", "str", false, "CHN/", ""), new("Hold Days", "holding_days_default", "int", false, 30, 30),
            new("WMS Stale After (h)", "wms_stale_hours", "int", false, 4, 4), new("EBS Org Id", "ebs_org_id", "str", false, "", ""),
            new("Plant Name in GCS File", "gcs_plant_name", "str", false, "Chennai", "Pune"), new("GCS FTP Folder", "gcs_folder", "str", false, "/GCS/CHN", "/GCS/PUN"),
            new("GCS Printer", "gcs_printer", "str", false, "\\\\PRINTSRV\\FGWH-LASER", ""),
            new("GCS Print Mode (OFF/WINDOWS/RAW9100)", "gcs_print_mode", "str", false, "WINDOWS", "OFF"),
            new("GCS Copies", "gcs_copies", "int", false, 1, 1), new("Challan Copies (1-3)", "challan_copies", "int", false, 3, 3),
            new("Default Pallet HSN", "pallet_hsn", "str", false, "7326", "7326"), new("Active (Y/N)", "active", "bool", false, "Y", "Y")]),
        ["customers"] = new("Customers", ["code", "plant_code"], [
            new("Code", "code", "str", true, "SAMPLE-WEBASTO", "SAMPLE-NISSAN"),
            new("Name (as on GCS)", "name", "str", true, "WEBASTO ROOFSYSTEMS INDIA PRIVATE LIMITED", "RENAULT NISSAN AUTOMOTIVE INDIA PVT. LTD."),
            new("Plant", "plant_code", "str", true, "CHN", "CHN"), new("Type (OEM/OES/AFM)", "ctype", "str", false, "OEM", "OEM"),
            new("Ship To", "ship_to", "str", false, "Plot 12, SIPCOT", "Oragadam"), new("City", "city", "str", false, "Kancheepuram", "Oragadam"),
            new("State", "state", "str", false, "Tamil Nadu", "Tamil Nadu"), new("GSTIN", "gstin", "str", false, "33AAACW0000A1Z1", ""),
            new("Email To", "email_to", "str", false, "stores@customer.com", ""), new("Email CC", "email_cc", "str", false, "", ""),
            new("Contact Name", "contact_name", "str", false, "Mr. Kumar", ""), new("Contact Mobile", "contact_mobile", "str", false, "9840000000", ""),
            new("Hold Days", "holding_limit_days", "int", false, 30, 45), new("Remind Every (days)", "reminder_every_days", "int", false, 7, 7),
            new("Escalate After (days)", "escalation_days", "int", false, 45, 60), new("Chargeable (Y/N)", "chargeable", "bool", false, "Y", "N"),
            new("Return Mode (A/B)", "return_mode", "str", false, "B", "B"), new("Active (Y/N)", "active", "bool", false, "Y", "Y")]),
        ["transporters"] = new("Transporters", ["code"], [
            new("Code", "code", "str", true, "SAMPLE-ARC", "SAMPLE-SRT"), new("Name", "name", "str", true, "ARC ENTERPRISES", "SRI RAGAVENDRA TRANSPORT"),
            new("GSTIN", "gstin", "str", false, "", ""), new("Contact Name", "contact_name", "str", false, "Mr. Raj", ""),
            new("Contact Mobile", "contact_mobile", "str", false, "9840000001", ""), new("Email", "email", "str", false, "", ""),
            new("Plants (; separated)", "plant_codes", "str", false, "CHN;PUN", "CHN"),
            new("Vehicles (; separated)", "vehicles", "str", false, "TN87D2115;TN31CE4390", "TN87B1498"), new("Active (Y/N)", "active", "bool", false, "Y", "Y")]),
        ["pallet-types"] = new("Pallet types", ["code"], [
            new("Code", "code", "str", true, "SAMPLE-F", "SAMPLE-NF"), new("Description", "description", "str", false, "Steel returnable rack", "Steel rack (non-folding)"),
            new("HSN", "hsn", "str", false, "7326", "7326"), new("Value per Pallet (Rs)", "value", "float", false, 8500, 6200),
            new("Length (mm)", "length_mm", "int", false, 1600, 1500), new("Width (mm)", "width_mm", "int", false, 1150, 1100),
            new("Height (mm)", "height_mm", "int", false, 1300, 1250), new("Weight (kg)", "weight_kg", "float", false, 140, 110),
            new("Colour", "colour", "str", false, "Blue", "Grey"), new("Material", "material", "str", false, "MS steel", "MS steel"),
            new("Active (Y/N)", "active", "bool", false, "Y", "Y")]),
        ["pallets"] = new("Pallets", ["pallet_no"], [
            new("Pallet No (QR id)", "pallet_no", "str", true, "SAMPLE-AIS-CHN-F-02948-0010001", "SAMPLE-AIS-CHN-NF-07944-0010003"),
            new("Home Plant", "home_plant", "str", true, "CHN", "CHN"), new("Pallet Type", "pallet_type", "str", false, "F", "NF"),
            new("Size", "size", "str", false, "1600x1150x1300", "1500x1100x1250"), new("Tare (kg)", "tare_kg", "float", false, 140, 110),
            new("Purchase Date (dd-mmm-yy)", "purchase_date", "date", false, "01-Apr-26", "15-May-26"), new("Notes", "notes", "str", false, "", "")]),
    };
    static readonly Dictionary<string, object[]> Choices = new() { ["challan_source"] = ["APP", "ORACLE"], ["gcs_print_mode"] = ["OFF", "WINDOWS", "RAW9100"], ["challan_copies"] = [1, 2, 3] };
    static readonly string[] Upper = ["code", "plant_code", "home_plant", "pallet_type", "challan_source", "gcs_print_mode"];

    public static Spec SpecOf(string kind) => Specs.GetValueOrDefault(kind) ?? throw new ApiError(404, $"Unknown master '{kind}' - use one of {string.Join(", ", Specs.Keys)}");
    public static void Allow(Principal p, string kind)
    {
        if (p.Has("GLOBAL_MASTERS") || kind == "transporters" && p.Has("TRANSPORTER_MASTER")) return;
        throw new ApiError(403, "Missing permission: " + (kind == "transporters" ? "TRANSPORTER_MASTER" : "GLOBAL_MASTERS"));
    }
    static string? PlantUser(Principal p) => p.Has("GLOBAL_MASTERS") ? null : p.Plant;
    static string Pascal(string f) => string.Concat(f.Split('_').Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    static PropertyInfo? Prop(object o, string f) => o.GetType().GetProperty(Pascal(f));
    static object? Get(object o, string f) => Prop(o, f)?.GetValue(o);

    static object? Conv(object? v, string type)
    {
        if (v is null || v is string s0 && s0.Trim() is "" or "-") return null;
        var s = Convert.ToString(v, CultureInfo.InvariantCulture)!.Trim();
        switch (type)
        {
            case "str": return v is double d && d == Math.Floor(d) ? ((long)d).ToString() : s;
            case "int": return (int)double.Parse(s.Replace(",", ""), CultureInfo.InvariantCulture);
            case "float": return double.Parse(s.Replace(",", ""), CultureInfo.InvariantCulture);
            case "bool": return s.ToUpperInvariant() is "Y" or "YES" or "TRUE" or "1" or "ACTIVE";
            case "date":
                if (v is DateTime dt) return dt;
                foreach (var f in new[] { "dd-MMM-yy", "dd-MMM-yyyy", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "dd-MM-yy" })
                    if (DateTime.TryParseExact(s, f, CultureInfo.InvariantCulture, DateTimeStyles.None, out var r)) return r;
                throw new FormatException($"date '{s}' - use dd-mmm-yy, e.g. 05-Oct-26");
        }
        return v;
    }

    static void Set(object o, string f, object? v)
    {
        var pi = Prop(o, f); if (pi is null || !pi.CanWrite) return;
        var t = Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType;
        pi.SetValue(o, v is null ? null : t == typeof(string) ? Convert.ToString(v, CultureInfo.InvariantCulture) : Convert.ChangeType(v, t, CultureInfo.InvariantCulture));
    }

    IQueryable<object> Query(string kind) => kind switch
    {
        "plants" => db.Plants, "customers" => db.Customers, "transporters" => db.Transporters, "pallet-types" => db.PalletTypes, "pallets" => db.Pallets,
        _ => throw new ApiError(404, "Unknown master"),
    };

    public static byte[] Xlsx(string kind, List<object?[]> rows, bool sample)
    {
        var sp = SpecOf(kind);
        using var wb = new XLWorkbook(); var ws = wb.AddWorksheet(sp.Title.Length > 31 ? sp.Title[..31] : sp.Title);
        for (var c = 0; c < sp.Cols.Length; c++)
        {
            var col = sp.Cols[c]; var cell = ws.Cell(1, c + 1); cell.Value = col.Head + (col.Req ? " *" : "");
            cell.Style.Font.Bold = true; cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml(col.Req ? "#C8102E" : "#1E3A8A");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center; cell.Style.Alignment.WrapText = true;
            ws.Column(c + 1).Width = Math.Max(12, Math.Min(42, col.Head.Length + 4));
        }
        ws.Row(1).Height = 30; ws.SheetView.FreezeRows(1);
        var data = sample ? [sp.Cols.Select(c => (object?)c.S1).ToArray(), sp.Cols.Select(c => (object?)c.S2).ToArray()] : rows;
        for (var r = 0; r < data.Count; r++)
            for (var c = 0; c < data[r].Length; c++)
            {
                var cell = ws.Cell(r + 2, c + 1); var v = data[r][c];
                switch (v)
                {
                    case null: break;
                    case DateTime d: cell.Value = d; cell.Style.DateFormat.Format = "dd-mmm-yy"; break;
                    case int or long or double or decimal: cell.Value = Convert.ToDouble(v, CultureInfo.InvariantCulture); break;
                    default: cell.SetValue(v.ToString()); break;         // text stays text - "=..." is never a formula
                }
                if (sample) { cell.Style.Font.Italic = true; cell.Style.Font.FontColor = XLColor.FromHtml("#64748B"); }
            }
        if (sample)
        {
            var hl = wb.AddWorksheet("How to fill");
            var lines = new List<string> { $"{sp.Title} - upload template (AIS AssetTrack)", "",
                "1. Keep the first row (headings) exactly as it is. Red headings (*) are required.",
                "2. The grey rows are SAMPLES (code starts with SAMPLE) - they are skipped on upload. Replace them with your data.",
                "3. One row per record. A row whose code already exists UPDATES that record; a new code ADDS a record.",
                "4. Dates: dd-mmm-yy (e.g. 05-Oct-26). Y/N columns: Y or N. Lists: separate with ;",
                $"5. Upload: web > Masters > {sp.Title} > Upload. Errors are listed by row number; other rows are saved.", "" };
            lines.AddRange(sp.Cols.Select(c => $"{c.Head}{(c.Req ? " (required)" : "")}: example {c.S1}"));
            lines.Add(""); lines.Add("Developed by RYZ Systems");
            for (var i = 0; i < lines.Count; i++) { hl.Cell(i + 1, 1).SetValue(lines[i]); if (i == 0) hl.Cell(1, 1).Style.Font.Bold = true; }
            hl.Column(1).Width = 120;
        }
        using var ms = new MemoryStream(); wb.SaveAs(ms); return ms.ToArray();
    }

    public async Task<byte[]> Current(string kind, Principal p)
    {
        Allow(p, kind); var sp = SpecOf(kind);
        var list = await Query(kind).ToListAsync();
        if (kind == "transporters" && PlantUser(p) is { } pu) list = list.Where(o => ((Transporter)o).PlantCodes?.Contains(pu) == true).ToList();
        if (p.Plant != null && kind == "customers") list = list.Where(o => ((Customer)o).PlantCode == p.Plant).ToList();
        return Xlsx(kind, list.Select(o => sp.Cols.Select(c => c.Type == "bool" ? (Get(o, c.Field) is true ? "Y" : "N") : Get(o, c.Field)).ToArray()).ToList(), false);
    }

    static List<Dictionary<string, object?>> Read(string name, byte[] data)
    {
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) return Wms.Read(name, data);
        XLWorkbook wb;
        try { wb = new XLWorkbook(new MemoryStream(data)); } catch { throw new ApiError(400, "Not a valid .xlsx file - download the template, fill it and upload that file"); }
        using (wb)
        {
            var ws = wb.Worksheets.First(); var last = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
            var hdr = Enumerable.Range(1, last).Select(c => ws.Cell(1, c).GetString().Replace("*", "").Trim()).ToList();
            var o = new List<Dictionary<string, object?>>();
            for (var r = 2; r <= (ws.LastRowUsed()?.RowNumber() ?? 1); r++)
            {
                var vals = Enumerable.Range(1, last).Select(c =>
                {
                    var cell = ws.Cell(r, c);
                    return cell.IsEmpty() ? null : cell.DataType == XLDataType.DateTime ? cell.GetDateTime() : cell.DataType == XLDataType.Number ? cell.GetDouble() : (object?)cell.GetString();
                }).ToList();
                if (vals.Any(v => v is not null && v.ToString() != "")) o.Add(hdr.Select((h, i) => (h, v: vals[i])).GroupBy(x => x.h).ToDictionary(g => g.Key, g => g.First().v));
                else o.Add(null!);              // keeps the row number right; skipped below
            }
            return o;
        }
    }

    public async Task<Dictionary<string, object?>> Upload(string kind, string fileName, byte[] data, Principal p, HttpContext ctx)
    {
        Allow(p, kind); var sp = SpecOf(kind);
        var rows = Read(fileName, data);
        var hmap = sp.Cols.ToDictionary(c => c.Head.ToLowerInvariant());
        int ins = 0, upd = 0, skip = 0; var errors = new List<string>();
        for (var i = 0; i < rows.Count; i++)
        {
            var raw = rows[i]; var n = i + 2; if (raw is null) continue;
            try
            {
                var rec = new Dictionary<string, object?>();
                foreach (var (h, v) in raw)
                {
                    if (!hmap.TryGetValue((h ?? "").Replace("*", "").Trim().ToLowerInvariant(), out var col)) continue;
                    try { rec[col.Field] = Conv(v, col.Type); }
                    catch (FormatException fe) { throw new InvalidOperationException(col.Type == "date" ? $"{col.Head}: {fe.Message}" : $"{col.Head}: '{v}' is not a {(col.Type is "int" or "float" ? "number" : "valid value")}"); }
                }
                if (sp.Key.Any(k => (rec.GetValueOrDefault(k)?.ToString() ?? "").ToUpperInvariant().StartsWith("SAMPLE"))) { skip++; continue; }
                var miss = sp.Cols.Where(c => c.Req && rec.GetValueOrDefault(c.Field) is null or "").Select(c => c.Head).ToList();
                if (miss.Count > 0) throw new InvalidOperationException("missing " + string.Join(", ", miss));
                foreach (var k in Upper) if (rec.GetValueOrDefault(k) is string sv) rec[k] = sv.ToUpperInvariant();
                foreach (var (k, ok) in Choices)
                    if (rec.GetValueOrDefault(k) is { } cv && !ok.Any(o => o.ToString() == cv.ToString()))
                        throw new InvalidOperationException($"{sp.Cols.FirstOrDefault(c => c.Field == k)?.Head ?? k}: '{cv}' - use {string.Join(" / ", ok)}");
                if (p.Plant != null && rec.GetValueOrDefault("plant_code") is string rp && rp != p.Plant) throw new InvalidOperationException($"plant {rp} - you can only load {p.Plant}");
                foreach (var f in new[] { "plant_code", "home_plant" })
                    if (rec.GetValueOrDefault(f) is string pc && await db.Plants.FindAsync(pc) is null && !(kind == "plants")) throw new InvalidOperationException($"plant {pc} not in the Plant master");
                object? obj = kind switch
                {
                    "plants" => (object?)await db.Plants.FindAsync((string)rec["code"]!),
                    "customers" => await db.Customers.FirstOrDefaultAsync(c => c.Code == (string)rec["code"]! && c.PlantCode == (string)rec["plant_code"]!),
                    "transporters" => await db.Transporters.FindAsync((string)rec["code"]!),
                    "pallet-types" => await db.PalletTypes.FindAsync((string)rec["code"]!),
                    _ => await db.Pallets.FindAsync((string)rec["pallet_no"]!),
                };
                if (kind == "transporters" && PlantUser(p) is { } own)     // plant user: own plant always on it, other plants kept
                {
                    var keep = (((Transporter?)obj)?.PlantCodes ?? "").Split(';').Where(x => x.Length > 0 && x != own);
                    rec["plant_codes"] = string.Join(";", keep.Append(own).Distinct());
                }
                var isNew = obj is null;
                if (isNew)
                {
                    obj = kind switch { "plants" => new Plant(), "customers" => new Customer(), "transporters" => new Transporter(), "pallet-types" => new PalletType(), _ => new Pallet() };
                    foreach (var k in sp.Key) Set(obj, k, rec[k]);
                    if (obj is Pallet np) (np.Status, np.LocationPlant) = ("AVAILABLE", (string?)rec.GetValueOrDefault("home_plant"));
                    if (obj is Plant pn) db.Plants.Add(pn); else if (obj is Customer cn) db.Customers.Add(cn); else if (obj is Transporter tn) db.Transporters.Add(tn);
                    else if (obj is PalletType ptn) db.PalletTypes.Add(ptn); else db.Pallets.Add((Pallet)obj);
                }
                if (Get(obj!, "from_bench") is true)       // Bench-owned columns of a Bench record are ignored
                    foreach (var f in kind == "plants" ? Perms.LockedPlant : kind == "customers" ? Perms.LockedCustomer : [])
                        rec.Remove(string.Concat(f.Select((ch, j) => j > 0 && char.IsUpper(ch) ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString())));
                foreach (var (k, v) in rec) if (!sp.Key.Contains(k) && v is not null) Set(obj!, k, v);     // blank cell = keep the stored value
                await db.SaveChangesAsync();
                if (isNew) ins++; else upd++;
            }
            catch (Exception e) when (e is InvalidOperationException or ApiError or DbUpdateException or FormatException or InvalidCastException or OverflowException)
            {
                foreach (var en in db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified).ToList())
                    if (en.State == EntityState.Added) en.State = EntityState.Detached; else en.Reload();
                var m = (e is DbUpdateException ? e.InnerException?.Message ?? e.Message : e.Message).Split('\n')[0];
                errors.Add($"row {n}: {(m.Length > 160 ? m[..160] : m)}");
            }
        }
        auth.Audit(p, "MASTER_UPLOAD", kind, fileName, ctx, p.Plant, newValue: new { inserted = ins, updated = upd, skipped = skip, errors = errors.Count });
        await db.SaveChangesAsync();
        return new() { ["inserted"] = ins, ["updated"] = upd, ["skipped"] = skip, ["errors"] = errors };
    }

    async Task<string?> Used(string kind, object o) => kind switch
    {
        "plants" when o is Plant pl => await db.PickLists.AnyAsync(x => x.PlantCode == pl.Code) || await db.Pallets.AnyAsync(x => x.HomePlant == pl.Code) ? "has pallets / pick lists" : null,
        "customers" when o is Customer c => await db.PickLists.AnyAsync(x => x.PlantCode == c.PlantCode && x.CustomerCode == c.Code) ? "has pick lists / gate passes" : null,
        "transporters" when o is Transporter t => await db.PickLists.AnyAsync(x => x.TransporterCode == t.Code) ? "has pick lists / gate passes" : null,
        "pallet-types" when o is PalletType pt => await db.Pallets.AnyAsync(x => x.PalletType == pt.Code) ? "pallets of this type exist" : null,
        "pallets" when o is Pallet pa => await db.PickListLines.AnyAsync(x => x.PalletNo == pa.PalletNo) || await db.ReturnSlipLines.AnyAsync(x => x.PalletNo == pa.PalletNo) ? "was dispatched / returned" : null,
        _ => null,
    };

    public async Task<object> Delete(string kind, string key, string? plant, Principal p, HttpContext ctx)
    {
        Allow(p, kind); var sp = SpecOf(kind);
        object? obj = kind switch
        {
            "customers" => int.TryParse(key, out var id) ? (object?)await db.Customers.FindAsync(id)
                : await db.Customers.FirstOrDefaultAsync(c => c.Code == key.ToUpperInvariant() && c.PlantCode == (plant ?? p.Plant ?? "").ToUpperInvariant()),
            "plants" => (object?)await db.Plants.FindAsync(key.ToUpperInvariant()), "transporters" => await db.Transporters.FindAsync(key.ToUpperInvariant()),
            "pallet-types" => await db.PalletTypes.FindAsync(key.ToUpperInvariant()), _ => await db.Pallets.FindAsync(key),
        } ?? throw new ApiError(404, "Not found");
        if (kind is "plants" or "customers" && Get(obj, "from_bench") is true) throw new ApiError(409, "Maintained in the Dispatch Planning Bench - remove / retire it there");
        if (obj is Customer oc && p.Plant != null && oc.PlantCode != p.Plant) throw new ApiError(403, "Other plant's record");
        if (obj is Transporter tr && PlantUser(p) is { } own)
        {
            var pls = (tr.PlantCodes ?? "").Split(';').Where(x => x.Length > 0).ToList();
            if (!pls.Contains(own)) throw new ApiError(403, "Transporter not used by your plant");
            if (pls.Count > 1)                  // shared with other plants: only removed from this plant
            {
                tr.PlantCodes = string.Join(";", pls.Where(x => x != own));
                auth.Audit(p, "MASTER_DELETE", kind, key, ctx, own, newValue: new { removed_plant = own }); await db.SaveChangesAsync();
                return new { message = $"Transporter {tr.Code} removed from {own} (other plants still use it)" };
            }
        }
        var why = await Used(kind, obj); var label = (Get(obj, "code") ?? Get(obj, "pallet_no") ?? key).ToString();
        string res, action;
        if (why != null)
        {
            if (obj is Pallet pa)
            {
                if (pa.Status is "ALLOCATED" or "AT_CUSTOMER" or "IN_RETURN") throw new ApiError(400, $"Pallet {label} is {pa.Status} - cannot be removed now");
                (pa.Status, pa.DiscontinuedAt) = ("DISCONTINUED", DateTime.UtcNow); res = $"Pallet {label} {why} - marked DISCONTINUED (history kept)";
            }
            else { Set(obj, "active", false); res = $"{sp.Title[..^1]} {label} {why} - set INACTIVE (history kept)"; }
            action = "deactivated";
        }
        else
        {
            if (obj is Pallet pa2) db.PalletHistory.RemoveRange(await db.PalletHistory.Where(h => h.PalletNo == pa2.PalletNo).ToListAsync());
            db.Remove(obj); res = $"{sp.Title[..^1]} {label} deleted"; action = "deleted";
        }
        auth.Audit(p, "MASTER_DELETE", kind, label, ctx, p.Plant, newValue: new { result = action });
        await db.SaveChangesAsync();
        return new { result = action, message = res };
    }
}
