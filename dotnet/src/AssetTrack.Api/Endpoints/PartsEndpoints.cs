using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Integration;
using AssetTrack.Api.Parts;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record BlanketIn(int? id, string plant_code, string customer_code, string part_no, string blanket_no, string po_number, int schedule_qty,
    string? customer_part_no = null, DateTime? valid_from = null, DateTime? valid_to = null, string dispatch_type = "CUSTOMER", string? to_plant = null, bool active = true, string? notes = null);
public record SubInvIn(int? id, string plant_code, string ok_subinv, string? customer_code = null, string? part_no = null, string? ok_locator = null, string? reject_subinv = null, bool active = true);
public record ReleaseIn(string supervisor_pin, string reason);
public record ResolveIn(string resolution);

/// <summary>FG parts masters and stock: blanket orders, sub-inventory rules, WMS stock, LPNs, reservations, missed scans - same routes as
/// parts.py. Developed by RYZ Systems</summary>
public static class PartsEndpoints
{
    static string PlantOf(Principal p, string? plant)
    {
        var pl = p.Plant ?? plant ?? throw new ApiError(400, "plant required");
        p.RequirePlant(pl); return pl;
    }
    static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        // ---------------------------------------------------------------- blanket orders
        g.MapGet("/blankets", async (string? plant, string? customer, string? part, bool? active_only, HttpContext ctx, AppDb db, AuthService auth, Wms wms) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.BlanketOrders.AsQueryable();
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (customer != null) q = q.Where(x => x.CustomerCode == customer);
            if (part != null) q = q.Where(x => x.PartNo.Contains(part));
            if (active_only == true) q = q.Where(x => x.Active);
            var o = new List<Dictionary<string, object?>>();
            foreach (var b in await q.OrderBy(x => x.CustomerCode).ThenBy(x => x.PartNo).Take(2000).ToListAsync())
            {
                var d = Row.Of(b); d["open_qty"] = await wms.BlanketOpenQty(b);
                d["free_stock"] = await db.Lpns.Where(l => l.PlantCode == b.PlantCode && l.PartNo == b.PartNo && l.Status == "AVAILABLE").SumAsync(l => (int?)l.Qty) ?? 0;
                o.Add(d);
            }
            return Results.Ok(o);
        });

        g.MapPost("/blankets", async (BlanketIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("BLANKET_MASTER"); p.RequirePlant(body.plant_code);
            var dt = body.dispatch_type.ToUpperInvariant();
            if (dt is not ("CUSTOMER" or "STOCK_TRANSFER")) throw new ApiError(400, "dispatch_type CUSTOMER or STOCK_TRANSFER");
            if (dt == "STOCK_TRANSFER" && string.IsNullOrEmpty(body.to_plant)) throw new ApiError(400, "to_plant required for stock transfer");
            var b = body.id is { } id ? await db.BlanketOrders.FindAsync(id)
                  : await db.BlanketOrders.FirstOrDefaultAsync(x => x.PlantCode == body.plant_code && x.CustomerCode == body.customer_code && x.PartNo == body.part_no && x.PoNumber == body.po_number);
            var old = b is null ? null : Row.Of(b);
            if (b is null) { b = new BlanketOrder(); db.BlanketOrders.Add(b); }
            (b.PlantCode, b.CustomerCode, b.PartNo, b.CustomerPartNo, b.BlanketNo, b.PoNumber, b.ScheduleQty) = (body.plant_code, body.customer_code, body.part_no, body.customer_part_no, body.blanket_no, body.po_number, body.schedule_qty);
            (b.ValidFrom, b.ValidTo, b.DispatchType, b.ToPlant, b.Active, b.Notes) = (body.valid_from, body.valid_to, dt, body.to_plant, body.active, body.notes);
            if (b.ScheduleQty < b.ReleasedQty) throw new ApiError(400, $"Schedule qty below already released {b.ReleasedQty}");
            auth.Audit(p, "BLANKET_SAVE", "blanket", $"{b.BlanketNo}/{b.PartNo}", ctx, b.PlantCode, old, body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(b));
        });

        // ---------------------------------------------------------------- sub-inventory rules
        g.MapGet("/subinv-rules", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.SubInvRules.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl);
            return Results.Ok((await q.ToListAsync()).Select(Row.Of));
        });

        g.MapPost("/subinv-rules", async (SubInvIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("BLANKET_MASTER"); p.RequirePlant(body.plant_code);
            var r = body.id is { } id ? await db.SubInvRules.FindAsync(id) : null;
            if (r is null) { r = new SubInvRule(); db.SubInvRules.Add(r); }
            (r.PlantCode, r.CustomerCode, r.PartNo, r.OkSubinv, r.OkLocator, r.RejectSubinv, r.Active) =
                (body.plant_code, Nz(body.customer_code), Nz(body.part_no), body.ok_subinv, Nz(body.ok_locator), Nz(body.reject_subinv), body.active);
            auth.Audit(p, "SUBINV_RULE_SAVE", "subinv_rule", body.id?.ToString() ?? "new", ctx, body.plant_code, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(r));
        });

        // ---------------------------------------------------------------- WMS stock
        g.MapGet("/wms/status", async (string? plant, HttpContext ctx, AppDb db, AuthService auth, Wms wms) =>
        {
            var p = await auth.Current(ctx);
            if (p.Plant != null || plant != null) return Results.Ok(await wms.Status(PlantOf(p, plant)));
            var o = new List<object>(); foreach (var c in await db.Plants.Where(x => x.Active).Select(x => x.Code).ToListAsync()) o.Add(await wms.Status(c));
            return Results.Ok(o);
        });

        g.MapGet("/wms/uploads", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.WmsUploads.AsQueryable(); if (pl != null) q = q.Where(x => x.PlantCode == pl);
            return Results.Ok((await q.OrderByDescending(x => x.Ts).Take(100).ToListAsync()).Select(Row.Of));
        });

        g.MapGet("/wms/template", () => Results.File(System.Text.Encoding.UTF8.GetBytes(
            "LPN,PART_NO,PART_DESC,QTY,SUBINVENTORY,LOCATOR,PALLET_NO\r\nLPN0001234,WS-1234-FR,Windshield front,40,FG-STORE,A-01-01,CHN-P00012\r\n"),
            "text/csv", "WMS_Stock_Upload_Template.csv"));

        g.MapPost("/wms/upload", async (string? plant, HttpContext ctx, AppDb db, AuthService auth, Wms wms) =>
        {
            var p = await auth.Current(ctx); p.Require("WMS_UPLOAD"); var pl = PlantOf(p, plant);
            var form = await ctx.Request.ReadFormAsync(); var f = form.Files["file"] ?? throw new ApiError(400, "file required");
            using var ms = new MemoryStream(); await f.CopyToAsync(ms);
            var res = await wms.Apply(pl, Wms.Read(f.FileName, ms.ToArray()), "EXCEL", p.User.UserId);
            auth.Audit(p, "WMS_UPLOAD", "wms", (string)res["batch_id"]!, ctx, pl, newValue: res.Where(x => x.Key != "warnings").ToDictionary());
            await db.SaveChangesAsync();
            return Results.Ok(res);
        }).DisableAntiforgery();

        g.MapPost("/wms/pull", async (string? plant, HttpContext ctx, AppDb db, AuthService auth, Wms wms, Ebs ebs) =>
        {
            var p = await auth.Current(ctx); p.Require("WMS_UPLOAD"); var pl = PlantOf(p, plant);
            var (ok, rows, msg) = await ebs.PullWmsStock(pl);
            if (!ok) { await db.SaveChangesAsync(); throw new ApiError(502, $"EBS WMS pull failed: {msg}"); }
            if (rows!.Count == 0) { await db.SaveChangesAsync(); throw new ApiError(400, "EBS returned no stock rows - nothing changed (upload Excel if needed)"); }
            var res = await wms.Apply(pl, rows, "API", p.User.UserId);
            auth.Audit(p, "WMS_PULL", "wms", (string)res["batch_id"]!, ctx, pl, newValue: res.Where(x => x.Key != "warnings").ToDictionary());
            await db.SaveChangesAsync();
            return Results.Ok(res);
        });

        // ---------------------------------------------------------------- LPNs & reservations
        g.MapGet("/lpns", async (string? plant, string? status, string? part, string? pallet, string? picklist, bool? flagged, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.Lpns.AsQueryable();
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (status != null) { var st = status.Split(','); q = q.Where(x => st.Contains(x.Status)); }
            if (part != null) q = q.Where(x => x.PartNo.Contains(part));
            if (pallet != null) q = q.Where(x => x.PalletNo == pallet);
            if (picklist != null) q = q.Where(x => x.PicklistNo == picklist || x.ReservedFor == picklist);
            if (flagged == true) q = q.Where(x => x.WmsMissing);
            var now = DateTime.UtcNow;
            return Results.Ok((await q.OrderByDescending(x => x.UpdatedAt).Take(3000).ToListAsync()).Select(l =>
            {
                var d = Row.Of(l); d["reserved_hours"] = l.ReservedAt is { } ra && l.Status == "RESERVED" ? Math.Round((now - ra).TotalHours, 1) : null; return d;
            }));
        });

        g.MapGet("/lpns/{lpn_no}", async (string lpn_no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var l = await db.Lpns.FindAsync(lpn_no) ?? throw new ApiError(404, "LPN not found");
            p.RequirePlant(l.PlantCode);
            var pal = l.PalletNo is { } pn ? await db.Pallets.FindAsync(pn) : null;
            return Results.Ok(new { lpn = Row.Of(l), pallet = pal is null ? null : Row.Of(pal),
                txns = (await db.LpnTxns.Where(t => t.LpnNo == lpn_no).OrderByDescending(t => t.CreatedAt).ToListAsync()).Select(Row.Of),
                picklists = (await db.PickListLpns.Where(r => r.LpnNo == lpn_no).ToListAsync()).Select(Row.Of) });
        });

        g.MapGet("/reservations", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.Lpns.Where(l => l.ReservedFor != null && (l.Status == "RESERVED" || l.Status == "PICKED" || l.Status == "PDI_OK"));
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            var now = DateTime.UtcNow; var o = new List<Dictionary<string, object?>>();
            foreach (var grp in (await q.ToListAsync()).GroupBy(l => l.ReservedFor!))
            {
                var k = await db.PickLists.FindAsync(grp.Key);
                o.Add(new()
                {
                    ["picklist_no"] = grp.Key, ["part_no"] = grp.First().PartNo,
                    ["reserved_lpn"] = grp.Count(l => l.Status == "RESERVED"), ["reserved_qty"] = grp.Where(l => l.Status == "RESERVED").Sum(l => l.Qty),
                    ["picked_lpn"] = grp.Count(l => l.Status != "RESERVED"), ["picked_qty"] = grp.Where(l => l.Status != "RESERVED").Sum(l => l.Qty),
                    ["oldest_hours"] = grp.Max(l => l.ReservedAt is { } ra ? Math.Round((now - ra).TotalHours, 1) : 0), ["wms_missing"] = grp.Count(l => l.WmsMissing),
                    ["status"] = k?.Status ?? "?", ["customer"] = k?.CustomerCode, ["part_qty"] = k?.PartQty,
                });
            }
            return Results.Ok(o.OrderByDescending(x => (double)x["oldest_hours"]!));
        });

        g.MapPost("/lpns/{lpn_no}/release", async (string lpn_no, ReleaseIn body, HttpContext ctx, AppDb db, AuthService auth, GateOut gate) =>
        {
            var p = await auth.Current(ctx); p.Require("PICKLIST_CREATE");
            var l = await db.Lpns.FindAsync(lpn_no) ?? throw new ApiError(404, "LPN not found");
            p.RequirePlant(l.PlantCode);
            if (l.Status != "RESERVED") throw new ApiError(400, $"LPN is {l.Status} - only RESERVED can be released (un-pick at dock first)");
            if (await gate.VerifyPin(l.PlantCode, body.supervisor_pin) is null) throw new ApiError(403, "Supervisor PIN invalid");
            var was = l.ReservedFor;
            (l.Status, l.ReservedFor, l.ReservedAt) = (l.WmsMissing ? "MISSING" : "AVAILABLE", null, null);
            auth.Audit(p, "LPN_RESERVATION_RELEASE", "lpn", lpn_no, ctx, l.PlantCode, new { reserved_for = was }, new { body.reason });
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(l));
        });

        // ---------------------------------------------------------------- missed scans
        g.MapGet("/scan-misses", async (string? plant, bool? open_only, string? point, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.ScanMisses.AsQueryable();
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (open_only ?? true) q = q.Where(x => !x.Resolved);
            if (point != null) q = q.Where(x => x.MissedPoint == point);
            return Results.Ok((await q.OrderByDescending(x => x.Ts).Take(1000).ToListAsync()).Select(Row.Of));
        });

        g.MapGet("/scan-misses/summary", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var pl = p.ScopePlant(plant);
            var q = db.ScanMisses.Where(x => !x.Resolved);
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            return Results.Ok(await q.GroupBy(x => new { x.MissedPoint, x.ResponsibleRole }).Select(x => new { missed_point = x.Key.MissedPoint, role = x.Key.ResponsibleRole, open = x.Count() }).ToListAsync());
        });

        g.MapPost("/scan-misses/{mid:int}/resolve", async (int mid, ResolveIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var m = await db.ScanMisses.FindAsync(mid) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(m.PlantCode); p.RequireAny("RECONCILE_CLOSE", "PLANT_USERS_ADMIN", "PICKLIST_CREATE");
            (m.Resolved, m.ResolvedBy, m.ResolvedAt, m.Resolution) = (true, p.User.UserId, DateTime.UtcNow, body.resolution);
            auth.Audit(p, "SCAN_MISS_RESOLVE", "scan_miss", mid.ToString(), ctx, m.PlantCode, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(m));
        });

        // ---------------------------------------------------------------- integration status
        g.MapGet("/reports/integration", async (HttpContext ctx, AppDb db, AuthService auth, Ebs ebs) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("REPORTS_PLANT") || p.Has("REPORTS_ALL"))) throw new ApiError(403, "Reports permission required");
            return Results.Ok(new
            {
                mode = ebs.ModeName,
                retry_queue = (await db.RetryQueue.Where(x => x.Status != "DONE").OrderByDescending(x => x.Created).Take(200).ToListAsync()).Select(Row.Of),
                log = (await db.IntegrationLogs.OrderByDescending(x => x.Ts).Take(100).ToListAsync()).Select(x => { var d = Row.Of(x); d.Remove("request"); d.Remove("response"); return d; }),
            });
        });
    }
}
