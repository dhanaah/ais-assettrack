using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Data;

/// <summary>First start on an EMPTY database: tables, default roles and the admin (admin / Admin@123, must change).
/// On a database already made by the Python server nothing is created or changed. Developed by RYZ Systems</summary>
public static class Seed
{
    public static async Task Run(AppDb db, ServerOptions opt)
    {
        await db.Database.EnsureCreatedAsync();
        await SchemaUpgrade.Run(db);              // new columns on a database made by an earlier release
        foreach (var (code, r) in Perms.RoleSeed)
            if (await db.Roles.FindAsync(code) is null)
                db.Roles.Add(new Role { Code = code, Name = r.Name, Scope = r.Scope,
                    Permissions = r.Perms.Select(p => new RolePermission { RoleCode = code, Perm = p }).ToList() });
        await db.SaveChangesAsync();
        if (!await db.Users.AnyAsync())
        {
            db.Users.Add(new User { UserId = opt.AdminUser, FullName = "Central Admin", PasswordHash = AuthService.HashPw(opt.AdminPass),
                MustChangePw = true, SupervisorAllowed = true, Roles = [new UserRole { RoleCode = "CADMIN" }] });
            await db.SaveChangesAsync();
        }
    }
}
