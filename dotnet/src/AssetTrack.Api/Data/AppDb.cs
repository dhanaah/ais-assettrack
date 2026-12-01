using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Data;

/// <summary>EF Core context. Names follow the Python schema (snake_case). Developed by RYZ Systems</summary>
public class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Plant> Plants => Set<Plant>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<AuditLog> AuditLog => Set<AuditLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Plant>().ToTable("plants").HasKey(x => x.Code);
        b.Entity<Plant>().Property(x => x.Code).HasMaxLength(10);
        b.Entity<Role>().ToTable("roles").HasKey(x => x.Code);
        b.Entity<RolePermission>().ToTable("role_permissions").HasKey(x => new { x.RoleCode, x.Perm });
        b.Entity<Role>().HasMany(x => x.Permissions).WithOne().HasForeignKey(x => x.RoleCode);
        b.Entity<User>().ToTable("users").HasKey(x => x.Id);
        b.Entity<User>().HasIndex(x => x.UserId).IsUnique();
        b.Entity<User>().Ignore(x => x.RoleCodes);
        b.Entity<UserRole>().ToTable("user_roles").HasKey(x => new { x.UserPk, x.RoleCode });
        b.Entity<User>().HasMany(x => x.Roles).WithOne().HasForeignKey(x => x.UserPk);
        b.Entity<Customer>().ToTable("customers").HasKey(x => x.Id);
        b.Entity<Customer>().HasIndex(x => new { x.Code, x.PlantCode }).IsUnique();
        b.Entity<Device>().ToTable("devices").HasKey(x => x.DeviceId);
        b.Entity<Setting>().ToTable("settings").HasKey(x => x.Key);
        b.Entity<AuditLog>().ToTable("audit_log").HasKey(x => x.Id);

        foreach (var e in b.Model.GetEntityTypes())          // PascalCase property -> snake_case column (Python names)
            foreach (var p in e.GetProperties())
                p.SetColumnName(Regex.Replace(p.Name, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant());
    }
}
