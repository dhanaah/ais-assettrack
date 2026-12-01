using AssetTrack.Api.Data;
using AssetTrack.Api.Returns;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>Return slips and the IN-gate register - same routes as the Python server. Developed by RYZ Systems</summary>
public static class ReturnEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapGet("/slips", async (string? status, string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.ReturnSlips.AsQueryable();
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (status != null) q = q.Where(x => x.Status == status);
            return Results.Ok((await q.OrderByDescending(x => x.CreatedAt).Take(500).ToListAsync()).Select(Row.Of));
        });

        g.MapGet("/slips/{no}", async (string no, HttpContext ctx, AppDb db, AuthService auth, Slips slips) =>
        {
            var p = await auth.Current(ctx);
            var sl = await db.ReturnSlips.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(sl.PlantCode);
            var lines = await db.ReturnSlipLines.Where(x => x.SlipNo == no).ToListAsync();
            return Results.Ok(new { slip = Row.Of(sl), lines = lines.Select(Row.Of), doc = await slips.DocCompare(sl) });
        });

        g.MapPost("/slips", async (SlipIn body, HttpContext ctx, AuthService auth, Slips slips) =>
            Results.Ok(await slips.Create(body, await auth.Current(ctx), ctx)));

        g.MapGet("/gate-entries", async (string? plant, int? days, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 366));
            var q = db.GateEntries.Where(x => x.CreatedAt >= since);
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            var ges = await q.OrderByDescending(x => x.CreatedAt).Take(2000).ToListAsync();
            var refs = ges.Where(x => x.Kind != "CHALLAN").Select(x => x.RefNo).ToList();
            var st = await db.ReturnSlips.Where(x => refs.Contains(x.SlipNo)).ToDictionaryAsync(x => x.SlipNo, x => x.Status);
            return Results.Ok(ges.Select(x =>
            {
                var r = Row.Of(x);
                r["yard_status"] = x.Kind == "CHALLAN" ? (x.YardClosedAt != null ? "CLOSED" : "AT GATE / YARD") : st.GetValueOrDefault(x.RefNo, "-");
                return r;
            }));
        });

        // {**no}: other-plant challans like "PUN/00009" contain "/"
        g.MapPost("/slips/{**no}", async (string no, HttpContext ctx, AuthService auth, Slips slips, AppDb db) =>
        {
            var p = await auth.Current(ctx);
            if (no.EndsWith("/gate-in"))
            {
                var body = ctx.Request.ContentLength > 0 ? await ctx.Request.ReadFromJsonAsync<GateInIn>() : null;
                return Results.Ok(await slips.GateIn(no[..^"/gate-in".Length], body, p, ctx));
            }
            if (no.EndsWith("/close"))
            {
                var body = (ctx.Request.ContentLength > 0 ? await ctx.Request.ReadFromJsonAsync<CloseIn>() : null) ?? new CloseIn();
                return Results.Ok(await slips.Close(no[..^"/close".Length], body, p, ctx));
            }
            var m = System.Text.RegularExpressions.Regex.Match(no, @"^(?<s>[^/]+)/resolve/(?<p>[^/]+)$");
            if (m.Success)
            {
                p.Require("RECONCILE_CLOSE");
                var l = await db.ReturnSlipLines.FirstOrDefaultAsync(x => x.SlipNo == m.Groups["s"].Value && x.PalletNo == m.Groups["p"].Value) ?? throw new ApiError(404, "Line not found");
                l.Resolved = true;
                auth.Audit(p, "EXCEPTION_RESOLVE", "slip_line", $"{l.SlipNo}/{l.PalletNo}", ctx, newValue: new { remarks = ctx.Request.Query["remarks"].ToString() });
                await db.SaveChangesAsync();
                return Results.Ok(new { ok = true });
            }
            throw new ApiError(404, "Not found");
        });
    }
}
