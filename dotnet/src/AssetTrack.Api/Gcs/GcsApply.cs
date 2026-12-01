using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;
using static AssetTrack.Api.Gcs.GcsReader;

namespace AssetTrack.Api.Gcs;

/// <summary>apply_gcs(): one GCS -> its loading sheet (GCS-&lt;plant&gt;-&lt;no&gt;) with invoice lines and expected part cards.
/// Same rules as gcs.py. Bench trip linking and part-card reservation come in the next .NET step. Developed by RYZ Systems</summary>
public class GcsApply(AppDb db, ILogger<GcsApply> log, PdiMatch match)
{
    static readonly HashSet<string> Stop = ["PVT", "PRIVATE", "LTD", "LIMITED", "INDIA", "THE", "CO", "AND", "&", "OF", "INC", "LLP", "P", "M", "S",
        "ENTERPRISES", "ENTERPRISE", "TRANSPORT", "TRANSPORTS", "LOGISTICS", "CARRIERS", "ROADWAYS", "ROADLINES", "TRAVELS", "MOVERS"];
    static readonly Regex RefRe = new(@"^([A-Z0-9]*?[A-Z])[.\- ]?0*(\d+)$");
    public static readonly Regex PalletIdRe = new(@"^AIS-([A-Z0-9]{2,6})-([A-Z0-9]{1,8})-(\d{3,8})-(\d{4,10})$");

    static string? Cut(string? v, int n) => string.IsNullOrEmpty(v) ? null : v.Length > n ? v[..n] : v;
    static string? G(Dictionary<string, string> f, string k) => f.TryGetValue(k, out var v) && v.Length > 0 ? v : null;

