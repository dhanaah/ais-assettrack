using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record CardConfirmItem(string pallet_no, string? home_plant, string? pallet_type);
public record CardConfirmIn(List<CardConfirmItem> items);
public record CardRejectIn(List<string> pallet_nos, string reason);
public record UnbindIn(string reason);

/// <summary>Moving to QR slowly: pallets first seen on their pallet card wait here for confirmation (plant and type filled in
/// automatically, editable); progress = how many pallets are QR tracked. Developed by RYZ Systems</summary>
public static class CardPalletEndpoints
{
    /// <summary>One character typed extra or left out (RW23360 / RW2336) - a typing slip, unlike a neighbour number (RW2337)</summary>
    static bool OneInsert(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) != 1) return false;
        var (l, sh) = a.Length > b.Length ? (a, b) : (b, a);
        for (var i = 0; i < l.Length; i++) if (l.Remove(i, 1) == sh) return true;
        return false;
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapGet("/card-pallets/pending", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var pl = p.ScopePlant(plant);
            var q = db.Pallets.Where(x => x.RegState == "PENDING");
            if (pl != null) q = q.Where(x => x.HomePlant == pl || x.LocationPlant == pl);
            var rows = await q.OrderBy(x => x.FirstSeenAt).Take(2000).ToListAsync();
            var plants = rows.Select(x => x.HomePlant).Distinct().ToList();
            var known = await db.Pallets.Where(x => x.CardNo != null && x.RegState != "REJECTED" && plants.Contains(x.HomePlant))
                .Select(x => new { x.HomePlant, x.CardNo, x.SeenCount }).ToListAsync();
            var nos = rows.Select(x => x.PalletNo).ToList();
            var last = new Dictionary<string, PalletHistory>();
            foreach (var chunk in nos.Chunk(500))          // 2008 R2: parameter limit
                foreach (var h in await db.PalletHistory.Where(x => chunk.Contains(x.PalletNo)).OrderBy(x => x.Ts).ToListAsync()) last[h.PalletNo] = h;
            return Results.Ok(rows.Select(x =>
            {
                var near = known.Where(k => k.HomePlant == x.HomePlant && k.CardNo != x.CardNo && (k.SeenCount ?? 1) >= (x.SeenCount ?? 1)
                                            && OneInsert(k.CardNo!, x.CardNo ?? "")).Select(k => k.CardNo).FirstOrDefault();
                var h = last.GetValueOrDefault(x.PalletNo);
                return new
                {
                    pallet_no = x.PalletNo, card_no = x.CardNo, home_plant = x.HomePlant, location_plant = x.LocationPlant, pallet_type = x.PalletType,
                    seen_count = x.SeenCount ?? 1, first_seen_at = x.FirstSeenAt, last_seen_at = h?.Ts, last_event = h?.EventType, zone = x.Zone, status = x.Status,
                    typo_of = (x.SeenCount ?? 1) <= 1 ? near : null,
                };
            }));
        });

        g.MapPost("/card-pallets/confirm", async (CardConfirmIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var types = (await db.PalletTypes.Where(x => x.Active).Select(x => x.Code).ToListAsync()).ToHashSet();
            var plantsOk = (await db.Plants.Select(x => x.Code).ToListAsync()).ToHashSet();
            var n = 0;
            foreach (var it in body.items)
            {
                var pal = await db.Pallets.FindAsync(it.pallet_no) ?? throw new ApiError(404, $"Pallet {it.pallet_no} not found");
                if (pal.RegState != "PENDING") continue;
                p.RequirePlant(pal.HomePlant);
                var hp = (it.home_plant ?? pal.HomePlant).Trim().ToUpperInvariant();
                if (!plantsOk.Contains(hp)) throw new ApiError(400, $"{pal.CardNo}: unknown plant {hp}");
                var ty = string.IsNullOrWhiteSpace(it.pallet_type) ? pal.PalletType : it.pallet_type.Trim().ToUpperInvariant();
                if (ty is null || !types.Contains(ty)) throw new ApiError(400, $"{pal.CardNo}: choose a pallet type");
                var old = new { pal.HomePlant, pal.PalletType };
                pal.HomePlant = hp; pal.PalletType = ty; pal.RegState = pal.CurrentTag != null ? "TAGGED" : "CARD"; pal.UpdatedAt = DateTime.UtcNow;
                db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "CARD_CONFIRM", PlantCode = hp, UserId = p.User.UserId,
                    Remarks = $"confirmed: owner {hp}, type {ty}" + (old.HomePlant != hp || old.PalletType != ty ? $" (was {old.HomePlant}, {old.PalletType ?? "-"})" : "") });
                n++;
            }
            auth.Audit(p, "CARD_PALLET_CONFIRM", "pallet", $"{n} pallets", ctx, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(new { confirmed = n });
        });

        g.MapPost("/card-pallets/reject", async (CardRejectIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            if (string.IsNullOrWhiteSpace(body.reason)) throw new ApiError(400, "Reason required");
            var n = 0;
            foreach (var no in body.pallet_nos)
            {
                var pal = await db.Pallets.FindAsync(no) ?? throw new ApiError(404, $"Pallet {no} not found");
                if (pal.RegState != "PENDING") continue;
                p.RequirePlant(pal.HomePlant);
                pal.RegState = "REJECTED"; pal.Status = "DISCONTINUED"; pal.DiscontinuedAt = DateTime.UtcNow; pal.UpdatedAt = DateTime.UtcNow;
                db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "CARD_REJECT", ToStatus = "DISCONTINUED", PlantCode = pal.HomePlant,
                    UserId = p.User.UserId, Remarks = body.reason });
                n++;
            }
            auth.Audit(p, "CARD_PALLET_REJECT", "pallet", $"{n} pallets", ctx, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(new { rejected = n });
        });

        g.MapPost("/pallets/{pallet_no}/unbind", async (string pallet_no, UnbindIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            if (string.IsNullOrWhiteSpace(body.reason)) throw new ApiError(400, "Reason required - unbinding is logged");
            var pal = await db.Pallets.FindAsync(pallet_no) ?? throw new ApiError(404, "Pallet not found");
            if (pal.CardNo is null || pal.CurrentTag is null) throw new ApiError(400, $"{pallet_no} is not a card pallet bound to a QR");
            var old = pal.CurrentTag;
            if (await db.Tags.FindAsync(old) is { } t) { t.Status = "RETIRED"; t.RetiredAt = DateTime.UtcNow; }
            pal.CurrentTag = null; pal.RegState = "CARD"; pal.UpdatedAt = DateTime.UtcNow;
            db.TagHistory.Add(new TagHistory { PalletNo = pal.PalletNo, OldTag = old, NewTag = null, Reason = "UNBIND: " + body.reason, UserId = p.User.UserId });
            db.PalletHistory.Add(new PalletHistory { PalletNo = pal.PalletNo, EventType = "QR_UNBIND", PlantCode = pal.HomePlant, UserId = p.User.UserId,
                Remarks = $"unbound from {old}: {body.reason}" });
            auth.Audit(p, "QR_UNBIND", "pallet", pallet_no, ctx, pal.HomePlant, oldValue: new { tag = old }, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(pal));
        });

        g.MapGet("/reports/qr-migration", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var pl = p.ScopePlant(plant);
            var q = db.Pallets.Where(x => x.Status != "DISCONTINUED");
            if (pl != null) q = q.Where(x => x.HomePlant == pl);
            var rows = await q.GroupBy(x => new { x.HomePlant, x.RegState }).Select(x => new { x.Key.HomePlant, x.Key.RegState, N = x.Count() }).ToListAsync();
            return Results.Ok(rows.GroupBy(r => r.HomePlant).OrderBy(x => x.Key).Select(x =>
            {
                int C(Func<string?, bool> f) => x.Where(r => f(r.RegState)).Sum(r => r.N);
                var qr = C(s => s is null or "TAGGED"); var card = C(s => s == "CARD"); var pend = C(s => s == "PENDING");
                var tot = qr + card + pend;
                return new { plant = x.Key, qr_tracked = qr, card_only = card, pending = pend, total = tot, qr_pct = tot == 0 ? 0 : Math.Round(100.0 * qr / tot, 1) };
            }));
        });
    }
}
