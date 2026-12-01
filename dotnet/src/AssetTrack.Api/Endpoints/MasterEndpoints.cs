using System.Reflection;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record RoleIn(string code, string name, string? scope, List<string> perms);
public record UserIn(string user_id, string full_name, string? plant_code, string? customer_code, string? extra_plants, List<string> roles,
    string? password, string? email, string? mobile, bool supervisor_allowed = false, string? device_id = null, bool active = true,
    string? notes = null, List<string>? perms = null);

/// <summary>Plants, roles, users and customers - same rules and replies as masters.py. Developed by RYZ Systems</summary>
public static class MasterEndpoints
{
    /// <summary>Apply a JSON body to an entity: only the fields that were sent (snake_case), Bench-owned fields skipped.</summary>
    static List<string> Apply(object obj, JsonElement body, IEnumerable<string> skip, IEnumerable<string>? locked)
    {
        var dropped = new List<string>();
        var props = obj.GetType().GetProperties().Where(p => p.CanWrite && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
            .ToDictionary(p => Row.Snake(p.Name));
        foreach (var f in body.EnumerateObject())
        {
            if (skip.Contains(f.Name) || !props.TryGetValue(f.Name, out var p) || p.GetCustomAttribute<SecretAttribute>() != null && p.Name != "GcsPassword") continue;
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            object? v = f.Value.ValueKind == JsonValueKind.Null ? null : f.Value.Deserialize(t);
            if (locked != null && locked.Contains(p.Name)) { if (!Equals(v, p.GetValue(obj))) dropped.Add(f.Name); continue; }
            if (v is null && p.PropertyType.IsValueType && Nullable.GetUnderlyingType(p.PropertyType) == null) continue;
            p.SetValue(obj, v);
        }
        return dropped;
    }

    static string? Str(JsonElement b, string k) => b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        // ---------------------------------------------------------------- plants
        g.MapPost("/plants", async (JsonElement body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var code = (Str(body, "code") ?? "").Trim().ToUpperInvariant();
            if (code.Length == 0 || string.IsNullOrWhiteSpace(Str(body, "name"))) throw new ApiError(422, "code and name are required");
            var obj = await db.Plants.FindAsync(code);
            var old = obj is null ? null : Row.Of(obj);
            if (obj is null) { obj = new Plant { Code = code }; db.Plants.Add(obj); }
            Apply(obj, body, ["code"], obj.FromBench == true ? Perms.LockedPlant : null);
            auth.Audit(p, "PLANT_UPSERT", "plant", code, ctx, oldValue: old, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(obj));
        });

        // ---------------------------------------------------------------- roles
        g.MapGet("/roles", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            await auth.Current(ctx);
            var roles = await db.Roles.Include(x => x.Permissions).OrderBy(x => x.Code).ToListAsync();
            return Results.Ok(new
            {
                perms = Perms.All,
                roles = roles.Select(r => new { code = r.Code, name = r.Name, scope = r.Scope, perms = r.Permissions.Select(x => x.Perm).Order() })
            });
        });

