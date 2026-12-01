using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

/// <summary>GCS inbox upload and loading records. Developed by RYZ Systems</summary>
public static class GcsEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapPost("/gcs-inbox/upload", async (HttpContext ctx, AppDb db, AuthService auth, GcsApply gcs) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("INTEGRATION_CONFIG") || p.Has("LOGISTICS_APPROVE") || p.Has("CHALLAN_REQUEST"))) throw new ApiError(403, "Not allowed");
            if (!ctx.Request.HasFormContentType) throw new ApiError(400, "file required");
            var form = await ctx.Request.ReadFormAsync();
            var f = form.Files.GetFile("file") ?? throw new ApiError(400, "file required");
            var plant = p.Plant ?? (form["plant"].ToString() ?? "").ToUpperInvariant();
            if (plant.Length == 0) throw new ApiError(400, "plant required");
            using var ms = new MemoryStream(); await f.CopyToAsync(ms);
            var outp = new Dictionary<string, int> { ["created"] = 0, ["updated"] = 0, ["skipped"] = 0, ["cancelled"] = 0 };
            var list = new List<string?>();
            List<Dictionary<string, string>> rows;
            try { rows = GcsReader.ParseFile(f.FileName, ms.ToArray()); } catch (Exception e) { throw new ApiError(400, $"Cannot read {f.FileName}: {e.Message}"); }
            foreach (var (head, items) in GcsReader.GroupRows(rows))
            {
                var (what, k) = await gcs.Apply(plant, head, f.FileName, items);
                outp[what]++;
                if (k != null) list.Add(k.GcsNo);
                await db.SaveChangesAsync();
            }
            auth.Audit(p, "GCS_UPLOAD", "settings", "gcs-inbox", ctx, newValue: new { file = f.FileName, outp });
            await db.SaveChangesAsync();
            return Results.Ok(new { created = outp["created"], updated = outp["updated"], skipped = outp["skipped"], cancelled = outp["cancelled"], gcs = list });
        }).DisableAntiforgery();

        g.MapGet("/picklists/{no}", async (string no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Pick list not found");
            p.RequirePlant(k.PlantCode);
            var d = Row.Of(k);
            d["items"] = (await db.PickListItems.Where(x => x.PicklistNo == no).OrderBy(x => x.LineNo).ToListAsync()).Select(Row.Of);
            d["gcs_lpns"] = (await db.GcsLpns.Where(x => x.PicklistNo == no).OrderBy(x => x.Id).ToListAsync()).Select(Row.Of);
            return Results.Ok(d);
        });
    }
}
