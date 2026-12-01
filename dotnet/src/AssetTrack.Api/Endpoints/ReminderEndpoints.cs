using AssetTrack.Api.Data;
using AssetTrack.Api.Reports;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>Customer reminder / escalation mails: preview, run now, log - same routes as the Python server. Developed by RYZ Systems</summary>
public static class ReminderEndpoints
{
    static void Rep(Principal p) { if (!(p.Has("REPORTS_PLANT") || p.Has("REPORTS_ALL"))) throw new ApiError(403, "Reports permission required"); }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/reminders");
        g.MapGet("", async (string? plant, HttpContext ctx, AppDb db, AuthService auth, Reminders r) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var items = await r.Build(p.ScopePlant(plant));
            return Results.Ok(new
            {
                smtp = new { configured = r.Configured, host = r.Host, sender = r.Sender, run_hour = r.RunHour },
                last_run = (await db.Settings.FindAsync("reminders_last_run"))?.Value,
                items = items.Select(i => new { plant = i.Plant, customer = i.Customer, name = i.Name, limit = i.Limit, every = i.Every, to = i.To, cc = i.Cc, kind = i.Kind,
                    overdue = i.OverdueN, total = i.Total, last_sent = i.LastSent, due = i.Due, contact = i.Contact, subject = i.Subject,
                    pallet_list = i.Pallets.Where(x => x.Overdue).Select(x => x.PalletNo).Take(50) }),
            });
        });
        g.MapGet("/preview/{plant}/{customer}", async (string plant, string customer, HttpContext ctx, AuthService auth, Reminders r) =>
        {
            var p = await auth.Current(ctx); Rep(p); p.RequirePlant(plant);
            var i = (await r.Build(plant, force: true)).FirstOrDefault(x => x.Customer == customer) ?? throw new ApiError(404, "Nothing due for this customer");
            return Results.Content(Reminders.Render(i), "text/html; charset=utf-8");
        });
        g.MapPost("/run", async (string? plant, bool? force, HttpContext ctx, AppDb db, AuthService auth, Reminders r) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("INTEGRATION_CONFIG") || p.Has("PLANT_USERS_ADMIN") || p.Has("LOGISTICS_APPROVE"))) throw new ApiError(403, "Admin / logistics permission required");
            var pl = p.ScopePlant(plant);
            var res = await r.Run(pl, force ?? false);
            auth.Audit(p, "REMINDERS_RUN", "reminders", pl ?? "ALL", ctx, pl, newValue: res); await db.SaveChangesAsync();
            return Results.Ok(res);
        });
        g.MapGet("/log", async (string? plant, int? limit, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Rep(p); var pl = p.ScopePlant(plant);
            var q = db.EmailLogs.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl);
            return Results.Ok((await q.OrderByDescending(x => x.Ts).Take(Math.Clamp(limit ?? 200, 1, 1000)).ToListAsync()).Select(Row.Of));
        });
        g.MapGet("/log/{id:int}", async (int id, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var x = await db.EmailLogs.FindAsync(id) ?? throw new ApiError(404, "Not found");
            if (x.PlantCode != null) p.RequirePlant(x.PlantCode);
            return Results.Content(x.Body ?? "<p>(no body)</p>", "text/html; charset=utf-8");
        });
    }
}
