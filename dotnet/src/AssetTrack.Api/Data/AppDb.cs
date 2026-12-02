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
    public DbSet<IntegrationLog> IntegrationLogs => Set<IntegrationLog>();
    public DbSet<TagBatch> TagBatches => Set<TagBatch>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<TagHistory> TagHistory => Set<TagHistory>();
    public DbSet<ReturnSlip> ReturnSlips => Set<ReturnSlip>();
    public DbSet<ReturnSlipLine> ReturnSlipLines => Set<ReturnSlipLine>();
    public DbSet<GateEntry> GateEntries => Set<GateEntry>();
    public DbSet<ScanMiss> ScanMisses => Set<ScanMiss>();
    public DbSet<RetryQueue> RetryQueue => Set<RetryQueue>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<Lpn> Lpns => Set<Lpn>();
    public DbSet<SubInvRule> SubInvRules => Set<SubInvRule>();
    public DbSet<LpnTxn> LpnTxns => Set<LpnTxn>();
    public DbSet<BlanketOrder> BlanketOrders => Set<BlanketOrder>();
    public DbSet<WmsUpload> WmsUploads => Set<WmsUpload>();
    public DbSet<EmailLog> EmailLogs => Set<EmailLog>();
    public DbSet<CustomerDevice> CustomerDevices => Set<CustomerDevice>();
    public DbSet<CustomerReceipt> CustomerReceipts => Set<CustomerReceipt>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<Transporter> Transporters => Set<Transporter>();
    public DbSet<PalletType> PalletTypes => Set<PalletType>();
    public DbSet<Pallet> Pallets => Set<Pallet>();
    public DbSet<PalletHistory> PalletHistory => Set<PalletHistory>();
    public DbSet<Sequence> Sequences => Set<Sequence>();
    public DbSet<PickList> PickLists => Set<PickList>();
    public DbSet<PickListItem> PickListItems => Set<PickListItem>();
    public DbSet<GcsLpn> GcsLpns => Set<GcsLpn>();
    public DbSet<BenchTripCard> BenchTripCards => Set<BenchTripCard>();
    public DbSet<GcsLinkRequest> GcsLinkRequests => Set<GcsLinkRequest>();
    public DbSet<PickListLine> PickListLines => Set<PickListLine>();
    public DbSet<PickListLpn> PickListLpns => Set<PickListLpn>();

    /// <summary>next_seq(): numbers are never given twice - UPDATE first takes the row lock (works on SQL Server 2008 R2 and SQLite).</summary>
    public async Task<int> NextSeq(string key)
    {
        for (var i = 0; i < 3; i++)
        {
            var n = await Database.ExecuteSqlInterpolatedAsync($"UPDATE sequences SET value = value + 1 WHERE [key] = {key}");
            if (n == 1) return await Sequences.Where(x => x.Key == key).Select(x => x.Value).FirstAsync();
            try { await Database.ExecuteSqlInterpolatedAsync($"INSERT INTO sequences ([key], value) VALUES ({key}, 1)"); return 1; }
            catch (DbUpdateException) { } catch (Exception e) when (e.GetType().Name.Contains("Sql")) { }
        }
        throw new InvalidOperationException("Could not get the next number for " + key);
    }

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
        b.Entity<IntegrationLog>().ToTable("integration_log").HasKey(x => x.Id);
        b.Entity<TagBatch>().ToTable("tag_batches").HasKey(x => x.BatchNo);
        b.Entity<Tag>().ToTable("tags").HasKey(x => x.TagNo);
        b.Entity<Tag>().HasIndex(x => x.PlantCode); b.Entity<Tag>().HasIndex(x => x.PalletNo);
        b.Entity<TagHistory>().ToTable("tag_history").HasKey(x => x.Id);
        b.Entity<TagHistory>().HasIndex(x => x.PalletNo);
        b.Entity<ReturnSlip>().ToTable("return_slips").HasKey(x => x.SlipNo);
        b.Entity<ReturnSlip>().HasIndex(x => x.PlantCode); b.Entity<ReturnSlip>().HasIndex(x => x.Status);
        b.Entity<ReturnSlipLine>().ToTable("return_slip_lines").HasKey(x => x.Id);
        b.Entity<ReturnSlipLine>().HasIndex(x => new { x.SlipNo, x.PalletNo }).IsUnique().HasDatabaseName("uq_rs_pallet");
        b.Entity<GateEntry>().ToTable("gate_entries").HasKey(x => x.EntryNo);
        b.Entity<GateEntry>().HasIndex(x => x.RefNo); b.Entity<GateEntry>().HasIndex(x => x.CreatedAt);
        b.Entity<ScanMiss>().ToTable("scan_misses").HasKey(x => x.Id);
        b.Entity<ScanMiss>().HasIndex(x => x.Ts); b.Entity<ScanMiss>().HasIndex(x => x.PalletNo);
        b.Entity<RetryQueue>().ToTable("retry_queue").HasKey(x => x.Id);
        b.Entity<Event>().ToTable("events").HasKey(x => x.EventId);
        b.Entity<Event>().HasIndex(x => x.ReceivedTs); b.Entity<Event>().HasIndex(x => x.DeviceId);
        b.Entity<Lpn>().ToTable("lpns").HasKey(x => x.LpnNo);
        b.Entity<SubInvRule>().ToTable("subinv_rules").HasKey(x => x.Id);
        b.Entity<LpnTxn>().ToTable("lpn_txns").HasKey(x => x.Id);
        b.Entity<LpnTxn>().HasIndex(x => x.PicklistNo); b.Entity<LpnTxn>().HasIndex(x => x.Status);
        b.Entity<BlanketOrder>().ToTable("blanket_orders").HasKey(x => x.Id);
        b.Entity<WmsUpload>().ToTable("wms_uploads").HasKey(x => x.BatchId);
        b.Entity<WmsUpload>().HasIndex(x => x.Ts);
        b.Entity<EmailLog>().ToTable("email_log").HasKey(x => x.Id);
        b.Entity<EmailLog>().HasIndex(x => x.Ts);
        b.Entity<CustomerDevice>().ToTable("customer_devices").HasKey(x => x.Id);
        b.Entity<CustomerDevice>().HasIndex(x => x.KeyPrefix);
        b.Entity<CustomerReceipt>().ToTable("customer_receipts").HasKey(x => x.Id);
        b.Entity<ActivityLog>().ToTable("activity_log").HasKey(x => x.Id);
        b.Entity<ActivityLog>().HasIndex(x => x.Ts); b.Entity<ActivityLog>().HasIndex(x => new { x.UserId, x.Ts }).HasDatabaseName("ix_activity_user_ts");
        b.Entity<CustomerReceipt>().HasIndex(x => new { x.PicklistNo, x.PalletNo }).IsUnique().HasDatabaseName("uq_custrcpt");
        b.Entity<BlanketOrder>().HasIndex(x => new { x.PlantCode, x.CustomerCode, x.PartNo, x.PoNumber }).IsUnique().HasDatabaseName("uq_blanket");
        b.Entity<Lpn>().HasIndex(x => x.PalletNo); b.Entity<Lpn>().HasIndex(x => x.Status); b.Entity<Lpn>().HasIndex(x => x.PartNo);
        b.Entity<Transporter>().ToTable("transporters").HasKey(x => x.Code);
        b.Entity<PalletType>().ToTable("pallet_types").HasKey(x => x.Code);
        b.Entity<Pallet>().ToTable("pallets").HasKey(x => x.PalletNo);
        b.Entity<Pallet>().Property(x => x.TareKg).HasPrecision(8, 2);
        b.Entity<Pallet>().HasIndex(x => x.CurrentTag);
        b.Entity<PalletHistory>().ToTable("pallet_history").HasKey(x => x.Id);
        b.Entity<PalletHistory>().HasIndex(x => x.PalletNo);
        b.Entity<Sequence>().ToTable("sequences").HasKey(x => x.Key);
        b.Entity<PickList>().ToTable("picklists").HasKey(x => x.PicklistNo);
        b.Entity<PickList>().HasIndex(x => new { x.PlantCode, x.GcsNo });
        b.Entity<PickListItem>().ToTable("picklist_items").HasKey(x => x.Id);
        b.Entity<PickListItem>().HasIndex(x => x.PicklistNo);
        b.Entity<GcsLpn>().ToTable("gcs_lpns").HasKey(x => x.Id);
        b.Entity<GcsLpn>().HasIndex(x => x.PicklistNo);
        b.Entity<BenchTripCard>().ToTable("bench_trip_cards").HasKey(x => x.Id);
        b.Entity<BenchTripCard>().HasIndex(x => x.TripNo);
        b.Entity<GcsLinkRequest>().ToTable("gcs_link_requests").HasKey(x => x.Id);
        b.Entity<PickListLine>().ToTable("picklist_lines").HasKey(x => x.Id);
        b.Entity<PickListLine>().HasIndex(x => x.PicklistNo);
        b.Entity<PickListLpn>().ToTable("picklist_lpns").HasKey(x => x.Id);
        b.Entity<PickListLpn>().HasIndex(x => x.PicklistNo);

        foreach (var e in b.Model.GetEntityTypes())          // PascalCase property -> snake_case column (Python names)
            foreach (var p in e.GetProperties())
                p.SetColumnName(Regex.Replace(p.Name, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant());
    }
}
