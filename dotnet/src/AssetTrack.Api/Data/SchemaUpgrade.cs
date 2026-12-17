using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Data;

/// <summary>Adds columns that later releases need to a database created by an earlier release. EnsureCreated only builds an
/// empty database, so every new column is added here, once, and nothing is ever dropped or changed. Safe to run at every start.
/// Developed by RYZ Systems</summary>
public static class SchemaUpgrade
{
    static readonly (string Table, string Column, string SqlServer, string Sqlite)[] Columns =
    [
        ("pallets", "card_no", "nvarchar(16) NULL", "TEXT NULL"),
        ("pallets", "reg_state", "nvarchar(12) NULL", "TEXT NULL"),
        ("pallets", "seen_count", "int NULL", "INTEGER NULL"),
        ("pallets", "first_seen_at", "datetime2 NULL", "TEXT NULL"),
        ("pallet_types", "is_default", "bit NULL", "INTEGER NULL"),
    ];

    public static async Task Run(AppDb db)
    {
        var sqlite = db.Database.IsSqlite();
        foreach (var (t, c, ss, sl) in Columns)
        {
            if (sqlite)
            {
                var n = await db.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('{t}') WHERE name = '{c}'").SingleAsync();
                if (n == 0) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {t} ADD COLUMN {c} {sl}");
            }
            else
                await db.Database.ExecuteSqlRawAsync($"IF COL_LENGTH('{t}', '{c}') IS NULL ALTER TABLE {t} ADD {c} {ss}");
        }
    }
}