    public static async Task<string> ShortCode(string name, Func<string, Task<bool>> taken)
    {
        var words = Regex.Replace(name.ToUpperInvariant(), "[^A-Z0-9 ]+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stop.Contains(w)).ToList();
        if (words.Count == 0) words = ["CUST"];
        var b = words[0][..Math.Min(12, words[0].Length)];
        if (b.Length < 5 && words.Count > 1 && words[0].Length < 4) { b = b + words[1]; b = b[..Math.Min(12, b.Length)]; }
        var code = b; var n = 2;
        while (await taken(code)) { code = $"{b[..Math.Min(10, b.Length)]}{n}"; n++; }
        return code;
    }

    async Task<string?> PlantByGcsName(string? v)
    {
        var s = (v ?? "").Trim(); if (s.Length == 0) return null;
        var u = s.ToUpperInvariant();
        var x = await db.Plants.FirstOrDefaultAsync(p => p.GcsPlantName != null && p.GcsPlantName.ToUpper() == u)
                ?? await db.Plants.FindAsync(u) ?? await db.Plants.FirstOrDefaultAsync(p => p.Name.ToUpper() == u);
        return x?.Code;
    }

    async Task<string> CustomerOf(string plant, Dictionary<string, string> f)
    {
        if (G(f, "customer_code") is { } cc) return Cut(cc.Trim(), 20)!;
        var name = (G(f, "customer_name") ?? "").Trim();
        if (name.Length > 0)
        {
            var u = name.ToUpperInvariant();
            var c = await db.Customers.FirstOrDefaultAsync(x => x.PlantCode == plant && x.Name.ToUpper() == u);
            if (c != null) return c.Code;
        }
        var shortN = (G(f, "remarks") ?? "").Trim().ToUpperInvariant();
        if (name.Length == 0)
            return shortN.Length is > 0 and <= 20 && await db.Customers.AnyAsync(x => x.PlantCode == plant && x.Code == shortN) ? shortN : Cut(shortN.Length > 0 ? shortN : "?", 20)!;
        Func<string, Task<bool>> taken = code => db.Customers.AnyAsync(x => x.PlantCode == plant && x.Code == code)
            .ContinueWith(t => t.Result || db.Customers.Local.Any(x => x.PlantCode == plant && x.Code == code));
        var code = shortN.Length > 0 && Regex.IsMatch(shortN, "^[A-Z0-9]{3,12}$") && name.ToUpperInvariant().Contains(shortN) && !await taken(shortN)
            ? shortN : await ShortCode(name, taken);
        var st = (G(f, "sales_type") ?? "").ToUpperInvariant();
        db.Customers.Add(new Customer { Code = code, Name = Cut(name, 120)!, PlantCode = plant, City = Cut(G(f, "customer_location"), 60),
            Ctype = st is "OEM" or "OES" or "AFM" ? st : null, Active = true, Notes = Cut($"Created automatically from GCS {G(f, "gcs_no")} - check details", 250) });
        log.LogInformation("customer {Code} created from GCS {Gcs}", code, G(f, "gcs_no"));
        return code;
    }

    async Task<string?> TransporterOf(string plant, Dictionary<string, string> f)
    {
        var name = (G(f, "transporter") ?? "").Trim(); if (name.Length == 0) return null;
        var u = name.ToUpperInvariant();
        var t = await db.Transporters.FirstOrDefaultAsync(x => x.Name.ToUpper() == u) ?? await db.Transporters.FindAsync(Cut(u, 20))
                ?? db.Transporters.Local.FirstOrDefault(x => x.Name.ToUpperInvariant() == u);
        if (t is null)
        {
            var code = await ShortCode(name, async c => await db.Transporters.FindAsync(c) != null);
            t = new Transporter { Code = code, Name = Cut(name, 120)!, Active = true, Notes = Cut($"Created automatically from GCS {G(f, "gcs_no")}", 250) };
            db.Transporters.Add(t);
        }
        var pls = (t.PlantCodes ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!pls.Contains(plant)) t.PlantCodes = Cut(string.Join(";", pls.Append(plant)), 200);
        var veh = (G(f, "vehicle_no") ?? "").ToUpperInvariant().Replace(" ", "");
        var vs = (t.Vehicles ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (veh.Length > 0 && !vs.Contains(veh)) { var all = string.Join(";", vs.Append(veh)); t.Vehicles = (all.Length > 500 ? all[^500..] : all).TrimStart(';'); }
        return t.Code;
    }

    /// <summary>'F.2948' -> pallet AIS-xxx-F-02948-...; pallets of the given plant first.</summary>
    public async Task<string?> PalletFromRef(string? @ref, string plant, Dictionary<string, string?> cache)
    {
        var m = RefRe.Match((@ref ?? "").Trim().ToUpperInvariant()); if (!m.Success) return null;
        var t = m.Groups[1].Value; var n = int.Parse(m.Groups[2].Value); var key = $"{t}|{n}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var cand = await db.Pallets.Where(x => x.PalletNo.StartsWith("AIS-") && x.PalletNo.Contains($"-{t}-") && x.PalletNo.Contains(n.ToString()))
                            .Select(x => new { x.PalletNo, x.HomePlant }).ToListAsync();
        var res = cand.Where(x => PalletIdRe.Match(x.PalletNo) is { Success: true } mm && mm.Groups[2].Value == t && int.Parse(mm.Groups[3].Value) == n)
                      .OrderBy(x => x.HomePlant != plant).ThenBy(x => x.PalletNo).Select(x => x.PalletNo).FirstOrDefault();
        return cache[key] = res;
    }

    static string Sign(string? name, string? login)
    {
        name = (name ?? "").Trim(); login = (login ?? "").Trim();
        if (name.Length == 0 && login.Length == 0) return "";
        return name.Length > 0 && login.Length > 0 && !name.Contains(login, StringComparison.OrdinalIgnoreCase) ? $"{name} ({login})" : name.Length > 0 ? name : login;
    }

    static string Summary(List<string> v) => v.Count == 0 ? "" : Cut(v[0] + (v.Count > 1 ? $" +{v.Count - 1}" : ""), 40)!;

    /// <summary>Returns created / updated / skipped / cancelled, and the loading record.</summary>
    public async Task<(string What, PickList? Pk)> Apply(string plant, Dictionary<string, string> f, string? sourceFile, List<Dictionary<string, string>>? items)
    {
        items ??= new[] { "invoice_no", "part_no", "part_qty" }.Any(k => G(f, k) != null) ? [f] : [];
        var gcs = (G(f, "gcs_no") ?? "").Trim().ToUpperInvariant();
        if (gcs.Length == 0) return ("skipped", null);
        if (await PlantByGcsName(G(f, "plant")) is { } fp && fp != plant) { log.LogInformation("GCS {Gcs}: file says plant {P}", gcs, fp); plant = fp; }
        var digits = Regex.Replace(gcs, "[^A-Z0-9]+", "");
        var no = $"GCS-{plant}-{(digits.Length > 20 ? digits[^20..] : digits)}";
        var pk = await db.PickLists.FindAsync(no) ?? await db.PickLists.FirstOrDefaultAsync(x => x.PlantCode == plant && x.GcsNo == gcs && x.Source == "GCS");
        var cust = await CustomerOf(plant, f);
        var cancelled = IsCancelled(f);
        var tp = await PlantByGcsName(G(f, "to_plant")) ?? (G(f, "to_plant")?.Trim().ToUpperInvariant());
        var dt = tp != null && await db.Plants.FindAsync(tp) != null ? "STOCK_TRANSFER" : "CUSTOMER";
        string what;
        if (pk is null)
        {
            pk = new PickList { PicklistNo = no, PlantCode = plant, CustomerCode = cust, DispatchType = dt, Source = "GCS", ExtRef = gcs, GcsNo = gcs,
                                Qty = 0, PartQty = 0, Status = "OPEN", CreatedBy = "GCS_INBOX", LoadPoint = "VEHICLE" };
            db.PickLists.Add(pk); what = "created";
        }
        else
        {
            if (pk.Status == "CANCELLED" && !cancelled && (pk.Remarks ?? "").StartsWith("GCS CANCELLED in ERP")) { pk.Status = "OPEN"; pk.Remarks = null; }
            var tr = pk.Status == "LINKED" && pk.LinkedPicklist != null ? await db.PickLists.FindAsync(pk.LinkedPicklist) : null;
            if (pk.Status != "OPEN" && tr is not { Status: "OPEN" }) return ("skipped", pk);   // loaded / dispatched: frozen
            what = "updated";
        }
        if (cancelled)
        {
            pk.Status = "CANCELLED";
            pk.Remarks = Cut($"GCS CANCELLED in ERP {G(f, "cancelled_date")} {G(f, "cancelled_remarks")}".Trim(), 250);
            return ("cancelled", pk);
        }
        pk.GcsNo = gcs; if (cust != "?") pk.CustomerCode = cust; pk.ToPlant = tp ?? pk.ToPlant;
        pk.VehicleNo = Cut((G(f, "vehicle_no") ?? pk.VehicleNo ?? "").ToUpperInvariant().Replace(" ", ""), 20);
        pk.CustomerLocation = Cut(G(f, "customer_location") ?? pk.CustomerLocation, 80);
        pk.CustomerName = Cut(G(f, "customer_name") ?? pk.CustomerName, 120);
        pk.DriverMobile = Cut(G(f, "driver_mobile") ?? pk.DriverMobile, 20);
        pk.TransportMode = Cut(G(f, "transport_mode") ?? pk.TransportMode, 15);
        if (G(f, "gp_date") is { } gd && Date(gd) is DateTime d)
        {
            if (Time(G(f, "gp_time")) is var (h, mi, s)) d = d.Date.AddHours(h).AddMinutes(mi).AddSeconds(s);
            pk.GpDate = d;
        }
        pk.TransporterName = Cut(G(f, "transporter") ?? pk.TransporterName, 60);
        pk.GcsRemarks = Cut(G(f, "remarks") ?? pk.GcsRemarks, 120);
        pk.GrLrNo = Cut(G(f, "gr_lr_no") ?? pk.GrLrNo, 40);
        pk.VehicleType = Cut(G(f, "vehicle_type") ?? pk.VehicleType, 30);
        pk.SalesType = Cut(G(f, "sales_type") ?? pk.SalesType, 30);
        pk.EwaybillNo = Cut(G(f, "ewaybill_no") ?? pk.EwaybillNo, 20);
        pk.TransporterCode = await TransporterOf(plant, f) ?? pk.TransporterCode;
        pk.PdiSign = Cut(Sign(G(f, "pdi_sign"), G(f, "pdi_login")), 80) ?? pk.PdiSign;
        pk.SupervisorSign = Cut(Sign(G(f, "supervisor_sign"), G(f, "supervisor_login")), 80) ?? pk.SupervisorSign;

        var lpnRows = items.Where(r => G(r, "lpn_no") != null).ToList();
        if (lpnRows.Count > 0)
        {
            db.GcsLpns.RemoveRange(await db.GcsLpns.Where(x => x.PicklistNo == no).ToListAsync());
            var seen = new HashSet<string>(); var cache = new Dictionary<string, string?>();
            foreach (var r in lpnRows)
            {
                var (lno, pref) = LpnParts(r["lpn_no"]);
                if (!seen.Add(lno)) continue;
                db.GcsLpns.Add(new GcsLpn { PicklistNo = no, LpnNo = lno, LpnLabel = Cut(r["lpn_no"], 60), PalletRef = pref,
                    PalletNo = await PalletFromRef(pref, plant, cache), InvoiceNo = Cut(G(r, "invoice_no"), 40), PartNo = Cut(G(r, "part_no"), 40),
                    Qty = LineQty(r), Subinventory = Cut(G(r, "subinventory"), 20) });
            }
        }
        if (items.Count > 0)
        {
            var lines = MergeLines(items, f);
            db.PickListItems.RemoveRange(await db.PickListItems.Where(x => x.PicklistNo == no).ToListAsync());
            var i = 0;
            foreach (var l in lines)
            {
                var r = l.Row;
                db.PickListItems.Add(new PickListItem { PicklistNo = no, LineNo = ++i, InvoiceNo = Cut(G(r, "invoice_no") ?? G(f, "invoice_no"), 40),
                    InvoiceDate = Date(G(r, "invoice_date") ?? G(f, "invoice_date")), SoNumber = Cut(G(r, "so_number"), 40), PartNo = Cut(G(r, "part_no"), 40),
                    PartDesc = Cut(G(r, "part_desc"), 80), CustPart = Cut(G(r, "cust_part"), 40), Cases = l.Cases, QtyPerCase = l.QtyPerCase,
                    Qty = l.Qty, Pallets = l.Pallets, Amount = l.Amount, PalletType = Cut(G(r, "pallet_type"), 15) });
            }
            var invs = lines.Select(l => G(l.Row, "invoice_no") ?? G(f, "invoice_no")).Where(x => x != null).Select(x => x!).Distinct().ToList();
            var parts = lines.Select(l => G(l.Row, "part_no")).Where(x => x != null).Select(x => x!).Distinct().ToList();
            var sos = lines.Select(l => G(l.Row, "so_number")).Where(x => x != null).Select(x => x!).Distinct().ToList();
            if (invs.Count > 0) pk.InvoiceNo = Summary(invs);
            if (sos.Count > 0) pk.SoNumber = Summary(sos);
            if (parts.Count > 0) pk.PartNo = Summary(parts);
            if (lines.Any(l => l.Qty is > 0)) pk.PartQty = lines.Sum(l => l.Qty ?? 0);
            var hp = lines.Count == 1 ? Int(G(f, "pallets")) : null;
            pk.Qty = lines.Any(l => l.Pallets is > 0) && hp is null ? lines.Sum(l => l.Pallets ?? 0) : hp ?? pk.Qty;
            var refs = db.GcsLpns.Local.Where(x => x.PicklistNo == no && x.PalletRef != null && db.Entry(x).State != EntityState.Deleted).Select(x => x.PalletRef).Distinct().Count();
            if (refs > 0) pk.Qty = refs;
            pk.InvoiceDate = Date(G(lines[0].Row, "invoice_date") ?? G(f, "invoice_date")) ?? pk.InvoiceDate;
            var raw = lines.Select(l => G(l.Row, "invoice_date") ?? G(f, "invoice_date") ?? "").ToHashSet();
            var bad = raw.Where(x => x.Length > 0 && Date(x) is null).Order().ToList();
            if (bad.Count > 0 || raw.SetEquals([""]))
                log.LogWarning("GCS {Gcs}: invoice date {Why}", gcs, bad.Count > 0 ? "not understood: " + string.Join(", ", bad) : "not in the file");
        }
        else pk.Qty = Int(G(f, "pallets")) ?? pk.Qty;
        if (sourceFile != null) pk.Remarks = $"GCS from {sourceFile}";
        pk.UpdatedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync();
            if (pk.Status == "LINKED" && pk.LinkedPicklist != null)
            {
                if (await db.PickLists.FindAsync(pk.LinkedPicklist) is { Status: "OPEN" } tr) await match.CopyGcsToTrip(pk, tr, replace: true);
            }
            else await match.Link(pk);
        }
        catch (Exception e) { log.LogWarning("bench link {P}: {E}", pk.PicklistNo, e.Message); }      // never stops reading the GCS file
        return (what, pk);
    }
}
