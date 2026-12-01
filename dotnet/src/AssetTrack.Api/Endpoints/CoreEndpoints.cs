using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>Health and plants (first masters). Developed by RYZ Systems</summary>
public static class CoreEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/health", async (AppDb db, ServerOptions opt) =>
        {
            bool ok;
            try { await db.Plants.Take(1).ToListAsync(); ok = true; } catch { ok = false; }
            return Results.Ok(new
            {
                app = "AIS AssetTrack", version = Program.Version, developer = Program.Developer, db = ok ? "ok" : "error",
                engine = ".NET " + Environment.Version, min_client = opt.MinClient, picklist_source = opt.PicklistSource
            });
        });

        app.MapGet("/api/v1/plants", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var q = db.Plants.AsQueryable();
            if (p.Plant != null) q = q.Where(x => x.Code == p.Plant);
            return Results.Ok(await q.OrderBy(x => x.Code).Select(x => new
            {
                code = x.Code, name = x.Name, city = x.City, state = x.State, gstin = x.Gstin, address = x.Address,
                active = x.Active != false, from_bench = x.FromBench == true, holding_days_default = x.HoldingDaysDefault
            }).ToListAsync());
        });
    }
}
