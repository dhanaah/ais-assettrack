using AssetTrack.Api.Data;
using AssetTrack.Api.Documents;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Integration;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record GcsOpenIn(string gcs_no, string? vehicle_no = null, string? customer_code = null, string? invoice_no = null);
public record ApproveIn(string vehicle_no, string? transporter_code = null, string? driver = null);
public record MoveIn(List<string> scanned, string to_zone, string? load = null, string? remarks = null);
public record ReceiptIn(List<string> scanned, string zone = "FGWH", string? @ref = null);

/// <summary>Pick list actions (GCS open at the vehicle, unlink, reopen, challan, logistics approve) and the web versions of in-plant
/// moves, plant receipt and the zone view - same rules as documents.py / parts.py. Developed by RYZ Systems</summary>
public static class WebActionEndpoints
{
    static readonly string[] PartTypes = ["CUSTOMER", "STOCK_TRANSFER"];

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapPost("/picklists/gcs-open", async (GcsOpenIn body, HttpContext ctx, AppDb db, AuthService auth, GcsApply gcs, GatePassPdf gp, ServerOptions opt) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.RequireAny("DOCK_SCAN", "PACK_DISPATCH", "VEHICLE_LOAD");
            var pl = p.Plant ?? throw new ApiError(400, "Plant user required");
            var s = body.gcs_no.Trim(); var no = s.ToUpperInvariant();
            if (s.StartsWith("AIS1|GCS|"))
            {
                var parts = s.Split('|');
                if (parts.Length != 9) throw new ApiError(400, "QR format not recognised");
                if (!string.Equals(parts[8], Loading.Sig(string.Join("|", parts[..8]), opt.JwtSecret), StringComparison.OrdinalIgnoreCase))
                    throw new ApiError(400, "GCS QR check code invalid - not printed by AssetTrack");
                no = parts[2].ToUpperInvariant();
            }
            var k = (await db.PickLists.Where(x => x.PlantCode == pl && x.GcsNo == no).ToListAsync()).OrderBy(x => x.Status == "LINKED" ? 1 : 0).FirstOrDefault();
            if (k is { Status: "LINKED", LinkedPicklist: { } lp } && await db.PickLists.FindAsync(lp) is { } joined) k = joined;   // GCS joined with its Bench trip
            if (k is null)
            {
                if (string.IsNullOrEmpty(body.vehicle_no) || string.IsNullOrEmpty(body.customer_code))
                    throw new ApiError(404, $"GCS {no} not received from the inbox yet - enter vehicle and customer to open it manually");
                var f = new Dictionary<string, string> { ["gcs_no"] = no, ["vehicle_no"] = body.vehicle_no, ["customer_code"] = body.customer_code };
                if (body.invoice_no != null) f["invoice_no"] = body.invoice_no;
                (_, k) = await gcs.Apply(pl, f, "HHT manual", null);
                if (k is null) throw new ApiError(400, "GCS could not be opened");
                auth.Audit(p, "GCS_OPEN_MANUAL", "picklist", k.PicklistNo, ctx, pl, newValue: body);
            }
            await db.SaveChangesAsync();
            var d = Row.Of(k); d["scanned"] = await db.PickListLines.CountAsync(x => x.PicklistNo == k.PicklistNo); d["items"] = await gp.ItemsLoaded(k.PicklistNo);
            return Results.Ok(d);
        });

        g.MapPost("/picklists/{no}/unlink", async (string no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GCS_LINK_APPROVE");
            var k = await db.PickLists.FindAsync(no);
            if (k?.LinkedPicklist is null) throw new ApiError(400, "Not linked");
            p.RequirePlant(k.PlantCode);
            var o = await db.PickLists.FindAsync(k.LinkedPicklist);
            var (gk, t) = k.Source == "GCS" ? (k, o) : (o, k);
            if (gk is null || t is null) throw new ApiError(400, "Linked record not found");
            foreach (var x in new[] { gk, t })
                if (await db.PickListLines.AnyAsync(l => l.PicklistNo == x.PicklistNo) || x.ChallanNo != null) throw new ApiError(400, $"{x.PicklistNo} already has pallets loaded / a challan - unload it first");
            foreach (var l in await db.Lpns.Where(l => l.ReservedFor == gk.PicklistNo && l.Status == "RESERVED").ToListAsync()) l.ReservedFor = t.PicklistNo;   // cards back to the Bench trip
            if (t.GcsNo == gk.GcsNo)
            {
                t.GcsNo = null;
                db.GcsLpns.RemoveRange(await db.GcsLpns.Where(x => x.PicklistNo == t.PicklistNo).ToListAsync());
                db.PickListItems.RemoveRange(await db.PickListItems.Where(x => x.PicklistNo == t.PicklistNo).ToListAsync());
            }
            foreach (var x in new[] { gk, t }) { (x.LinkedPicklist, x.LinkMode) = (null, null); if (x.Status == "LINKED") x.Status = "OPEN"; }
            auth.Audit(p, "GCS_UNLINK", "picklist", gk.PicklistNo, ctx, k.PlantCode, newValue: new { trip = t.PicklistNo });
            await db.SaveChangesAsync();
            return Results.Ok(new { gcs = gk.PicklistNo, trip = t.PicklistNo, unlinked = true });
        });

        g.MapPost("/picklists/{no}/reopen", async (string no, HttpContext ctx, AppDb db, AuthService auth, PdiMatch match) =>
        {
            var p = await auth.Current(ctx); p.Require("GCS_LINK_APPROVE");
            var k = await db.PickLists.FindAsync(no);
            if (k is null || k.Source != "GCS") throw new ApiError(404, "GCS not found");
            p.RequirePlant(k.PlantCode);
            if (k.Status != "CANCELLED") throw new ApiError(400, $"GCS {k.GcsNo} is {k.Status}, not CANCELLED");
            if (await db.PickListLines.AnyAsync(l => l.PicklistNo == no) || k.ChallanNo != null) throw new ApiError(400, "Pallets / a challan exist on this GCS - it cannot be reopened");
            var old = k.Remarks; k.Status = "OPEN";
            var rm = $"Reopened by {p.User.UserId} (was: {old ?? "cancelled"})"; k.Remarks = rm.Length > 250 ? rm[..250] : rm;
            await db.SaveChangesAsync();
            var linked = await match.Link(k);
            auth.Audit(p, "GCS_REOPEN", "picklist", no, ctx, k.PlantCode, new { status = "CANCELLED", remarks = old }, new { status = k.Status, linked });
            await db.SaveChangesAsync();
            return Results.Ok(new { picklist_no = no, status = k.Status, linked_to = linked });
        });

        g.MapPost("/picklists/{no}/challan", async (string no, HttpContext ctx, AppDb db, AuthService auth, PdiMatch match, Ebs ebs) =>
        {
            var p = await auth.Current(ctx); p.Require("CHALLAN_REQUEST");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            if (k.Status != "READY") throw new ApiError(400, $"Challan Control: pick list is {k.Status}, must be READY");
            if (k.ChallanNo != null) throw new ApiError(400, $"Challan Control: already challaned ({k.ChallanNo})");
            var bench = k.Source is "DISPATCH_BENCH" or "HMIL_BENCH";
            if ((bench || k.Source == "GCS") && PartTypes.Contains(k.DispatchType))
            {
                var rc = await match.Reconcile(k);          // no challan until the Bench PDI check sheet and the GCS agree
                if (!(bool)rc["ok"]!) throw new ApiError(400, "PDI / GCS check not clean - no challan, no QR gate pass: " + string.Join("; ", (List<string>)rc["issues"]!));
            }
            var plant = (await db.Plants.FindAsync(k.PlantCode))!;
            if (k.DispatchType == "EMPTY_RETURN")           // only a challan (no SO / invoice): EBS makes challan + e-way bill
            {
                var pallets = await db.PickListLines.Where(l => l.PicklistNo == no).Select(l => l.PalletNo).ToListAsync();
                var (rok, rc, ewb, rmsg) = await ebs.CreateReturnChallan(k, pallets);
                if (!rok) { await db.SaveChangesAsync(); throw new ApiError(502, $"EBS return challan / e-way bill failed: {rmsg}"); }
                (k.ChallanNo, k.EwaybillNo, k.Status) = (rc, ewb, "CHALLANED");
                foreach (var pal in await db.Pallets.Where(x => pallets.Contains(x.PalletNo)).ToListAsync()) pal.ChallanRef = rc;
                auth.Audit(p, "RETURN_CHALLAN_CREATE", "picklist", no, ctx, k.PlantCode, newValue: new { challan_no = rc, ewaybill = ewb, pallets = pallets.Count });
                await db.SaveChangesAsync();
                var dr = Row.Of(k); dr["source"] = "ORACLE"; return Results.Ok(dr);
            }
            if (PartTypes.Contains(k.DispatchType) && !bench)    // the challan goes with the EBS invoice
            {
                if (k.SoNumber is null) throw new ApiError(400, "SO not yet created in EBS");
                if (k.InvoiceNo is null)
                {
                    var (iok, inv, idt, imsg) = await ebs.FetchInvoice(k);
                    if (!iok) { await db.SaveChangesAsync(); throw new ApiError(409, $"{imsg} - raise the invoice in EBS, then press Challan again"); }
                    (k.InvoiceNo, k.InvoiceDate) = (inv, idt);
                }
            }
            var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == k.CustomerCode && x.PlantCode == k.PlantCode);
            var source = (cust?.ChallanSourceOverride ?? plant.ChallanSource ?? "APP").ToUpperInvariant();
            string cno;
            if (source == "ORACLE")
            {
                var (ok, oc, msg) = await ebs.CreateChallan(k);
                if (!ok) { await db.SaveChangesAsync(); throw new ApiError(502, $"Oracle challan failed: {msg}"); }
                cno = oc!;
            }
            else cno = $"{plant.AppChallanSeries ?? plant.Code + "/"}{await db.NextSeq(plant.Code + ":CH"):D5}";
            (k.ChallanNo, k.Status) = (cno, "CHALLANED");
            var pnos = await db.PickListLines.Where(l => l.PicklistNo == no).Select(l => l.PalletNo).ToListAsync();
            foreach (var pal in await db.Pallets.Where(x => pnos.Contains(x.PalletNo)).ToListAsync()) pal.ChallanRef = cno;
            auth.Audit(p, "CHALLAN_CREATE", "picklist", no, ctx, k.PlantCode, newValue: new { challan_no = cno, source });
            await db.SaveChangesAsync();
            var d = Row.Of(k); d["source"] = source; return Results.Ok(d);
        });

        g.MapPost("/picklists/{no}/approve", async (string no, ApproveIn body, HttpContext ctx, AppDb db, AuthService auth, Ebs ebs) =>
        {
            var p = await auth.Current(ctx); p.Require("LOGISTICS_APPROVE");
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            if (k.Status != "CHALLANED") throw new ApiError(400, $"Pick list is {k.Status}, challan required first");
            k.VehicleNo = body.vehicle_no.ToUpperInvariant().Replace(" ", "");
            if (body.transporter_code != null) k.TransporterCode = body.transporter_code;
            string? gcsNo; string msg;
            if (k.GcsNo != null && k.Source is "GCS" or "DISPATCH_BENCH" or "HMIL_BENCH") (gcsNo, msg) = (k.GcsNo, "GCS number from the GCS file kept");   // a real GCS is never replaced
            else
            {
                bool ok; (ok, gcsNo, msg) = await ebs.CreateGcsOutward(k);
                k.GcsNo = ok ? gcsNo : null;
                if (!ok) ebs.QueueRetry("GCS_OUT", no, msg);
            }
            k.Status = "APPROVED";
            auth.Audit(p, "LOGISTICS_APPROVE", "picklist", no, ctx, k.PlantCode, newValue: new { body.vehicle_no, body.transporter_code, body.driver, gcs = gcsNo, gcs_msg = msg });
            await db.SaveChangesAsync();
            var d = Row.Of(k); d["gcs_message"] = msg; return Results.Ok(d);
        });

        // ---------------------------------------------------------------- in-plant moves / receipt / zones (web; the HHT uses sync events)
        g.MapPost("/moves", async (MoveIn body, HttpContext ctx, AppDb db, AuthService auth, Zones zones, Loading ld) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.RequireAny("INTERNAL_MOVE", "MOVE_TO_" + body.to_zone.ToUpperInvariant());
            var pl = p.Plant ?? throw new ApiError(400, "Plant user required");
            var o = new List<object>();
            foreach (var sc in body.scanned)
            {
                var pal = await ld.Resolve(sc) ?? (await db.Lpns.FindAsync(sc.Trim()) is { PalletNo: { } lp } ? await db.Pallets.FindAsync(lp) : null);
                if (pal is null) { o.Add(new { scanned = sc, ok = false, message = "Unknown pallet / LPN" }); continue; }
                if ((pal.Zone ?? "") == "FGWH" && body.to_zone.ToUpperInvariant() == "PRODUCTION" && !(p.Has("INTERNAL_MOVE") || p.Has("MOVE_FG_TO_PRODUCTION")))
                { o.Add(new { scanned = sc, ok = false, message = "Permission MOVE_FG_TO_PRODUCTION required" }); continue; }
                await using var tx = await db.Database.BeginTransactionAsync();
                try
                {
                    var (msg, alerts) = await zones.Move(pal, body.to_zone, pl, body.load, p.User.UserId, ctx.Request.Headers["x-device-id"].ToString(), null, body.remarks);
                    await db.SaveChangesAsync(); await tx.CommitAsync();
                    o.Add(new { scanned = sc, ok = true, message = msg, alerts });
                }
                catch (ApiError e) { await tx.RollbackAsync(); db.ChangeTracker.Clear(); o.Add(new { scanned = sc, ok = false, message = e.Message }); }
            }
            auth.Audit(p, "INTERNAL_MOVE", "pallet", body.to_zone, ctx, pl, newValue: new { n = body.scanned.Count });
            await db.SaveChangesAsync();
            return Results.Ok(o);
        });

        g.MapPost("/plant-receipts", async (ReceiptIn body, HttpContext ctx, AppDb db, AuthService auth, Zones zones, Loading ld) =>
        {
            var p = await auth.Current(ctx); p.RequireHht(); p.Require("PLANT_RECEIPT");
            var pl = p.Plant ?? throw new ApiError(400, "Plant user required");
            var o = new List<object>();
            foreach (var sc in body.scanned)
            {
                var pal = await ld.Resolve(sc);
                if (pal is null) { o.Add(new { scanned = sc, ok = false, message = "Unknown pallet" }); continue; }
                await using var tx = await db.Database.BeginTransactionAsync();
                try
                {
                    var (msg, alerts) = await zones.ReceiveFromPlant(pal, body.zone, pl, p.User.UserId, ctx.Request.Headers["x-device-id"].ToString(), null, body.@ref);
                    await db.SaveChangesAsync(); await tx.CommitAsync();
                    o.Add(new { scanned = sc, ok = true, message = msg, alerts });
                }
                catch (ApiError e) { await tx.RollbackAsync(); db.ChangeTracker.Clear(); o.Add(new { scanned = sc, ok = false, message = e.Message }); }
            }
            auth.Audit(p, "PLANT_RECEIPT", "pallet", body.zone, ctx, pl, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(o);
        });

        g.MapGet("/zones", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var pl = p.Plant ?? plant ?? throw new ApiError(400, "plant required"); p.RequirePlant(pl);
            var grid = Zones.All.ToDictionary(z => z, _ => new Dictionary<string, int> { ["LOADED"] = 0, ["EMPTY"] = 0, ["other_plant"] = 0 });
            foreach (var r in await db.Pallets.Where(x => x.LocationPlant == pl && x.Status != "DISCONTINUED")
                         .GroupBy(x => new { x.Zone, x.LoadState, x.HomePlant }).Select(x => new { x.Key.Zone, x.Key.LoadState, x.Key.HomePlant, N = x.Count() }).ToListAsync())
            {
                var z = r.Zone ?? "YARD";
                if (!grid.TryGetValue(z, out var gz)) grid[z] = gz = new() { ["LOADED"] = 0, ["EMPTY"] = 0, ["other_plant"] = 0 };
                var ls = r.LoadState ?? "EMPTY"; gz[ls] = gz.GetValueOrDefault(ls) + r.N;
                if (r.HomePlant != pl) gz["other_plant"] += r.N;
            }
            var yardLoaded = await db.Pallets.CountAsync(x => x.LocationPlant == pl && x.Zone == "YARD" && x.LoadState == "LOADED");
            return Results.Ok(new { plant = pl, zones = grid, yard_loaded_violations = yardLoaded, routes = Zones.RouteNames });
        });

        // ---------------------------------------------------------------- print links (2-minute ticket ?tok=, opened in a new tab)
        app.MapGet("/print/challan/{no}", async (string no, string tok, HttpContext ctx, AppDb db, AuthService auth, ChallanPdf pdf) =>
        {
            var u = await auth.DecodeUser(tok, true);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            if (u.PlantCode != null && u.PlantCode != k.PlantCode) throw new ApiError(403, "Other plant");
            return Results.File(await pdf.Build(k, u), "application/pdf");
        });
        app.MapGet("/print/gcs/{no}", async (string no, string tok, HttpContext ctx, AppDb db, AuthService auth, GatePassPdf pdf, Loading ld) =>
        {
            var u = await auth.DecodeUser(tok, true);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            if (u.PlantCode != null && u.PlantCode != k.PlantCode) throw new ApiError(403, "Other plant");
            var n = await db.PickListLines.CountAsync(x => x.PicklistNo == no);
            var qr = k.Status is "APPROVED" or "DISPATCHED" or "CLOSED" ? ld.GcsQr(k, n) : null;
            return Results.File(await pdf.Build(k, u, qr), "application/pdf");
        });
        app.MapGet("/print/slip/{no}", async (string no, string tok, AppDb db, AuthService auth) =>
        {
            var u = await auth.DecodeUser(tok, true);
            var sl = await db.ReturnSlips.FindAsync(no) ?? throw new ApiError(404, "Not found");
            if (u.PlantCode != null && u.PlantCode != sl.PlantCode) throw new ApiError(403, "Other plant");
            return Results.Content(await ExternalEndpoints.SlipLabelHtml(sl, db, auth), "text/html; charset=utf-8");
        });
    }
}
