using System.Globalization;
using System.Net;
using AssetTrack.Api.Data;
using AssetTrack.Api.Parts;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Reports;

/// <summary>Reports, management dashboard, Excel export of every report and the daily exception page - same figures as
/// reports.py / dashboard.py. Developed by RYZ Systems</summary>
public class ReportService(AppDb db, Wms wms)
{
    const int SlipStaleDays = 3;
    static int Days(DateTime now, DateTime? d) => d is { } x ? (int)Math.Floor((now - x).TotalDays) : 0;
    static string Week(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)).ToString("dd-MMM", CultureInfo.InvariantCulture);

    /// <summary>Pallets the customer still holds: AT_CUSTOMER, and IN_RETURN whose slip never reached AIS within 3 days.</summary>
    IQueryable<Pallet> WithCustomer()
    {
        var lim = DateTime.UtcNow.AddDays(-SlipStaleDays);
        return db.Pallets.Where(x => x.Status == "AT_CUSTOMER" || x.Status == "IN_RETURN" && x.UpdatedAt < lim);
    }

    public async Task<Dictionary<string, Dictionary<string, int>>> Availability(string? pl)
    {
        var q = db.Pallets.AsQueryable(); if (pl != null) q = q.Where(x => x.HomePlant == pl);
        var o = new Dictionary<string, Dictionary<string, int>>();
        foreach (var r in await q.GroupBy(x => new { x.HomePlant, x.Status }).Select(x => new { x.Key.HomePlant, x.Key.Status, N = x.Count() }).ToListAsync())
            (o.TryGetValue(r.HomePlant, out var d) ? d : o[r.HomePlant] = [])[r.Status] = r.N;
        var hq = db.Pallets.Where(x => x.Status == "HELD"); if (pl != null) hq = hq.Where(x => x.LocationPlant == pl);
        foreach (var r in await hq.GroupBy(x => x.LocationPlant).Select(x => new { x.Key, N = x.Count() }).ToListAsync())
            if (r.Key != null) (o.TryGetValue(r.Key, out var d) ? d : o[r.Key] = [])["HELD_FROM_OTHER"] = r.N;
        return o;
    }

    static Task<int> Limit(Dictionary<(string, string), Customer> custs, Dictionary<string, Plant> plants, string plant, string? cust)
    {
        var l = custs.GetValueOrDefault((plant, cust ?? ""))?.HoldingLimitDays;
        return Task.FromResult(l is > 0 ? l.Value : plants.GetValueOrDefault(plant)?.HoldingDaysDefault ?? 30);
    }

    public async Task<List<Dictionary<string, object?>>> Holding(string? pl)
    {
        var now = DateTime.UtcNow; var q = WithCustomer(); if (pl != null) q = q.Where(x => x.HomePlant == pl);
        var custs = (await db.Customers.ToListAsync()).GroupBy(c => (c.PlantCode, c.Code)).ToDictionary(g => g.Key, g => g.First());
        var plants = await db.Plants.ToDictionaryAsync(x => x.Code);
        var o = new List<Dictionary<string, object?>>();
        foreach (var g in (await q.ToListAsync()).GroupBy(x => (x.HomePlant, x.CustomerCode)))
        {
            var days = g.Select(x => Days(now, x.DispatchDate)).ToList(); var lim = await Limit(custs, plants, g.Key.HomePlant, g.Key.CustomerCode);
            o.Add(new() { ["plant"] = g.Key.HomePlant, ["customer"] = g.Key.CustomerCode, ["qty"] = days.Count, ["b0_30"] = days.Count(d => d <= 30),
                ["b31_60"] = days.Count(d => d is > 30 and <= 60), ["b61"] = days.Count(d => d > 60), ["max_days"] = days.Max(),
                ["name"] = custs.GetValueOrDefault((g.Key.HomePlant, g.Key.CustomerCode ?? ""))?.Name ?? g.Key.CustomerCode, ["limit_days"] = lim, ["overdue"] = days.Max() > lim });
        }
        return o.OrderByDescending(x => (int)x["qty"]!).ToList();
    }

    public async Task<List<Dictionary<string, object?>>> Overdue(string? pl)
    {
        var now = DateTime.UtcNow; var q = db.Pallets.Where(x => x.Status == "AT_CUSTOMER"); if (pl != null) q = q.Where(x => x.HomePlant == pl);
        var custs = (await db.Customers.ToListAsync()).GroupBy(c => (c.PlantCode, c.Code)).ToDictionary(g => g.Key, g => g.First());
        var plants = await db.Plants.ToDictionaryAsync(x => x.Code);
        var o = new List<Dictionary<string, object?>>();
        foreach (var x in await q.ToListAsync())
        {
            var c = custs.GetValueOrDefault((x.HomePlant, x.CustomerCode ?? "")); var lim = await Limit(custs, plants, x.HomePlant, x.CustomerCode); var d = Days(now, x.DispatchDate);
            if (d > lim) o.Add(new() { ["pallet_no"] = x.PalletNo, ["plant"] = x.HomePlant, ["customer"] = x.CustomerCode, ["customer_name"] = c?.Name, ["days"] = d,
                ["limit"] = lim, ["challan"] = x.ChallanRef, ["chargeable"] = c?.Chargeable ?? true });
        }
        return o.OrderByDescending(x => (int)x["days"]!).ToList();
    }

    public async Task<Dictionary<string, object?>> PlantPosition(string pl)
    {
        var now = DateTime.UtcNow;
        var own = await db.Pallets.Where(x => x.HomePlant == pl && x.Status != "DISCONTINUED").ToListAsync();
        var custs = await db.Customers.Where(x => x.PlantCode == pl).GroupBy(x => x.Code).Select(g => g.First()).ToDictionaryAsync(x => x.Code);
        var plantCodes = (await db.Plants.Select(x => x.Code).ToListAsync()).ToHashSet();
        var holdDefault = (await db.Plants.FindAsync(pl))?.HoldingDaysDefault ?? 30;
        var atHome = new Dictionary<string, Dictionary<string, object?>>(); var other = new Dictionary<string, Dictionary<string, object?>>();
        var transit = new Dictionary<string, int>(); var atCust = new Dictionary<string, Dictionary<string, object?>>(); var care = new Dictionary<string, int>();
        var items = new List<Dictionary<string, object?>>();
        void It(Pallet x, string where, int? days = null) => items.Add(new() { ["pallet_no"] = x.PalletNo, ["tag"] = x.CurrentTag, ["status"] = x.Status, ["where"] = where,
            ["zone"] = x.Zone, ["load"] = x.LoadState, ["load_ref"] = x.LoadRef, ["ref"] = x.ChallanRef ?? x.PicklistNo, ["since"] = x.DispatchDate ?? x.UpdatedAt, ["days"] = days });
        static void Inc(Dictionary<string, object?> d, string k, int by = 1) => d[k] = (int)(d[k] ?? 0) + by;
        foreach (var x in own)
        {
            int? days = x.DispatchDate is null ? null : Days(now, x.DispatchDate);
            if (x.Status is "DAMAGED" or "UNDER_REPAIR") { care[x.Status] = care.GetValueOrDefault(x.Status) + 1; It(x, x.Status); continue; }
            if (x.Status == "IN_TRANSIT" || x.Status == "AT_CUSTOMER" && x.CustomerCode != null && plantCodes.Contains(x.CustomerCode))
            { var dest = x.CustomerCode ?? "?"; transit[dest] = transit.GetValueOrDefault(dest) + 1; It(x, $"in transit -> {dest}", days); continue; }
            if (x.Status is "AT_CUSTOMER" or "IN_RETURN")
            {
                var c = custs.GetValueOrDefault(x.CustomerCode ?? ""); var lim = c?.HoldingLimitDays is > 0 ? c.HoldingLimitDays!.Value : holdDefault;
                var key = x.CustomerCode ?? "?";
                if (!atCust.TryGetValue(key, out var g)) atCust[key] = g = new() { ["customer"] = x.CustomerCode, ["name"] = c?.Name ?? "", ["qty"] = 0, ["in_return"] = 0, ["overdue"] = 0, ["max_days"] = 0, ["limit"] = lim };
                Inc(g, "qty"); if (x.Status == "IN_RETURN") Inc(g, "in_return"); g["max_days"] = Math.Max((int)g["max_days"]!, days ?? 0); if ((days ?? 0) > lim) Inc(g, "overdue");
                It(x, $"customer {x.CustomerCode}", days); continue;
            }
            if (x.LocationPlant != null && x.LocationPlant != pl)
            {
                if (!other.TryGetValue(x.LocationPlant, out var g)) other[x.LocationPlant] = g = new() { ["plant"] = x.LocationPlant, ["qty"] = 0, ["loaded"] = 0, ["empty"] = 0, ["statuses"] = new Dictionary<string, int>() };
                Inc(g, "qty"); Inc(g, x.LoadState == "LOADED" ? "loaded" : "empty"); var st = (Dictionary<string, int>)g["statuses"]!; st[x.Status] = st.GetValueOrDefault(x.Status) + 1;
                It(x, $"at plant {x.LocationPlant}"); continue;
            }
            var z = x.Zone ?? "YARD";
            if (!atHome.TryGetValue(z, out var h)) atHome[z] = h = new() { ["zone"] = z, ["LOADED"] = 0, ["EMPTY"] = 0, ["allocated"] = 0 };
            Inc(h, x.LoadState ?? "EMPTY"); if (x.Status == "ALLOCATED") Inc(h, "allocated");
        }
        var foreign = (await db.Pallets.Where(x => x.LocationPlant == pl && x.HomePlant != pl).ToListAsync()).GroupBy(x => x.HomePlant)
            .Select(g => new Dictionary<string, object?> { ["home_plant"] = g.Key, ["qty"] = g.Count(), ["loaded_in_wip"] = g.Count(x => x.LoadState == "LOADED"), ["empty_to_return"] = g.Count(x => x.LoadState != "LOADED") }).ToList();
        int S(IEnumerable<Dictionary<string, object?>> v, string k) => v.Sum(x => (int)x[k]!);
        var summary = new Dictionary<string, object?>
        {
            ["own_total"] = own.Count, ["at_home"] = atHome.Values.Sum(v => (int)v["LOADED"]! + (int)v["EMPTY"]!), ["at_other_plants"] = S(other.Values, "qty"),
            ["in_transit"] = transit.Values.Sum(), ["at_customers"] = S(atCust.Values, "qty"), ["overdue"] = S(atCust.Values, "overdue"),
            ["damaged_repair"] = care.Values.Sum(), ["other_plants_pallets_here"] = S(foreign, "qty"),
        };
        return new()
        {
            ["plant"] = pl, ["summary"] = summary, ["at_home"] = atHome.Values.ToList(), ["at_other_plants"] = other.Values.ToList(),
            ["in_transit"] = transit.Select(x => new { destination = x.Key, qty = x.Value }).ToList(),
            ["at_customers"] = atCust.Values.OrderByDescending(g => (int)g["overdue"]!).ToList(), ["care"] = care, ["other_plants_here"] = foreign,
            ["away_items"] = items.OrderByDescending(i => (int?)i["days"] ?? 0).Take(2000).ToList(),
        };
    }

    public async Task<Dictionary<string, object?>> Dashboard(string? pl, int weeks = 12)
    {
        weeks = Math.Clamp(weeks, 1, 104);
        var now = DateTime.UtcNow;
        var plants = await db.Plants.Where(x => x.Active).ToDictionaryAsync(x => x.Code);
        var custs = (await db.Customers.ToListAsync()).GroupBy(c => (c.PlantCode, c.Code)).ToDictionary(g => g.Key, g => g.First());
        var q = db.Pallets.Where(x => x.Status != "DISCONTINUED"); if (pl != null) q = q.Where(x => x.HomePlant == pl);
        var pos = new SortedDictionary<string, Dictionary<string, int>>(); var hold = new Dictionary<(string, string?), Dictionary<string, object?>>();
        var kp = new Dictionary<string, object?> { ["total"] = 0, ["home"] = 0, ["at_customer"] = 0, ["overdue"] = 0, ["away_plants"] = 0, ["in_transit"] = 0, ["damaged"] = 0, ["loaded"] = 0, ["empty"] = 0 };
        void K(string k) => kp[k] = (int)kp[k]! + 1;
        foreach (var x in await q.ToListAsync())
        {
            if (!pos.TryGetValue(x.HomePlant, out var g)) pos[x.HomePlant] = g = new() { ["home"] = 0, ["at_customer"] = 0, ["other_plant"] = 0, ["in_transit"] = 0, ["damaged"] = 0 };
            K("total"); K(x.LoadState == "LOADED" ? "loaded" : "empty");
            var days = Days(now, x.DispatchDate);
            if (x.Status is "DAMAGED" or "UNDER_REPAIR") { g["damaged"]++; K("damaged"); }
            else if (x.Status == "IN_TRANSIT" || x.Status == "AT_CUSTOMER" && x.CustomerCode != null && plants.ContainsKey(x.CustomerCode)) { g["in_transit"]++; K("in_transit"); }
            else if (x.Status is "AT_CUSTOMER" or "IN_RETURN")
            {
                g["at_customer"]++; K("at_customer");
                var c = custs.GetValueOrDefault((x.HomePlant, x.CustomerCode ?? ""));
                var lim = c?.HoldingLimitDays is > 0 ? c.HoldingLimitDays!.Value : plants.GetValueOrDefault(x.HomePlant)?.HoldingDaysDefault ?? 30;
                if (!hold.TryGetValue((x.HomePlant, x.CustomerCode), out var h))
                    hold[(x.HomePlant, x.CustomerCode)] = h = new() { ["plant"] = x.HomePlant, ["customer"] = x.CustomerCode, ["name"] = c?.Name ?? x.CustomerCode ?? "?", ["b0_30"] = 0, ["b31_60"] = 0, ["b61"] = 0, ["qty"] = 0, ["overdue"] = 0, ["limit"] = lim, ["max_days"] = 0 };
                h["qty"] = (int)h["qty"]! + 1; var b = days <= 30 ? "b0_30" : days <= 60 ? "b31_60" : "b61"; h[b] = (int)h[b]! + 1;
                h["max_days"] = Math.Max((int)h["max_days"]!, days);
                if (days > lim) { h["overdue"] = (int)h["overdue"]! + 1; K("overdue"); }
            }
            else if (x.LocationPlant != null && x.LocationPlant != x.HomePlant) { g["other_plant"]++; K("away_plants"); }
            else { g["home"]++; K("home"); }
        }
        var since = now.AddDays(-7 * weeks);
        var weekIdx = Enumerable.Range(0, weeks).Select(i => Week(since.AddDays(7 * (i + 1)))).ToList();
        var trend = weekIdx.Distinct().ToDictionary(w => w, w => new Dictionary<string, object?> { ["week"] = w, ["dispatched"] = 0, ["returned"] = 0 });
        var hq = db.PalletHistory.Where(h => h.Ts >= now.AddDays(-270)); if (pl != null) hq = hq.Where(h => h.PlantCode == pl);
        var hist = await hq.OrderBy(h => h.Ts).Select(h => new { h.Ts, h.PalletNo, h.FromStatus, h.ToStatus }).ToListAsync();
        string[] back = ["AT_CUSTOMER", "IN_RETURN", "IN_TRANSIT"], home = ["AVAILABLE", "HELD", "DAMAGED"];
        foreach (var h in hist.Where(h => h.Ts >= since))
        {
            if (!trend.TryGetValue(Week(h.Ts), out var t)) continue;
            if (h.ToStatus == "AT_CUSTOMER" && h.FromStatus == "ALLOCATED") t["dispatched"] = (int)t["dispatched"]! + 1;
            else if (back.Contains(h.FromStatus) && home.Contains(h.ToStatus)) t["returned"] = (int)t["returned"]! + 1;
        }
        var outAt = new Dictionary<string, DateTime>(); var turn = new Dictionary<string, (int N, int Days, int Max, string K)>();
        foreach (var h in hist)
        {
            if (h.ToStatus == "AT_CUSTOMER" && h.FromStatus == "ALLOCATED") outAt[h.PalletNo] = h.Ts;
            else if (h.FromStatus is "AT_CUSTOMER" or "IN_RETURN" && home.Contains(h.ToStatus) && outAt.Remove(h.PalletNo, out var o))
            {
                var d = (int)(h.Ts - o).TotalDays; var m = h.Ts.ToString("MMM-yy", CultureInfo.InvariantCulture);
                var t = turn.TryGetValue(m, out var tt) ? tt : (N: 0, Days: 0, Max: 0, K: h.Ts.ToString("yyyyMM")); turn[m] = (t.N + 1, t.Days + d, Math.Max(t.Max, d), t.K);
            }
        }
        var turnaround = turn.OrderBy(x => x.Value.K).TakeLast(6).Select(x => new { month = x.Key, cycles = x.Value.N, avg_days = Math.Round(x.Value.Days / (double)x.Value.N, 1), max_days = x.Value.Max }).ToList();
        var mq = db.ScanMisses.Where(m => m.Ts >= since); if (pl != null) mq = mq.Where(m => m.PlantCode == pl);
        var misses = await mq.Select(m => new { m.Ts, m.ResponsibleRole, m.Resolved }).ToListAsync();
        var roles = misses.GroupBy(m => m.ResponsibleRole ?? "?").Select(g => new { role = g.Key, open = g.Count(m => !m.Resolved), total = g.Count() }).OrderByDescending(x => x.open).ToList();
        var mtrend = weekIdx.Distinct().Select(w => new { week = w, count = misses.Count(m => Week(m.Ts) == w) }).ToList();
        var pq = db.PickLists.Where(x => x.Status != "DISPATCHED" && x.Status != "CANCELLED"); if (pl != null) pq = pq.Where(x => x.PlantCode == pl);
        var pls = await pq.GroupBy(x => x.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync();
        var sq = db.ReturnSlips.Where(x => x.Status != "CLOSED"); if (pl != null) sq = sq.Where(x => x.PlantCode == pl);
        kp["open_picklists"] = pls.Sum(x => x.count); kp["open_slips"] = await sq.CountAsync(); kp["open_misses"] = misses.Count(m => !m.Resolved);
        kp["wms"] = pl != null ? await wms.Status(pl) : null; kp["plants"] = pos.Count;
        return new()
        {
            ["plant"] = pl, ["as_of"] = now, ["kpis"] = kp,
            ["position"] = pos.Select(x => { var d = x.Value.ToDictionary(k => k.Key, k => (object?)k.Value); d["plant"] = x.Key; return d; }).ToList(),
            ["holding"] = hold.Values.OrderByDescending(h => (int)h["overdue"]!).ThenByDescending(h => (int)h["qty"]!).Take(12).ToList(),
            ["trend"] = trend.Values.ToList(), ["turnaround"] = turnaround, ["misses_by_role"] = roles, ["misses_trend"] = mtrend, ["picklists"] = pls,
        };
    }

    // ---------------------------------------------------------------- Excel export of every report
    public static readonly Dictionary<string, string> Exports = new()
    {
        ["pallets"] = "Pallets", ["customer-holding"] = "Customer holding", ["overdue"] = "Overdue at customers", ["plant-position"] = "Plant position",
        ["missed-scans"] = "Missed scans", ["picklists"] = "Pick lists", ["return-slips"] = "Return slips", ["lpn-stock"] = "LPN stock",
        ["movements"] = "Movements 90 days", ["dashboard-holding"] = "Holding by age",
        ["new-pallets"] = "New pallets from cards", ["card-pallets"] = "Card pallets (QR migration)",
    };

    async Task<List<Dictionary<string, object?>>> ExportRows(string name, string? pl)
    {
        switch (name)
        {
            case "new-pallets" or "card-pallets":
            {
                var q = db.Pallets.Where(x => x.CardNo != null);
                q = name == "new-pallets" ? q.Where(x => x.RegState == "PENDING") : q.Where(x => x.RegState != "REJECTED");
                if (pl != null) q = q.Where(x => x.HomePlant == pl || x.LocationPlant == pl);
                return (await q.OrderBy(x => x.HomePlant).ThenBy(x => x.CardNo).ToListAsync()).Select(x => new Dictionary<string, object?>
                {
                    ["card_no"] = x.CardNo, ["pallet_key"] = x.PalletNo, ["state"] = x.RegState switch { "PENDING" => "waiting", "CARD" => "card only", "TAGGED" => "QR tracked", _ => x.RegState },
                    ["qr"] = x.CurrentTag, ["owner_plant"] = x.HomePlant, ["at_plant"] = x.LocationPlant, ["type"] = x.PalletType, ["status"] = x.Status, ["zone"] = x.Zone,
                    ["scans"] = x.SeenCount, ["first_seen"] = x.FirstSeenAt, ["updated"] = x.UpdatedAt,
                }).ToList();
            }
            case "pallets":
            {
                var q = db.Pallets.AsQueryable(); if (pl != null) q = q.Where(x => x.HomePlant == pl || x.LocationPlant == pl);
                string[] cols = ["pallet_no", "home_plant", "pallet_type", "current_tag", "status", "location_plant", "zone", "load_state", "load_ref", "customer_code", "dispatch_date", "challan_ref", "picklist_no", "updated_at"];
                return (await q.OrderBy(x => x.PalletNo).ToListAsync()).Select(x => { var r = Row.Of(x); return cols.ToDictionary(c => c, c => r.GetValueOrDefault(c)); }).ToList();
            }
            case "customer-holding": return await Holding(pl);
            case "overdue": return await Overdue(pl);
            case "plant-position": return pl is null ? throw new Security.ApiError(400, "Select a plant") : (List<Dictionary<string, object?>>)(await PlantPosition(pl))["away_items"]!;
            case "missed-scans":
            { var q = db.ScanMisses.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl); return (await q.OrderByDescending(x => x.Ts).Take(5000).ToListAsync()).Select(Row.Of).ToList(); }
            case "picklists":
            {
                var q = db.PickLists.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl);
                var ks = await q.OrderByDescending(x => x.CreatedAt).Take(5000).ToListAsync(); var nos = ks.Select(x => x.PicklistNo).ToList();
                var cnt = new Dictionary<string, int>();
                foreach (var ch in nos.Chunk(1000)) foreach (var x in await db.PickListLines.Where(l => ch.Contains(l.PicklistNo)).GroupBy(l => l.PicklistNo).Select(g => new { g.Key, N = g.Count() }).ToListAsync()) cnt[x.Key] = x.N;
                return ks.Select(k => { var d = Row.Of(k); d["pallets_scanned"] = cnt.GetValueOrDefault(k.PicklistNo); return d; }).ToList();
            }
            case "return-slips":
            {
                var q = db.ReturnSlips.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl);
                var ss = await q.OrderByDescending(x => x.CreatedAt).Take(5000).ToListAsync(); var o = new List<Dictionary<string, object?>>();
                foreach (var s in ss)
                {
                    var lines = await db.ReturnSlipLines.Where(l => l.SlipNo == s.SlipNo).ToListAsync(); var d = Row.Of(s);
                    foreach (var k in new[] { "doc_text", "doc_pallets", "doc_unread", "doc_photos" }) d.Remove(k);
                    d["received"] = lines.Count(l => l.Received); d["exceptions"] = lines.Count(l => l.Exception != null && !l.Resolved); o.Add(d);
                }
                return o;
            }
            case "lpn-stock":
            { var q = db.Lpns.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl); return (await q.OrderBy(x => x.PartNo).ThenBy(x => x.LpnNo).Take(20000).ToListAsync()).Select(Row.Of).ToList(); }
            case "movements":
            {
                var since = DateTime.UtcNow.AddDays(-90); var q = db.PalletHistory.Where(h => h.Ts >= since); if (pl != null) q = q.Where(h => h.PlantCode == pl);
                return (await q.OrderByDescending(h => h.Ts).Take(50000).ToListAsync()).Select(Row.Of).ToList();
            }
            case "dashboard-holding": return (List<Dictionary<string, object?>>)(await Dashboard(pl))["holding"]!;
        }
        throw new Security.ApiError(404, $"Unknown report. Available: {string.Join(", ", Exports.Keys)}");
    }

    public async Task<(byte[] Data, string File)> Export(string name, string? pl)
    {
        if (!Exports.TryGetValue(name, out var title)) throw new Security.ApiError(404, $"Unknown report. Available: {string.Join(", ", Exports.Keys)}");
        var rows = await ExportRows(name, pl);
        using var wb = new XLWorkbook(); var ws = wb.AddWorksheet(title.Length > 30 ? title[..30] : title);
        ws.Cell(1, 1).Value = $"AIS AssetTrack - {title}" + (pl != null ? $" - plant {pl}" : " - all plants"); ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(1, 1).Style.Font.FontSize = 12;
        ws.Cell(1, 3).Value = $"as of {DateTime.UtcNow:dd-MMM-yy HH:mm} UTC · Developed by RYZ Systems";
        var cols = rows.Count > 0 ? rows[0].Where(kv => kv.Value is not (System.Collections.IDictionary or System.Collections.IList) || kv.Value is string).Select(kv => kv.Key).ToList() : ["(no data)"];
        for (var c = 0; c < cols.Count; c++)
        {
            var cell = ws.Cell(2, c + 1); cell.Value = cols[c];
            cell.Style.Font.Bold = true; cell.Style.Font.FontColor = XLColor.White; cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E3A8A");
        }
        for (var r = 0; r < rows.Count; r++)
            for (var c = 0; c < cols.Count; c++)
            {
                var v = rows[r].GetValueOrDefault(cols[c]); var cell = ws.Cell(r + 3, c + 1);
                switch (v)
                {
                    case null: break;
                    case DateTime d: cell.Value = d; cell.Style.DateFormat.Format = "dd-mmm-yy hh:mm"; break;
                    case bool b: cell.Value = b; break;
                    case int or long or double or decimal or float: cell.Value = Convert.ToDouble(v, CultureInfo.InvariantCulture); break;
                    default: cell.Value = v.ToString(); break;
                }
            }
        for (var c = 1; c <= cols.Count; c++) ws.Column(c).Width = Math.Min(40, Math.Max(10, Math.Max(cols[c - 1].Length + 2, rows.Take(200).Select(r => (r.GetValueOrDefault(cols[c - 1])?.ToString() ?? "").Length + 2).DefaultIfEmpty(0).Max())));
        ws.SheetView.FreezeRows(2);
        if (rows.Count > 0) ws.Range(2, 1, rows.Count + 2, cols.Count).SetAutoFilter();
        using var ms = new MemoryStream(); wb.SaveAs(ms);
        return (ms.ToArray(), $"AssetTrack_{name}_{pl ?? "ALL"}_{DateTime.UtcNow:yyyyMMdd}.xlsx");
    }

    // ---------------------------------------------------------------- daily exception report (A4 page for the morning meeting)
    public async Task<string> DailyExceptions(string pl, DateTime day, string printedBy)
    {
        DateTime frm = day.AddDays(-1), to = day.AddDays(1), now = DateTime.UtcNow;
        var plant = await db.Plants.FindAsync(pl);
        var misses = await db.ScanMisses.Where(m => m.PlantCode == pl && m.Ts >= frm && m.Ts < to).OrderBy(m => m.Ts).ToListAsync();
        var rejected = await db.Events.Where(e => e.PlantCode == pl && e.Status == "REJECTED" && e.ReceivedTs >= frm && e.ReceivedTs < to).OrderBy(e => e.ReceivedTs).ToListAsync();
        var slipRows = new List<(ReturnSlip S, int Short, int Exc)>();
        foreach (var s in await db.ReturnSlips.Where(s => s.PlantCode == pl && s.Status != "CLOSED" && s.CreatedAt < to).ToListAsync())
        {
            var lines = await db.ReturnSlipLines.Where(l => l.SlipNo == s.SlipNo).ToListAsync();
            int exc = lines.Count(l => l.Exception != null && !l.Resolved), sh = lines.Count(l => l.Declared && !l.Received);
            if (exc > 0 || sh > 0 || (now - s.CreatedAt).TotalDays >= 2) slipRows.Add((s, sh, exc));
        }
        var overdue = await Overdue(pl);
        var stuckSince = now.AddDays(-2);
        var stuck = await db.PickLists.Where(k => k.PlantCode == pl && k.Status != "DISPATCHED" && k.Status != "CANCELLED" && k.CreatedAt < stuckSince).ToListAsync();
        var w = await wms.Status(pl);
        var openTotal = await db.ScanMisses.CountAsync(m => m.PlantCode == pl && !m.Resolved);
        static string E(object? v) => WebUtility.HtmlEncode(v?.ToString() ?? "");
        static string Tbl(string[] head, IEnumerable<object?[]> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0) return "<p class='none'>None</p>";
            return "<table><tr>" + string.Concat(head.Select(h => $"<th>{E(h)}</th>")) + "</tr>" + string.Concat(list.Select(r => "<tr>" + string.Concat(r.Select(c => $"<td>{E(c)}</td>")) + "</tr>")) + "</table>";
        }
        static string Kpi(object n, string label, bool bad) => $"<div class='k{(bad ? " bad" : "")}'><b>{E(n)}</b>{E(label)}</div>";
        const string css = "@page{size:A4;margin:12mm}body{font-family:Arial,Helvetica,sans-serif;font-size:11.5px;color:#111;margin:0}h1{font-size:16px;margin:0 0 2px}" +
            "h2{font-size:13px;margin:14px 0 4px;border-bottom:1px solid #1e3a8a;color:#1e3a8a}.top{display:flex;justify-content:space-between;align-items:flex-end;border-bottom:2px solid #1e3a8a;padding-bottom:6px}" +
            "table{border-collapse:collapse;width:100%}th,td{border:1px solid #bbb;padding:3px 5px;text-align:left;vertical-align:top}th{background:#eef2ff}" +
            ".kpis{display:flex;gap:8px;margin-top:8px}.k{flex:1;border:1px solid #cbd5e1;border-radius:6px;padding:6px;text-align:center}.k b{font-size:18px;display:block}" +
            ".k.bad{border-color:#dc2626;background:#fef2f2}.none{color:#666;margin:2px 0}.foot{margin-top:14px;font-size:10px;color:#666;display:flex;justify-content:space-between}@media print{button{display:none}}";
        string D(DateTime d, string f) => d.ToString(f, CultureInfo.InvariantCulture);
        return $"""
<!doctype html><html><head><meta charset="utf-8"><title>Daily exceptions {E(pl)} {D(day, "dd-MMM-yy")}</title><style>{css}</style></head><body>
<div class="top"><div><h1>AIS AssetTrack - Daily Exception Report</h1><div>Plant <b>{E(pl)} {E(plant?.Name)}</b> · covering {D(frm, "dd-MMM-yy")} 00:00 to {D(to, "dd-MMM-yy")} 00:00 (UTC)</div></div>
<div><button onclick="print()">Print</button></div></div>
<div class="kpis">{Kpi(misses.Count, "missed scans (period)", misses.Count > 0)}{Kpi(openTotal, "missed scans still open", openTotal > 0)}{Kpi(rejected.Count, "HHT scans rejected", rejected.Count > 0)}
{Kpi(slipRows.Count, "return slips with issues", slipRows.Count > 0)}{Kpi(overdue.Count, "pallets overdue at customers", overdue.Count > 0)}{Kpi(stuck.Count, "pick lists open > 2 days", stuck.Count > 0)}
{Kpi(w["age_hours"] is null ? "never" : $"{w["age_hours"]} h", "WMS stock age", (bool)w["stale"]!)}</div>
<h2>1. Missed scans detected</h2>{Tbl(["Time", "Pallet / LPN", "Found at", "Missed point", "Responsible", "Action", "Message", "Resolved"],
    misses.Select(m => new object?[] { D(m.Ts, "dd-MMM HH:mm"), m.PalletNo ?? m.LpnNo, m.DetectedAt, m.MissedPoint, m.ResponsibleRole, m.Action, m.Message, m.Resolved ? "yes" : "" }))}
<h2>2. HHT scans rejected by the server</h2>{Tbl(["Time", "Device", "User", "Type", "Reason"], rejected.Select(e => new object?[] { D(e.ReceivedTs, "dd-MMM HH:mm"), e.DeviceId, e.UserId, e.EventType, e.Result }))}
<h2>3. Return slips with short / exception lines or open for 2+ days</h2>{Tbl(["Slip", "Customer", "Mode", "Status", "Created", "Short", "Exceptions"],
    slipRows.Select(r => new object?[] { r.S.SlipNo, r.S.CustomerCode, r.S.Mode, r.S.Status, D(r.S.CreatedAt, "dd-MMM-yy"), r.Short, r.Exc }))}
<h2>4. Pallets overdue at customers</h2>{Tbl(["Pallet", "Customer", "Name", "Days", "Limit", "Challan"], overdue.Take(150).Select(r => new object?[] { r["pallet_no"], r["customer"], r["customer_name"], r["days"], r["limit"], r["challan"] }))}
{(overdue.Count > 150 ? $"<p class=\"none\">… and {overdue.Count - 150} more (see Reports > Overdue)</p>" : "")}
<h2>5. Pick lists open for more than 2 days</h2>{Tbl(["Pick list", "Type", "Customer", "Status", "Created", "Pallets"], stuck.Select(k => new object?[] { k.PicklistNo, k.DispatchType, k.CustomerCode, k.Status, D(k.CreatedAt, "dd-MMM-yy"), k.Qty }))}
<div class="foot"><span>Printed by {E(printedBy)} on {D(now, "dd-MMM-yy HH:mm")} UTC</span><span>AIS AssetTrack v{Program.Version} · Developed by RYZ Systems</span></div>
</body></html>
""";
    }
}
