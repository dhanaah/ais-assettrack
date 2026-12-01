using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record LoadIn(string scanned);

/// <summary>HHT vehicle loading. Developed by RYZ Systems</summary>
public static class LoadingEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");
        string[] done = ["DISPATCHED", "CANCELLED", "CLOSED", "LINKED"];

        g.MapGet("/loading", async (HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var p = await auth.Current(ctx); p.RequireHht("VEHICLE_LOAD");
            var outp = new List<Dictionary<string, object?>>();
            foreach (var k in await db.PickLists.Where(x => x.PlantCode == p.Plant && (x.DispatchType == "CUSTOMER" || x.DispatchType == "STOCK_TRANSFER") && !done.Contains(x.Status))
                                                .OrderByDescending(x => x.CreatedAt).Take(200).ToListAsync())
            {
                if (k.LoadPoint == "YARD") continue;
                var r = await ld.Row(k);
                var pending = k.Status == "OPEN" || (int)r["total"]! > 0 && (int)r["loaded"]! < (int)r["total"]!;
                if (pending && ((int)r["total"]! > 0 || k.Status == "OPEN" && k.Source == "GCS")) outp.Add(r);
            }
            return Results.Ok(outp);
        });

        g.MapPost("/picklists/{no}/load", async (string no, LoadIn body, HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var p = await auth.Current(ctx); p.RequireHht("VEHICLE_LOAD");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            return Results.Ok(await ld.Load(k, body.scanned, p, ctx, auth));
        });

        g.MapPost("/picklists/{no}/confirm", async (string no, HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var p = await auth.Current(ctx); p.RequireHht();
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            p.RequireAny("DOCK_SCAN", "VEHICLE_LOAD");
            return Results.Ok(await ld.Finish(k, p, ctx, auth));
        });
    }
}
