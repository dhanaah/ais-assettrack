using AssetTrack.Api.Data;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record PdiIn(string scanned, string result = "OK", string? remarks = null);

/// <summary>QA / PDI of FG part pick lists and the EBS sub-inventory transactions - same routes as parts.py. Developed by RYZ Systems</summary>
public static class PartPdiEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapGet("/picklists/{no}/lpns", async (string no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            var rows = await db.PickListLpns.Where(x => x.PicklistNo == no).ToListAsync();
            var txns = await db.LpnTxns.Where(x => x.PicklistNo == no).OrderByDescending(x => x.CreatedAt).ToListAsync();
            var reserved = await db.Lpns.Where(x => x.ReservedFor == no && x.Status == "RESERVED").ToListAsync();
            return Results.Ok(new { picklist = Row.Of(k), lpns = rows.Select(Row.Of), reserved = reserved.Select(Row.Of), txns = txns.Select(Row.Of),
                picked_qty = rows.Where(r => r.PdiResult is null or "OK").Sum(r => r.Qty) });
        });

        g.MapPost("/picklists/{no}/pdi", async (string no, PdiIn body, HttpContext ctx, AppDb db, AuthService auth, Pdi pdi) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.RequireAny("PDI_CHECK", "PACK_PDI");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            var (msg, alerts) = await pdi.Mark(k, body.scanned, body.result, body.remarks, p.User.UserId, ctx.Request.Headers["x-device-id"].ToString());
            auth.Audit(p, "PDI_MARK", "picklist", no, ctx, k.PlantCode, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(new { message = msg, alerts });
        });

        g.MapPost("/picklists/{no}/pdi-complete", async (string no, HttpContext ctx, AppDb db, AuthService auth, Pdi pdi) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.RequireAny("PDI_CHECK", "PACK_PDI");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            var res = await pdi.Complete(k, p.User.UserId);
            auth.Audit(p, "PDI_COMPLETE", "picklist", no, ctx, k.PlantCode, newValue: res);
            await db.SaveChangesAsync();
            var d = Row.Of(k); foreach (var (key, v) in res) d[key] = v;
            return Results.Ok(d);
        });

        g.MapGet("/lpn-txns", async (string? plant, string? status, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.LpnTxns.AsQueryable();
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (status != null) { var st = status.Split(','); q = q.Where(x => st.Contains(x.Status)); }
            return Results.Ok((await q.OrderByDescending(x => x.CreatedAt).Take(1000).ToListAsync()).Select(Row.Of));
        });

        g.MapPost("/lpn-txns/retry", async (HttpContext ctx, AuthService auth, Pdi pdi) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            return Results.Ok(await pdi.ProcessTxns());
        });
    }
}
