using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record TransporterIn(string code, string name, string? gstin, string? contact_name, string? contact_mobile, string? email,
    string? plant_codes, string? vehicles, bool active = true, string? notes = null);
public record PalletTypeIn(string code, string? description, string? hsn, double? value, int? length_mm, int? width_mm, int? height_mm,
    double? weight_kg, string? colour, string? material, bool active = true, string? notes = null, bool? is_default = null);
public record PalletIn(string? pallet_no, string home_plant, string? pallet_type, string? size, decimal? tare_kg, string? tag_no,
    DateTime? purchase_date, string? notes);

/// <summary>Transporters, pallet types and pallets (masters.py). Developed by RYZ Systems</summary>
public static class PalletEndpoints
{
    public static string? PlantListMerge(string? old, string? @new, string? own)
    {
        if (own == null) return @new;
        var keep = (old ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Where(x => x != own).ToList();
        keep.Add(own);
        return string.Join(";", keep.Distinct());
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        // ---------------------------------------------------------------- transporters
        g.MapGet("/transporters", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var q = db.Transporters.AsQueryable();
            if (p.Plant != null) q = q.Where(x => x.PlantCodes == null || x.PlantCodes.Contains(p.Plant));
            return Results.Ok((await q.OrderBy(x => x.Code).ToListAsync()).Select(Row.Of));
        });

        g.MapPost("/transporters", async (TransporterIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("GLOBAL_MASTERS") || p.Has("TRANSPORTER_MASTER"))) throw new ApiError(403, "Missing permission: TRANSPORTER_MASTER");
            var code = body.code.Trim().ToUpperInvariant();
            var obj = await db.Transporters.FindAsync(code);
            var old = obj is null ? null : Row.Of(obj);
            if (obj is null) { obj = new Transporter { Code = code }; db.Transporters.Add(obj); }
            obj.Name = body.name; obj.Gstin = body.gstin; obj.ContactName = body.contact_name; obj.ContactMobile = body.contact_mobile;
            obj.Email = body.email; obj.Vehicles = body.vehicles; obj.Active = body.active; obj.Notes = body.notes;
            obj.PlantCodes = PlantListMerge(old?["plant_codes"] as string, body.plant_codes, p.Has("GLOBAL_MASTERS") ? null : p.Plant);
            auth.Audit(p, "TRANSPORTER_UPSERT", "transporter", code, ctx, oldValue: old, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(obj));
        });

        // ---------------------------------------------------------------- pallet types
        g.MapGet("/pallet-types", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            await auth.Current(ctx);
            var rows = await db.PalletTypes.OrderBy(x => x.Code).ToListAsync();
            var have = rows.Select(x => x.Code).ToHashSet();
            var used = await db.Pallets.Where(x => x.PalletType != null).Select(x => x.PalletType!).Distinct().ToListAsync();
            return Results.Ok(new { types = rows.Select(Row.Of), missing = used.Where(t => !have.Contains(t.ToUpperInvariant())).Order() });
        });

        g.MapPost("/pallet-types", async (PalletTypeIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var code = body.code.Trim().ToUpperInvariant();
            if (code.Length == 0) throw new ApiError(400, "Pallet type code required");
            if (new double?[] { body.value, body.length_mm, body.width_mm, body.height_mm, body.weight_kg }.Any(v => v < 0))
                throw new ApiError(400, "Value, size and weight cannot be negative");
            var obj = await db.PalletTypes.FindAsync(code);
            var old = obj is null ? null : Row.Of(obj);
            if (obj is null) { obj = new PalletType { Code = code }; db.PalletTypes.Add(obj); }
            obj.Description = body.description; obj.Hsn = body.hsn; obj.Value = body.value; obj.LengthMm = body.length_mm;
            obj.WidthMm = body.width_mm; obj.HeightMm = body.height_mm; obj.WeightKg = body.weight_kg; obj.Colour = body.colour;
            obj.Material = body.material; obj.Active = body.active; obj.Notes = body.notes; obj.UpdatedAt = DateTime.UtcNow;
            if (body.is_default == true)               // one central default type: the one marked last
            {
                foreach (var o in await db.PalletTypes.Where(x => x.IsDefault == true && x.Code != code).ToListAsync()) o.IsDefault = false;
                obj.IsDefault = true;
            }
            else if (body.is_default == false) obj.IsDefault = false;
            auth.Audit(p, "PALLET_TYPE_UPSERT", "pallet_type", code, ctx, oldValue: old, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(obj));
        });

        // ---------------------------------------------------------------- pallets
        g.MapGet("/pallets", async (string? plant, string? status, string? customer, string? q, bool? home_only, string? load, string? zone,
                                     int? limit, int? offset, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var lim = limit ?? 500; if (lim > 5000) throw new ApiError(422, "limit must be 5000 or less");
            var off = Math.Max(0, offset ?? 0);
            var qry = db.Pallets.AsQueryable();
            var pl = p.ScopePlant(plant);
            if (pl != null) qry = home_only == true ? qry.Where(x => x.HomePlant == pl) : qry.Where(x => x.HomePlant == pl || x.LocationPlant == pl);
            if (!string.IsNullOrEmpty(load)) qry = qry.Where(x => x.LoadState == load);
            if (!string.IsNullOrEmpty(zone)) qry = qry.Where(x => x.Zone == zone);
            if (!string.IsNullOrEmpty(status)) qry = qry.Where(x => x.Status == status);
            if (!string.IsNullOrEmpty(customer)) qry = qry.Where(x => x.CustomerCode == customer);
            if (!string.IsNullOrEmpty(q)) qry = qry.Where(x => x.PalletNo.Contains(q) || (x.CurrentTag != null && x.CurrentTag.Contains(q)));
            var total = await qry.CountAsync();
            // SQL Server 2008 R2 has no OFFSET: read TOP (offset+limit) and skip here (lists stay small: limit <= 5000)
            var items = (await qry.OrderBy(x => x.PalletNo).Take(off + lim).ToListAsync()).Skip(off).Select(Row.Of);
            return Results.Ok(new { total, items });
        });

        g.MapGet("/pallets/{pallet_no}", async (string pallet_no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var key = pallet_no.Trim();
            var pal = await db.Pallets.FindAsync(key) ?? await db.Pallets.FirstOrDefaultAsync(x => x.CurrentTag == key)
                      ?? throw new ApiError(404, "Pallet not found");
            if (p.Plant != null && p.Plant != pal.HomePlant && p.Plant != pal.LocationPlant)
                return Results.Ok(new { pallet = Row.Of(pal), history = Array.Empty<object>(), tag_history = Array.Empty<object>(), other_plant = true });
            var hist = await db.PalletHistory.Where(x => x.PalletNo == pal.PalletNo).OrderByDescending(x => x.Ts).Take(200).ToListAsync();
            return Results.Ok(new { pallet = Row.Of(pal), history = hist.Select(Row.Of), tag_history = Array.Empty<object>() });
        });

        g.MapPost("/pallets", async (PalletIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var plant = await db.Plants.FindAsync(body.home_plant.ToUpperInvariant()) ?? throw new ApiError(400, "Unknown plant");
            if (!string.IsNullOrEmpty(body.tag_no)) throw new ApiError(400, "Tag assignment comes in the next .NET step - create the pallet without a tag for now");
            var no = string.IsNullOrEmpty(body.pallet_no)
                ? $"{plant.PalletPrefix ?? plant.Code + "-"}{await db.NextSeq(plant.Code + ":PALLET"):D6}" : body.pallet_no;
            if (await db.Pallets.FindAsync(no) != null) throw new ApiError(400, $"Pallet {no} already exists (numbers are never reused)");
            var pal = new Pallet { PalletNo = no, HomePlant = plant.Code, PalletType = body.pallet_type, Size = body.size, TareKg = body.tare_kg,
                                   PurchaseDate = body.purchase_date, Notes = body.notes, Status = "AVAILABLE", LocationPlant = plant.Code };
            db.Pallets.Add(pal);
            db.PalletHistory.Add(new PalletHistory { PalletNo = no, EventType = "REGISTER", ToStatus = "AVAILABLE", PlantCode = plant.Code, UserId = p.User.UserId });
            auth.Audit(p, "PALLET_CREATE", "pallet", no, ctx, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(pal));
        });
    }
}
