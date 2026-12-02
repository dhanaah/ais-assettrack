using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record DeviceActivity(DateTime ts, string action, string? @ref = null, string? result = null, string? detail = null);
public record DeviceActivityIn(string device_id, List<DeviceActivity> items, string? app_version = null);

/// <summary>Activity log API: filtered list, summary, action names, Excel export, HHT on-device activity - same as activity.py. Developed by RYZ Systems</summary>
public static class ActivityEndpoints
{
    static void Allowed(Principal p)
    {
        if (!(p.Has("AUDIT_LOG") || p.Has("REPORTS_ALL") || p.Has("PLANT_USERS_ADMIN") || p.Has("REPORTS_PLANT"))) throw new ApiError(403, "Activity log: admin or reports permission required");
    }

    static IQueryable<ActivityLog> Query(AppDb db, Principal p, string? user, string? plant, string? device, string? action, string? source, string? @ref, string? q,
        DateTime? frm, DateTime? to, string? status)
    {
        var x = db.ActivityLogs.AsQueryable(); var pl = p.ScopePlant(plant);
        if (pl != null)
            x = p.Has("REPORTS_ALL") || p.Has("AUDIT_LOG") ? x.Where(a => a.PlantCode == pl || a.PlantCode == null && a.UserId == null) : x.Where(a => a.PlantCode == pl);
        if (user != null) x = x.Where(a => a.UserId == user);
        if (device != null) x = x.Where(a => a.DeviceId == device);
        if (action != null) x = x.Where(a => a.Action == action);
        if (source != null) x = x.Where(a => a.Source == source);
        if (@ref != null) x = x.Where(a => a.Ref!.Contains(@ref));
        if (q != null) x = x.Where(a => a.Result!.Contains(q) || a.Detail!.Contains(q) || a.Ref!.Contains(q) || a.UserId!.Contains(q));
        if (frm != null) x = x.Where(a => a.Ts >= frm);
        if (to != null) { var t2 = to.Value.Date.AddDays(1); x = x.Where(a => a.Ts < t2); }
        if (status == "ok") x = x.Where(a => a.Status < 400);
        if (status == "error") x = x.Where(a => a.Status >= 400 || a.Status == 0);
        return x;
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/activity");
        g.MapGet("", async (string? user, string? plant, string? device, string? action, string? source, string? @ref, string? q, DateTime? frm, DateTime? to, string? status,
            int? limit, int? offset, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Allowed(p);
            var x = Query(db, p, user, plant, device, action, source, @ref, q, frm, to, status);
            var lim = Math.Clamp(limit ?? 300, 1, 5000); var off = Math.Max(0, offset ?? 0);
            var total = await x.CountAsync();
            var rows = (await x.OrderByDescending(a => a.Ts).ThenByDescending(a => a.Id).Take(off + lim).ToListAsync()).Skip(off);   // 2008 R2: no OFFSET
            return Results.Ok(new { total, items = rows.Select(Row.Of) });
        });
        g.MapGet("/summary", async (int? days, string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Allowed(p);
            var d = days ?? 7; var b = Query(db, p, null, plant, null, null, null, null, null, DateTime.UtcNow.AddDays(-d), null, null);
            return Results.Ok(new
            {
                days = d, total = await b.CountAsync(), errors = await b.CountAsync(a => a.Status >= 400 || a.Status == 0),
                by_source = await b.GroupBy(a => a.Source).Select(x => new { x.Key, N = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.N),
                by_action = await b.GroupBy(a => a.Action).Select(x => new { action = x.Key, count = x.Count() }).OrderByDescending(x => x.count).ToListAsync(),
                by_user = await b.GroupBy(a => a.UserId).Select(x => new { user = x.Key, count = x.Count(), last = x.Max(a => a.Ts) }).OrderByDescending(x => x.count).Take(25).ToListAsync(),
                by_device = await b.Where(a => a.DeviceId != null).GroupBy(a => a.DeviceId).Select(x => new { device = x.Key, count = x.Count(), last = x.Max(a => a.Ts) }).OrderByDescending(x => x.count).Take(25).ToListAsync(),
            });
        });
        g.MapGet("/actions", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Allowed(p);
            return Results.Ok((await db.ActivityLogs.Select(a => a.Action).Distinct().ToListAsync()).Order());
        });
        g.MapGet("/export.xlsx", async (string? user, string? plant, string? device, string? action, string? source, string? @ref, string? q, DateTime? frm, DateTime? to, string? status,
            HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Allowed(p);
            var rows = await Query(db, p, user, plant, device, action, source, @ref, q, frm, to, status).OrderByDescending(a => a.Ts).Take(50000).ToListAsync();
            string[] cols = ["ts", "source", "user_id", "plant_code", "device_id", "action", "entity", "ref", "status", "result", "duration_ms", "ip", "app_version", "detail"];
            using var wb = new XLWorkbook(); var ws = wb.AddWorksheet("Activity");
            for (var c = 0; c < cols.Length; c++) { ws.Cell(1, c + 1).Value = cols[c]; ws.Cell(1, c + 1).Style.Font.Bold = true; }
            for (var r = 0; r < rows.Count; r++)
            {
                var d = Row.Of(rows[r]);
                for (var c = 0; c < cols.Length; c++)
                {
                    var v = d.GetValueOrDefault(cols[c]); var cell = ws.Cell(r + 2, c + 1);
                    if (v is DateTime dt) { cell.Value = dt; cell.Style.DateFormat.Format = "dd-mmm-yy hh:mm"; }
                    else if (v is int n) cell.Value = n; else if (v != null) cell.SetValue(v.ToString());
                }
            }
            db.ActivityLogs.Add(new ActivityLog { Source = "WEB", UserId = p.User.UserId, PlantCode = p.Plant, Action = "EXPORT", Entity = "activity", Ref = $"{rows.Count} rows", Status = 200, Result = "ok" });
            await db.SaveChangesAsync();
            using var ms = new MemoryStream(); wb.SaveAs(ms);
            return Results.File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "activity_log.xlsx");
        });
        g.MapPost("/device", async (DeviceActivityIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var n = 0;
            static string? Cut(string? v, int k) => string.IsNullOrEmpty(v) ? null : v.Length > k ? v[..k] : v;
            foreach (var it in body.items.Take(1000))
            {
                db.ActivityLogs.Add(new ActivityLog { Ts = it.ts.ToUniversalTime(), Source = "HHT", UserId = p.User.UserId, PlantCode = p.Plant, DeviceId = Cut(body.device_id, 60),
                    Action = Cut(it.action, 60) ?? "?", Entity = "device", Ref = Cut(it.@ref, 80), Status = 0, Result = Cut(it.result, 300), Detail = Cut(it.detail, 4000), AppVersion = Cut(body.app_version, 15) });
                n++;
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { accepted = n });
        });
    }
}
