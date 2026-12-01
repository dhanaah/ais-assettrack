using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record TagAssignIn(string tag_no, string reason = "ASSIGN");
public record StatusIn(string status, string? remarks = null, string? supervisor_pin = null);
public record BatchIn(string batch_no, string plant_code, int tag_from, int tag_to, string? vendor = null, DateTime? received_date = null, string? notes = null);

/// <summary>Tag master (batches, tags, history, stock) and manual pallet status / tag assignment - same routes as the Python
/// server (masters.py, reports.py). Developed by RYZ Systems</summary>
public static class TagEndpoints
{
    static void Rep(Principal p) { if (!(p.Has("REPORTS_PLANT") || p.Has("REPORTS_ALL"))) throw new ApiError(403, "Reports permission required"); }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");
        g.MapPost("/pallets/{pallet_no}/assign-tag", async (string pallet_no, TagAssignIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var pal = await db.Pallets.FindAsync(pallet_no) ?? throw new ApiError(404, "Pallet not found");
            await PalletRules.AssignTag(db, pal, body.tag_no.Trim(), p.User.UserId, body.reason);
            auth.Audit(p, "TAG_ASSIGN", "pallet", pallet_no, ctx, pal.HomePlant, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(pal));
        });

        g.MapPost("/pallets/{pallet_no}/status", async (string pallet_no, StatusIn body, HttpContext ctx, AppDb db, AuthService auth, GateOut gate) =>
        {
            var p = await auth.Current(ctx);
            var pal = await db.Pallets.FindAsync(pallet_no) ?? throw new ApiError(404, "Pallet not found");
            p.RequirePlant(pal.HomePlant);
            var to = body.status.Trim().ToUpperInvariant();
            if (to != "DISCONTINUED") p.RequireHht();          // physical changes are HHT transactions; discontinuing is a master action
            if (to == "DISCONTINUED")
            {
                p.Require("DISCONTINUE_PALLET");
                if (string.IsNullOrEmpty(body.supervisor_pin) || await gate.VerifyPin(pal.HomePlant, body.supervisor_pin) is null)
                    throw new ApiError(403, "Supervisor PIN required to discontinue a pallet");
            }
            else if (to is "DAMAGED" or "UNDER_REPAIR" or "AVAILABLE")
            {
                if (!(p.Has("DAMAGE_MARK") || p.Has("GLOBAL_MASTERS"))) throw new ApiError(403, "DAMAGE_MARK permission required");
                if (to == "AVAILABLE" && pal.Status is not ("DAMAGED" or "UNDER_REPAIR" or "AVAILABLE"))
                    throw new ApiError(400, $"{pal.PalletNo} is {pal.Status} - it becomes AVAILABLE by the Gate-In / Yard scan, not by hand");
            }
            else throw new ApiError(400, "Only DAMAGED / UNDER_REPAIR / AVAILABLE / DISCONTINUED can be set manually");
            PalletRules.Move(db, pal, to, "MANUAL_STATUS", p.User.UserId, plant: pal.LocationPlant ?? pal.HomePlant, remarks: body.remarks);
            auth.Audit(p, "PALLET_STATUS", "pallet", pallet_no, ctx, pal.HomePlant, newValue: new { body.status, body.remarks });
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(pal));
        });

        g.MapGet("/tag-batches", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var q = db.TagBatches.AsQueryable();
            if (p.Plant != null) q = q.Where(b => b.PlantCode == p.Plant);
            var batches = await q.OrderBy(b => b.PlantCode).ThenBy(b => b.BatchNo).ToListAsync();
            var nos = batches.Select(b => b.BatchNo).ToList();
            var counts = (await db.Tags.Where(t => t.BatchNo != null && nos.Contains(t.BatchNo)).GroupBy(t => new { t.BatchNo, t.Status })
                .Select(x => new { x.Key.BatchNo, x.Key.Status, N = x.Count() }).ToListAsync());
            return Results.Ok(batches.Select(b =>
            {
                var d = Row.Of(b);
                d["counts"] = counts.Where(c => c.BatchNo == b.BatchNo).ToDictionary(c => c.Status, c => c.N);
                return d;
            }));
        });

        g.MapPost("/tag-batches", async (BatchIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("TAG_SERIES");
            var plant = await db.Plants.FindAsync(body.plant_code.Trim().ToUpperInvariant()) ?? throw new ApiError(400, "Unknown plant");
            p.RequirePlant(plant.Code);
            if (body.tag_to < body.tag_from || body.tag_to - body.tag_from > 10000) throw new ApiError(400, "Bad range (max 10,000 tags per batch)");
            if (plant.TagFrom is { } tf && plant.TagTo is { } tt && (body.tag_from < tf || body.tag_to > tt)) throw new ApiError(400, $"Range outside plant series {tf}-{tt}");
            if (await db.TagBatches.FindAsync(body.batch_no) != null) throw new ApiError(400, "Batch exists");
            var range = Enumerable.Range(body.tag_from, body.tag_to - body.tag_from + 1).Select(i => i.ToString()).ToList();
            var existing = 0;
            foreach (var chunk in range.Chunk(1000)) existing += await db.Tags.CountAsync(t => chunk.Contains(t.TagNo));   // 2008 R2: parameter limit
            if (existing > 0) throw new ApiError(400, $"{existing} tags of this range already exist");
            var b = new TagBatch { BatchNo = body.batch_no, PlantCode = plant.Code, TagFrom = body.tag_from, TagTo = body.tag_to, Vendor = body.vendor,
                ReceivedDate = body.received_date, ReceivedBy = p.User.UserId, Notes = body.notes };
            db.TagBatches.Add(b);
            db.Tags.AddRange(range.Select(n => new Tag { TagNo = n, PlantCode = plant.Code, BatchNo = b.BatchNo }));
            auth.Audit(p, "TAG_BATCH_CREATE", "tag_batch", body.batch_no, ctx, plant.Code, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(b));
        });

        g.MapGet("/tags/{tag_no}", async (string tag_no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            await auth.Current(ctx);
            return Results.Ok(Row.Of(await db.Tags.FindAsync(tag_no) ?? throw new ApiError(404, "Tag not found")));
        });

        g.MapGet("/reports/tag-history", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var pl = p.ScopePlant(plant);
            var q = from t in db.TagHistory join pal in db.Pallets on t.PalletNo equals pal.PalletNo select new { t, pal.HomePlant };
            if (pl != null) q = q.Where(x => x.HomePlant == pl);
            var rows = await q.OrderByDescending(x => x.t.Ts).Take(1000).ToListAsync();
            return Results.Ok(rows.Select(x => new { pallet_no = x.t.PalletNo, ts = x.t.Ts, old_tag = x.t.OldTag, new_tag = x.t.NewTag, reason = x.t.Reason, user = x.t.UserId, plant = x.HomePlant }));
        });

        g.MapGet("/reports/tag-stock", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); Rep(p);
            var pl = p.ScopePlant(plant);
            var q = db.Tags.AsQueryable();
            if (pl != null) q = q.Where(t => t.PlantCode == pl);
            var rows = await q.GroupBy(t => new { t.PlantCode, t.Status }).Select(x => new { x.Key.PlantCode, x.Key.Status, N = x.Count() }).ToListAsync();
            return Results.Ok(rows.GroupBy(r => r.PlantCode).ToDictionary(x => x.Key, x => x.ToDictionary(r => r.Status, r => r.N)));
        });
    }
}
