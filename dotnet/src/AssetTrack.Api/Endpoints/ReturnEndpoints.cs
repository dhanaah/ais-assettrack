using AssetTrack.Api.Data;
using AssetTrack.Api.Returns;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>Return slips and the IN-gate register - same routes as the Python server. Developed by RYZ Systems</summary>
public record DocMatchIn(string customer_code, string text);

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

        // exception line accepted by the plant (as Python resolve_line)
        g.MapPost("/slips/{no}/resolve/{pallet_no}", async (string no, string pallet_no, string? remarks, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("RECONCILE_CLOSE");
            var l = await db.ReturnSlipLines.FirstOrDefaultAsync(x => x.SlipNo == no && x.PalletNo == pallet_no) ?? throw new ApiError(404, "Line not found");
            if (await db.ReturnSlips.FindAsync(no) is { } sl) p.RequirePlant(sl.PlantCode);
            l.Resolved = true;
            auth.Audit(p, "EXCEPTION_RESOLVE", "slip_line", $"{no}/{pallet_no}", ctx, newValue: new { remarks });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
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

        g.MapPost("/slips/doc-match", async (DocMatchIn body, HttpContext ctx, AuthService auth, DocRead dr) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.Require("RETURN_SLIP_B");
            return Results.Ok(await dr.Match(p.Plant ?? throw new ApiError(400, "Plant user required"), body.customer_code, body.text));
        });

        g.MapPost("/slips/doc-read", async (HttpContext ctx, AuthService auth, DocRead dr) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.Require("RETURN_SLIP_B");
            var form = await ctx.Request.ReadFormAsync();
            byte[]? img = null;
            if (form.Files["file"] is { Length: > 0 and < 8_000_000 } f) { using var ms = new MemoryStream(); await f.CopyToAsync(ms); img = ms.ToArray(); }
            return Results.Ok(await dr.Read(p.Plant ?? throw new ApiError(400, "Plant user required"), form["customer_code"].ToString(), form["device_text"].ToString(), img));
        }).DisableAntiforgery();

        g.MapPost("/slips/{no}/doc-photo", async (string no, HttpContext ctx, AppDb db, AuthService auth, IWebHostEnvironment env) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.Require("RETURN_SLIP_B");
            var sl = await db.ReturnSlips.FindAsync(no) ?? throw new ApiError(404, "Slip not found");
            p.RequirePlant(sl.PlantCode);
            var f = (await ctx.Request.ReadFormAsync()).Files["file"] ?? throw new ApiError(400, "file required");
            if (f.Length > 8_000_000) throw new ApiError(400, "Photo too large");
            var photos = System.Text.Json.JsonSerializer.Deserialize<List<string>>(sl.DocPhotos ?? "[]")!;
            if (photos.Count >= 10) throw new ApiError(400, "10 photos already kept for this slip");
            var dir = Path.Combine(env.ContentRootPath, "slip_docs"); Directory.CreateDirectory(dir);
            var name = $"{System.Text.RegularExpressions.Regex.Replace(no, "[^A-Za-z0-9]+", "_")}_{photos.Count + 1}.jpg";
            await using (var fs = File.Create(Path.Combine(dir, name))) await f.CopyToAsync(fs);
            photos.Add(name); sl.DocPhotos = System.Text.Json.JsonSerializer.Serialize(photos);
            auth.Audit(p, "SLIP_DOC_PHOTO", "slip", no, ctx, sl.PlantCode, newValue: new { file = name, bytes = f.Length });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, photos = photos.Count });
        }).DisableAntiforgery();

        g.MapGet("/slips/{no}/doc-photo/{i:int}", async (string no, int i, HttpContext ctx, AppDb db, AuthService auth, IWebHostEnvironment env) =>
        {
            var p = await auth.Current(ctx);
            var sl = await db.ReturnSlips.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(sl.PlantCode);
            var photos = System.Text.Json.JsonSerializer.Deserialize<List<string>>(sl.DocPhotos ?? "[]")!;
            if (i < 1 || i > photos.Count) throw new ApiError(404, "No such photo");
            var fp = Path.Combine(env.ContentRootPath, "slip_docs", photos[i - 1]);
            if (!File.Exists(fp)) throw new ApiError(404, "Photo file missing on the server (moved or cleaned up)");
            return Results.File(await File.ReadAllBytesAsync(fp), "image/jpeg");
        });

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
