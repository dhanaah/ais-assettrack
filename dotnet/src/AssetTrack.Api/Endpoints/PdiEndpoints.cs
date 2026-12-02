using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record LinkReqIn(string trip_no, string reason);
public record DecideIn(string? note);

/// <summary>PDI match page, link requests (supervisor) and approval (admin). Developed by RYZ Systems</summary>
public static class PdiEndpoints
{
    static readonly string[] Closed = ["CANCELLED", "LINKED", "DISPATCHED", "CLOSED"];

    static async Task<PickList> GcsSheet(AppDb db, string no, Principal p)
    {
        var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
        p.RequirePlant(k.PlantCode);
        if (k.Source != "GCS") throw new ApiError(400, "Not a GCS loading sheet");
        return k;
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapGet("/picklists/{no}/pdi-match", async (string no, HttpContext ctx, AppDb db, AuthService auth, PdiMatch m) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Not found");
            p.RequirePlant(k.PlantCode);
            if (k.Status == "LINKED" && k.LinkedPicklist != null && await db.PickLists.FindAsync(k.LinkedPicklist) is { } k2 && k2.Status != "LINKED") k = k2;
            var r = await m.Reconcile(k);
            var loaded = (await db.PickListLines.Where(l => l.PicklistNo == k.PicklistNo && l.LoadedAt != null).Select(l => l.PalletNo).ToListAsync()).ToHashSet();
            var palOf = (await db.GcsLpns.Where(g => g.PicklistNo == k.PicklistNo).ToListAsync()).GroupBy(g => g.LpnNo).ToDictionary(g => g.Key, g => g.Last().PalletNo);
            foreach (var c in (List<Dictionary<string, object?>>)r["cards"]!)        // loaded = the card's LPN is on a pallet already loaded on the vehicle (as Python)
                c["loaded"] = c.GetValueOrDefault("lpn_no") is string lpn && palOf.TryGetValue(lpn, out var pn) && pn != null && loaded.Contains(pn);
            var key = k.LinkedPicklist ?? "-";
            r["requests"] = (await db.GcsLinkRequests.Where(x => x.GcsPicklist == k.PicklistNo || x.GcsPicklist == key).OrderByDescending(x => x.Id).ToListAsync()).Select(Row.Of);
            r["vehicle_no"] = k.VehicleNo; r["customer_code"] = k.CustomerCode; r["status"] = k.Status;
            r["invoices"] = (await db.PickListItems.Where(x => x.PicklistNo == k.PicklistNo && x.InvoiceNo != null).Select(x => x.InvoiceNo!).Distinct().ToListAsync()).Order();
            return Results.Ok(r);
        });

        g.MapGet("/picklists/{no}/trip-candidates", async (string no, HttpContext ctx, AppDb db, AuthService auth, PdiMatch m) =>
        {
            var p = await auth.Current(ctx);
            var k = await GcsSheet(db, no, p);
            var outp = new List<Dictionary<string, object?>>();
            foreach (var t in await m.OpenTrips(k.PlantCode))
            {
                var cards = await m.TripCards(t.PicklistNo);
                outp.Add(new() { ["trip_no"] = t.PicklistNo, ["bench_ref"] = t.ExtRef, ["vehicle_no"] = t.VehicleNo, ["customer_code"] = t.CustomerCode,
                    ["cards"] = cards.Count, ["qty"] = cards.Values.Sum(c => c.Qty ?? 0), ["pdi_sign"] = t.PdiSign,
                    ["same_vehicle"] = k.VehicleNo != null && t.VehicleNo == k.VehicleNo, ["created_at"] = t.CreatedAt });
            }
            return Results.Ok(outp.OrderBy(x => !(bool)x["same_vehicle"]!).ThenBy(x => (string)x["trip_no"]!));
        });

