using System.Globalization;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Reports;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>Reports and the management dashboard - same routes as reports.py / dashboard.py. Developed by RYZ Systems</summary>
public static class ReportEndpoints
{
    static void Rep(Principal p) { if (!(p.Has("REPORTS_PLANT") || p.Has("REPORTS_ALL"))) throw new ApiError(403, "Reports permission required"); }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");
        g.MapGet("/reports/availability", async (string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        { var p = await auth.Current(ctx); Rep(p); return Results.Ok(await r.Availability(p.ScopePlant(plant))); });
        g.MapGet("/reports/customer-holding", async (string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        { var p = await auth.Current(ctx); Rep(p); return Results.Ok(await r.Holding(p.ScopePlant(plant))); });
        g.MapGet("/reports/overdue", async (string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        { var p = await auth.Current(ctx); Rep(p); return Results.Ok(await r.Overdue(p.ScopePlant(plant))); });
        g.MapGet("/reports/pallet-history/{pallet_no}", async (string pallet_no, HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var pal = await ld.Resolve(pallet_no) ?? throw new ApiError(404, "Pallet not found");
            if (p.Plant != null && pal.LocationPlant != p.Plant) p.RequirePlant(pal.HomePlant);
            return Results.Ok((await db.PalletHistory.Where(h => h.PalletNo == pal.PalletNo).OrderBy(h => h.Ts).ToListAsync()).Select(Row.Of));
        });
        g.MapGet("/reports/plant-position", async (string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            return Results.Ok(await r.PlantPosition(p.ScopePlant(plant) ?? throw new ApiError(400, "Select a plant")));
        });
        g.MapGet("/reports/live", async (string? plant, int? after_id, int? limit, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var q = db.PalletHistory.Where(h => h.Id > (after_id ?? 0)); var pl = p.ScopePlant(plant);
            if (pl != null) q = q.Where(h => h.PlantCode == pl);
            var rows = await q.OrderByDescending(h => h.Id).Take(Math.Clamp(limit ?? 200, 1, 500)).ToListAsync();
            return Results.Ok(rows.Select(r => new { id = r.Id, ts = r.Ts, pallet_no = r.PalletNo, @event = r.EventType, from = r.FromStatus, to = r.ToStatus,
                plant = r.PlantCode, customer = r.CustomerCode, @ref = r.RefDoc, user = r.UserId, device = r.DeviceId, remarks = r.Remarks }));
        });
        g.MapPost("/reports/integration/retry", async (HttpContext ctx, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            return Results.Ok(await AssetTrack.Api.Integration.RetryJob.RunOnce(ctx.RequestServices));
        });
        g.MapGet("/reports/export/pallets.xlsx", async (string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var (data, file) = await r.Export("pallets", p.ScopePlant(plant));
            return Results.File(data, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "pallets.xlsx");
        });
        g.MapGet("/dashboard", async (string? plant, int? weeks, HttpContext ctx, AuthService auth, ReportService r) =>
        { var p = await auth.Current(ctx); Rep(p); return Results.Ok(await r.Dashboard(p.ScopePlant(plant), weeks ?? 12)); });
        g.MapGet("/reports/export/{file}", async (string file, string? plant, HttpContext ctx, AuthService auth, ReportService r) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            if (!file.EndsWith(".xlsx")) throw new ApiError(404, "Not found");
            var (data, name) = await r.Export(file[..^5], p.ScopePlant(plant));
            return Results.File(data, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name);
        });
        g.MapGet("/reports/daily-exceptions", async (string? plant, string? date, HttpContext ctx, AuthService auth, ReportService r) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var pl = p.ScopePlant(plant) ?? throw new ApiError(400, "Select a plant");
            DateTime day;
            if (date is null) day = DateTime.UtcNow.Date;
            else if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) throw new ApiError(400, "date must be YYYY-MM-DD");
            return Results.Content(await r.DailyExceptions(pl, day, p.User.UserId), "text/html; charset=utf-8");
        });
    }
}
