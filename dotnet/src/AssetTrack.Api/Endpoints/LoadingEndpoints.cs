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

        g.MapPost("/gate-out/scan", async (GateOutIn body, HttpContext ctx, AuthService auth, GateOut go) =>
        {
            var p = await auth.Current(ctx); p.RequireHht("OUT_GATE_SCAN");
            return Results.Ok(await go.Scan(body, p, ctx, auth));
        });

        g.MapPost("/picklists/{no}/gate-out", async (string no, GateOutIn body, HttpContext ctx, AppDb db, AuthService auth, GateOut go) =>
        {
            var p = await auth.Current(ctx); p.RequireHht("OUT_GATE_SCAN");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            return Results.Ok(await go.Out(k, body, p, ctx, auth));
        });

        // gate pass PDF: with the OUT-gate QR only when loading is finished (APPROVED / DISPATCHED / CLOSED, or LINKED to a finished trip)
        g.MapGet("/picklists/{no}/gcs.pdf", async (string no, HttpContext ctx, AppDb db, AuthService auth, Loading ld, AssetTrack.Api.Documents.GatePassPdf pdf) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no);
            if (k?.GcsNo is null) throw new ApiError(404, "GCS not found");
            p.RequirePlant(k.PlantCode);
            string[] doneSt = ["APPROVED", "DISPATCHED", "CLOSED"];
            var ok = doneSt.Contains(k.Status) || k.Status == "LINKED" && k.LinkedPicklist != null && await db.PickLists.FindAsync(k.LinkedPicklist) is { } t && doneSt.Contains(t.Status);
            var n = await db.PickListLines.CountAsync(x => x.PicklistNo == no);
            var data = await pdf.Build(k, p.User, ok ? ld.GcsQr(k, n) : null);
            var name = $"GCS_{k.GcsNo.Replace("/", "-")}{(ok ? "" : "_PREVIEW")}.pdf";
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(data, "application/pdf", name, enableRangeProcessing: false);
        });

        g.MapGet("/picklists/{no}/challan.pdf", async (string no, int? copies, HttpContext ctx, AppDb db, AuthService auth, AssetTrack.Api.Documents.ChallanPdf pdf) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            var data = await pdf.Build(k, p.User, copies);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(data, "application/pdf", k.ChallanNo is null ? $"Challan_{no}_PREVIEW.pdf" : $"Challan_{k.ChallanNo.Replace("/", "-")}.pdf", enableRangeProcessing: false);
        });

        g.MapGet("/picklists/{no}/pdi-sheet.pdf", async (string no, HttpContext ctx, AppDb db, AuthService auth, AssetTrack.Api.Documents.PdiSheetPdf pdf) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            var data = await pdf.Build(k);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(data, "application/pdf", $"PDI_sheet_{no}.pdf", enableRangeProcessing: false);
        });

        g.MapPost("/picklists/{no}/gcs-print", async (string no, HttpContext ctx, AppDb db, AuthService auth, Loading ld, AssetTrack.Api.Documents.PlantPrinter printer) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no);
            if (k?.GcsNo is null) throw new ApiError(404, "GCS not found");
            p.RequirePlant(k.PlantCode);
            p.RequireAny("OUT_GATE_SCAN", "DOCK_SCAN", "LOGISTICS_APPROVE", "CHALLAN_REQUEST");
            string[] doneSt = ["APPROVED", "DISPATCHED", "CLOSED"];
            var ok = doneSt.Contains(k.Status) || k.Status == "LINKED" && k.LinkedPicklist != null && await db.PickLists.FindAsync(k.LinkedPicklist) is { } t && doneSt.Contains(t.Status);
            if (!ok) throw new ApiError(400, $"GCS {k.GcsNo} is {k.Status} - loading not finished, no gate pass with QR to print (use GCS (no QR) for a preview)");
            var n = await db.PickListLines.CountAsync(x => x.PicklistNo == no);
            var plant = (await db.Plants.FindAsync(k.PlantCode))!;
            var res = new Dictionary<string, object?>
            {
                ["pdf"] = Path.GetFileName(printer.GcsPath(k)), ["challan_pdf"] = k.ChallanNo is null ? null : Path.GetFileName(printer.ChallanPath(k)),
                ["print"] = printer.Queue(no, p.User.Id, ld.GcsQr(k, n), plant),
            };
            auth.Audit(p, "GCS_REPRINT", "picklist", no, ctx, newValue: res); await db.SaveChangesAsync();
            return Results.Ok(res);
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