        g.MapPost("/picklists/{no}/link-request", async (string no, LinkReqIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.User.SupervisorAllowed || p.Has("GCS_LINK_REQUEST"))) throw new ApiError(403, "Only a supervisor (or GCS_LINK_REQUEST) can raise a link request");
            var k = await GcsSheet(db, no, p);
            if (k.Status != "OPEN" || k.LinkedPicklist != null) throw new ApiError(400, $"GCS is {k.Status}" + (k.LinkedPicklist != null ? $", already linked to {k.LinkedPicklist}" : ""));
            var t = await db.PickLists.FindAsync(body.trip_no);
            if (t is null || t.PlantCode != k.PlantCode || !BenchPull.BenchSources.Contains(t.Source) || Closed.Contains(t.Status) || t.LinkedPicklist != null)
                throw new ApiError(400, "Choose an open Dispatch Bench trip of this plant that is not linked yet");
            if ((body.reason ?? "").Trim().Length < 5) throw new ApiError(400, "Give the reason (why the GCS part cards cannot prove the trip)");
            if (await db.GcsLinkRequests.AnyAsync(x => x.GcsPicklist == no && x.Status == "PENDING")) throw new ApiError(400, "A request for this GCS is already waiting for the admin");
            var r = new GcsLinkRequest { GcsPicklist = no, TripNo = t.PicklistNo, PlantCode = k.PlantCode, Reason = body.reason.Trim()[..Math.Min(250, body.reason.Trim().Length)], RequestedBy = p.User.UserId };
            db.GcsLinkRequests.Add(r);
            auth.Audit(p, "GCS_LINK_REQUEST", "picklist", no, ctx, newValue: new { trip = t.PicklistNo, body.reason });
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(r));
        });

        g.MapGet("/link-requests", async (string? status, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var q = db.GcsLinkRequests.AsQueryable();
            if (p.Plant != null) q = q.Where(x => x.PlantCode == p.Plant);
            var st = status ?? "PENDING";
            if (st.Length > 0) q = q.Where(x => x.Status == st.ToUpper());
            var outp = new List<Dictionary<string, object?>>();
            foreach (var x in await q.OrderByDescending(x => x.Id).Take(200).ToListAsync())
            {
                var d = Row.Of(x); var gg = await db.PickLists.FindAsync(x.GcsPicklist); var t = await db.PickLists.FindAsync(x.TripNo);
                d["gcs_no"] = gg?.GcsNo; d["gcs_vehicle"] = gg?.VehicleNo; d["trip_vehicle"] = t?.VehicleNo; d["bench_ref"] = t?.ExtRef;
                outp.Add(d);
            }
            return Results.Ok(outp);
        });

        g.MapPost("/link-requests/{rid:int}/{action}", async (int rid, string action, DecideIn body, HttpContext ctx, AppDb db, AuthService auth, PdiMatch m) =>
        {
            var p = await auth.Current(ctx); p.Require("GCS_LINK_APPROVE");
            if (action is not ("approve" or "reject")) throw new ApiError(404, "Not found");
            var r = await db.GcsLinkRequests.FindAsync(rid) ?? throw new ApiError(404, "Request not found");
            p.RequirePlant(r.PlantCode);
            if (r.Status != "PENDING") throw new ApiError(400, $"Request is already {r.Status}");
            if (r.RequestedBy == p.User.UserId) throw new ApiError(403, "The person who raised the request cannot approve it");
            r.DecidedBy = p.User.UserId; r.DecidedAt = DateTime.UtcNow; r.DecisionNote = string.IsNullOrEmpty(body.note) ? null : body.note[..Math.Min(250, body.note.Length)];
            if (action == "reject") r.Status = "REJECTED";
            else
            {
                var gg = await db.PickLists.FindAsync(r.GcsPicklist); var t = await db.PickLists.FindAsync(r.TripNo);
                if (gg is null || gg.Status != "OPEN" || gg.LinkedPicklist != null) throw new ApiError(400, "GCS is no longer open / already linked");
                if (t is null || Closed.Contains(t.Status) || t.LinkedPicklist != null) throw new ApiError(400, "Bench trip is no longer open / already linked");
                await m.Link(gg, t, "ADMIN");
                r.Status = "APPROVED";
            }
            auth.Audit(p, "GCS_LINK_" + r.Status, "picklist", r.GcsPicklist, ctx, newValue: new { trip = r.TripNo, request = rid, body.note });
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(r));
        });

        g.MapPost("/picklists/{no}/pdi-relink", async (string no, HttpContext ctx, AppDb db, AuthService auth, PdiMatch m) =>
        {
            var p = await auth.Current(ctx);
            var k = await GcsSheet(db, no, p);
            var t = await m.Link(k);
            await db.SaveChangesAsync();
            return Results.Ok(new { linked_to = t });
        });
    }
}
