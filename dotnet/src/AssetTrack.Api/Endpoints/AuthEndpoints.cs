using AssetTrack.Api.Data;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record LoginIn(string user_id, string password, string? device_id, string? app_version);
public record ChangePwIn(string old_password, string new_password);

/// <summary>/api/v1/auth - same requests and replies as the Python server (auth.py). Developed by RYZ Systems</summary>
public static class AuthEndpoints
{
    public const string UpdateMsg = "This AssetTrack app is too old - install the latest APK from the AssetTrack server (version {0} or newer).";

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/auth");

        g.MapPost("/login", async (LoginIn body, HttpContext ctx, AppDb db, AuthService auth, ServerOptions opt) =>
        {
            var uid = (body.user_id ?? "").Trim().ToLowerInvariant();
            var u = await db.Users.Include(x => x.Roles).FirstOrDefaultAsync(x => x.UserId == uid);
            if (u is null || !u.Active) { AuthService.BurnTime(body.password); throw new ApiError(401, "Invalid user or password"); }
            if (body.device_id != null && !AuthService.ClientOk(body.app_version, opt.MinClient))
                throw new ApiError(426, string.Format(UpdateMsg, opt.MinClient));
            if (u.LockedUntil > DateTime.UtcNow) throw new ApiError(423, $"Account locked until {u.LockedUntil:HH:mm} UTC");
            if (!AuthService.CheckPw(body.password, u.PasswordHash))
            {
                u.FailedLogins++;
                if (u.FailedLogins >= opt.MaxFailedLogins) { u.LockedUntil = DateTime.UtcNow.AddMinutes(opt.LockMinutes); u.FailedLogins = 0; }
                await db.SaveChangesAsync();
                throw new ApiError(401, "Invalid user or password");
            }
            if (u.MustChangePw && u.UserId == opt.AdminUser && body.password == opt.AdminPass && !AuthService.IsLocal(ctx))
                throw new ApiError(403, $"First admin sign-in only on the server PC itself: open http://localhost:{ctx.Request.Host.Port ?? 80} there and set a new password");
            if (u.CustomerCode != null) throw new ApiError(403, "Customer staff sign in on the customer HHT (paired by AIS) only");
            u.FailedLogins = 0; u.LockedUntil = null; u.LastLogin = DateTime.UtcNow;
            if (body.device_id != null)
            {
                if (u.DeviceId != null && u.DeviceId != body.device_id) throw new ApiError(403, $"User is bound to device {u.DeviceId}");
                var d = await db.Devices.FindAsync(body.device_id);
                if (d is { Blocked: true }) throw new ApiError(403, "Device is blocked by admin");
                if (d is null) { d = new Device { DeviceId = body.device_id, PlantCode = u.PlantCode }; db.Devices.Add(d); }
                d.LastSeen = DateTime.UtcNow; d.LastUser = u.UserId; d.AppVersion = body.app_version;
                if (u.PlantCode != null) d.PlantCode = u.PlantCode;
            }
            var perms = await auth.LoadPerms(u);
            auth.Audit(new Principal(u, perms), "LOGIN", "user", u.UserId, ctx);
            await db.SaveChangesAsync();
            var pls = await auth.AllowedPlants(u);
            var names = await db.Plants.Where(x => pls.Contains(x.Code)).ToDictionaryAsync(x => x.Code, x => x.Name);
            return Results.Ok(new
            {
                token = auth.MakeToken(u), user_id = u.UserId, name = u.FullName, plant = u.PlantCode,
                plants = pls.Select(x => new { code = x, name = names.GetValueOrDefault(x, x) }),
                roles = u.RoleCodes, perms = perms.Order(), supervisor = u.SupervisorAllowed, must_change_pw = u.MustChangePw,
                server_version = Program.Version, min_client = opt.MinClient, picklist_source = opt.PicklistSource,
            });
        });

        g.MapGet("/me", async (HttpContext ctx, AuthService auth, ServerOptions opt) =>
        {
            var p = await auth.Current(ctx); var u = p.User;
            return Results.Ok(new
            {
                user_id = u.UserId, name = u.FullName, plant = u.PlantCode, roles = u.RoleCodes, perms = p.Perms.Order(),
                supervisor = u.SupervisorAllowed, must_change_pw = u.MustChangePw, picklist_source = opt.PicklistSource
            });
        });

        g.MapPost("/ticket", async (HttpContext ctx, AuthService auth) =>
            Results.Ok(new { ticket = auth.MakeTicket((await auth.Current(ctx)).User) }));

        g.MapPost("/change-password", async (ChangePwIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); var u = p.User;
            if (!AuthService.CheckPw(body.old_password, u.PasswordHash)) throw new ApiError(400, "Old password wrong");
            AuthService.PwRule(body.new_password);
            u.PasswordHash = AuthService.HashPw(body.new_password); u.MustChangePw = false;
            auth.Audit(p, "CHANGE_PASSWORD", "user", u.UserId);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, token = auth.MakeToken(u) });
        });
    }
}