        g.MapPost("/roles", async (RoleIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            var bad = body.perms.Where(x => !Perms.All.Contains(x)).ToList();
            if (bad.Count > 0) throw new ApiError(400, $"Unknown permissions: [{string.Join(", ", bad.Select(x => $"'{x}'"))}]");
            if (p.Plant != null) throw new ApiError(403, "Only the central admin can change roles");
            var over = body.perms.Where(x => !p.Has(x)).Distinct().Order().ToList();
            if (over.Count > 0) throw new ApiError(403, $"You cannot grant access you do not have: {string.Join(", ", over)}");
            var code = body.code.ToUpperInvariant();
            var r = await db.Roles.Include(x => x.Permissions).FirstOrDefaultAsync(x => x.Code == code);
            var old = r?.Permissions.Select(x => x.Perm).Order().ToList();
            if (r is null) { r = new Role { Code = code }; db.Roles.Add(r); }
            r.Name = body.name; r.Scope = body.scope ?? "PLANT";
            db.RolePermissions.RemoveRange(r.Permissions);
            r.Permissions = body.perms.Distinct().Order().Select(x => new RolePermission { RoleCode = code, Perm = x }).ToList();
            auth.Audit(p, "ROLE_UPSERT", "role", code, ctx, oldValue: old, newValue: body.perms);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/perm-groups", async (HttpContext ctx, AuthService auth) => { await auth.Current(ctx); return Results.Ok(Perms.Groups); });

        // ---------------------------------------------------------------- users
        g.MapGet("/users", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("PLANT_USERS_ADMIN") || p.Has("INTEGRATION_CONFIG") || p.Has("USER_ADMIN"))) throw new ApiError(403, "Admin only");
            var q = db.Users.Include(x => x.Roles).AsQueryable();
            var pl = p.ScopePlant(plant);
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            var list = await q.OrderBy(x => x.PlantCode).ThenBy(x => x.UserId).ToListAsync();
            var outp = new List<Dictionary<string, object?>>();
            foreach (var u in list)
            {
                var d = Row.Of(u);
                d["roles"] = u.RoleCodes.ToList(); d["has_pin"] = u.SupervisorPinHash != null;
                d["perms"] = (await auth.LoadPerms(u)).Order().ToList(); d["custom_access"] = u.PermsOverride != null;
                outp.Add(d);
            }
            return Results.Ok(outp);
        });

        g.MapPost("/users", async (UserIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Plant == null && (p.Has("USER_ADMIN") || p.Has("INTEGRATION_CONFIG"))))
                throw new ApiError(403, "Only the central admin can create users or change their plant / access");
            var uid = body.user_id.Trim().ToLowerInvariant();
            var roles = body.roles.Select(r => r.ToUpperInvariant()).ToList();
            var roleObjs = await db.Roles.Include(x => x.Permissions).Where(x => roles.Contains(x.Code)).ToDictionaryAsync(x => x.Code);
            var missing = roles.Where(r => !roleObjs.ContainsKey(r)).ToList();
            if (missing.Count > 0) throw new ApiError(400, $"Unknown roles [{string.Join(", ", missing.Select(x => $"'{x}'"))}]");
            var allScope = roles.Any(r => roleObjs[r].Scope == "ALL");
            var plant = string.IsNullOrEmpty(body.plant_code) ? null : body.plant_code.ToUpperInvariant();
            if (!allScope && plant == null) throw new ApiError(400, "Plant_Code required for plant roles");
            if (plant != null && await db.Plants.FindAsync(plant) is null) throw new ApiError(400, $"Plant {plant} not found");
            var u = await db.Users.Include(x => x.Roles).FirstOrDefaultAsync(x => x.UserId == uid);
            var want = body.perms != null ? body.perms.ToHashSet() : roleObjs.Values.SelectMany(r => r.Permissions.Select(x => x.Perm)).ToHashSet();
            var over = want.Where(x => !p.Has(x)).Order().ToList();
            if (over.Count > 0) throw new ApiError(403, $"You cannot grant access you do not have: {string.Join(", ", over)}");
            if (u != null && u.Id != p.User.Id && !(await auth.LoadPerms(u)).All(p.Has))
                throw new ApiError(403, "This user has more access than you - only an admin with that access can change it");
            var old = u is null ? null : Row.Of(u);
            if (!string.IsNullOrEmpty(body.password)) AuthService.PwRule(body.password);
            if (u is null)
            {
                if (string.IsNullOrEmpty(body.password)) throw new ApiError(400, "Password required for new user");
                u = new User { UserId = uid, PasswordHash = AuthService.HashPw(body.password), MustChangePw = true };
                db.Users.Add(u);
            }
            else if (!string.IsNullOrEmpty(body.password)) { u.PasswordHash = AuthService.HashPw(body.password); u.MustChangePw = true; }
            u.FullName = body.full_name; u.PlantCode = allScope && plant == null ? null : plant;
            u.Email = body.email; u.Mobile = body.mobile; u.SupervisorAllowed = body.supervisor_allowed;
            u.DeviceId = body.device_id; u.Active = body.active; u.Notes = body.notes;
            var extras = new List<string>();
            foreach (var x in (body.extra_plants ?? "").Replace(',', ';').Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (await db.Plants.FindAsync(x.ToUpperInvariant()) != null) extras.Add(x.ToUpperInvariant());
            var ex = string.Join(";", extras); u.ExtraPlants = ex.Length == 0 ? null : ex[..Math.Min(200, ex.Length)];
            if (roles.Contains("CUST_STAFF"))
            {
                var cc = (body.customer_code ?? "").Trim().ToUpperInvariant();
                if (plant == null) throw new ApiError(400, "Customer Staff needs a plant - choose the plant that serves the customer");
                if (cc.Length == 0) throw new ApiError(400, $"Customer Staff needs a customer - choose one of plant {plant}'s customers");
                var c = await db.Customers.FirstOrDefaultAsync(x => x.Code == cc && x.PlantCode == plant)
                        ?? await db.Customers.FirstOrDefaultAsync(x => x.BenchCode == cc && x.PlantCode == plant);
                if (c is null) throw new ApiError(400, $"Customer {cc} is not a customer of plant {plant} - since 1.37 the code is the Oracle customer no.");
                if (roles.Count > 1) throw new ApiError(400, "Customer Staff cannot have AIS roles as well");
                u.CustomerCode = c.Code;
            }
            else u.CustomerCode = null;
            if (u.Id != 0) db.UserRoles.RemoveRange(u.Roles);
            u.Roles = roles.Select(r => new UserRole { RoleCode = r }).ToList();
            if (body.perms != null)
            {
                var bad = body.perms.Where(x => !Perms.All.Contains(x)).ToList();
                if (bad.Count > 0) throw new ApiError(400, $"Unknown permissions [{string.Join(", ", bad.Select(x => $"'{x}'"))}]");
                u.PermsOverride = string.Join(",", body.perms.Distinct().Order());
            }
            else u.PermsOverride = null;
            auth.Audit(p, "USER_UPSERT", "user", uid, ctx, oldValue: old, newValue: body with { password = null });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, user_id = uid });
        });

        g.MapPost("/users/{user_id}/unlock", async (string user_id, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("PLANT_USERS_ADMIN") || p.Has("INTEGRATION_CONFIG"))) throw new ApiError(403, "Admin only");
            var u = await db.Users.FirstOrDefaultAsync(x => x.UserId == user_id) ?? throw new ApiError(404, "No such user");
            p.RequirePlant(u.PlantCode);
            u.LockedUntil = null; u.FailedLogins = 0;
            auth.Audit(p, "USER_UNLOCK", "user", user_id);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // ---------------------------------------------------------------- customers
        g.MapGet("/customers", async (string? plant, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var q = db.Customers.AsQueryable();
            var pl = p.ScopePlant(plant);
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            return Results.Ok((await q.OrderBy(x => x.PlantCode).ThenBy(x => x.Code).ToListAsync()).Select(Row.Of));
        });

        g.MapPost("/customers", async (JsonElement body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var code = Str(body, "code"); var plant = Str(body, "plant_code")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(plant) || string.IsNullOrEmpty(Str(body, "name")))
                throw new ApiError(422, "code, name and plant_code are required");
            var obj = await db.Customers.FirstOrDefaultAsync(x => x.Code == code && x.PlantCode == plant);
            var old = obj is null ? null : Row.Of(obj);
            if (obj is null) { obj = new Customer { Code = code, PlantCode = plant }; db.Customers.Add(obj); }
            Apply(obj, body, ["code", "plant_code", "id", "api_key_hash", "api_key_prefix", "from_bench", "bench_code"],
                  obj.FromBench == true ? Perms.LockedCustomer : null);
            auth.Audit(p, "CUSTOMER_UPSERT", "customer", $"{code}@{plant}", ctx, oldValue: old, newValue: body);
            await db.SaveChangesAsync();
            return Results.Ok(Row.Of(obj));
        });

        // ---------------------------------------------------------------- audit log
        foreach (var path in new[] { "/audit", "/reports/audit" })            // the console uses /reports/audit (as reports.py)
        g.MapGet(path, async (string? plant, int? limit, int? before_id, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("AUDIT_LOG");
            var q = db.AuditLog.AsQueryable();
            var pl = p.ScopePlant(plant);
            if (pl != null) q = q.Where(x => x.PlantCode == pl);
            if (before_id is > 0) q = q.Where(x => x.Id < before_id);     // keyset paging - no OFFSET (SQL Server 2008 R2)
            var rows = await q.OrderByDescending(x => x.Ts).ThenByDescending(x => x.Id).Take(Math.Clamp(limit ?? 300, 1, 2000)).ToListAsync();
            return Results.Ok(rows.Select(Row.Of));
        });
    }
}
