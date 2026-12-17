using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>From-scratch install on SQL Server: an empty database at compatibility level 100 (SQL Server 2008 R2),
/// the server makes every table itself, then sign-in, masters and every console page read work. Developed by RYZ Systems</summary>
public class SqlServerFreshTests
{
    [Fact]
    public async Task Fresh_install_on_sql_server_2008_r2_level()
    {
        var cs = Environment.GetEnvironmentVariable("AT_TEST_SQL");
        if (string.IsNullOrEmpty(cs)) return;                       // runs on the build server (SQL Server container)
        await using (var c = new SqlConnection(cs))
        {
            await c.OpenAsync();
            foreach (var sql in new[]
            {
                "IF DB_ID('AT_FRESH') IS NOT NULL BEGIN ALTER DATABASE AT_FRESH SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE AT_FRESH; END",
                "CREATE DATABASE AT_FRESH",
                "ALTER DATABASE AT_FRESH SET COMPATIBILITY_LEVEL = 100",          // behave like SQL Server 2008 R2
            })
            { await using var cmd = new SqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
        }
        var conn = new SqlConnectionStringBuilder(cs) { InitialCatalog = "AT_FRESH" }.ConnectionString;
        WebApplicationFactory<Program> App(bool demo) => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", conn);
            b.UseSetting("Database:Provider", "SqlServer");
            b.UseSetting("AssetTrack:JwtSecret", new string('Q', 40));
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0"); b.UseSetting("AssetTrack:RetryJob", "0");
            if (demo) b.UseSetting("AssetTrack:DemoData", "1");           // fills most tables (plants, customers, pallets, history, pick lists, LPN, slips, users ...)
        });

        using (var app = App(true))
        {
            var c = app.CreateClient();
            static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            var h = await J(await c.GetAsync("/api/v1/health"));
            Assert.Equal("ok", h.GetProperty("db").GetString());
            var t = (await J(await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@123" }))).GetProperty("token").GetString();
            var rq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password") { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
            rq.Headers.Authorization = new("Bearer", t);
            t = (await J(await c.SendAsync(rq))).GetProperty("token").GetString();
            c.DefaultRequestHeaders.Authorization = new("Bearer", t);

            // every list the console opens - all must answer 200 on SQL Server
            foreach (var u in new[] { "/api/v1/auth/me", "/api/v1/plants", "/api/v1/customers", "/api/v1/transporters", "/api/v1/pallet-types", "/api/v1/tag-batches", "/api/v1/users", "/api/v1/roles",
                "/api/v1/pallets?limit=50", "/api/v1/pallets/SCREEN-DEMO-1", "/api/v1/dashboard?weeks=8", "/api/v1/dashboard?plant=AAC&weeks=4", "/api/v1/reports/live?limit=8",
                "/api/v1/reports/plant-position?plant=AAC", "/api/v1/reports/overdue", "/api/v1/reports/tag-stock", "/api/v1/reports/tag-history", "/api/v1/reports/audit",
                "/api/v1/picklists", "/api/v1/picklists/PL-AAC-12905/pdi-match", "/api/v1/picklists/PL-AAC-30017/lpns", "/api/v1/lpns?status=AVAILABLE,RESERVED,PICKED", "/api/v1/reservations",
                "/api/v1/wms/uploads", "/api/v1/blankets", "/api/v1/subinv-rules", "/api/v1/slips", "/api/v1/slips/RS-AAC-000431", "/api/v1/gate-entries?days=7",
                "/api/v1/scan-misses?open_only=true", "/api/v1/scan-misses/summary", "/api/v1/zones?plant=AAC", "/api/v1/sync/monitor", "/api/v1/reports/integration",
                "/api/v1/activity", "/api/v1/activity/summary?days=7", "/api/v1/reminders", "/api/v1/reminders/log", "/api/v1/integrations/gcs-inbox", "/api/v1/integrations/dispatch-bench",
                "/api/v1/link-requests?status=", "/api/v1/lpn-txns?status=PENDING,SENT,FAILED", "/api/v1/reports/export/pallets.xlsx", "/api/v1/card-pallets/pending", "/api/v1/reports/qr-migration",
                "/api/v1/reports/export/new-pallets.xlsx", "/api/v1/reports/export/card-pallets.xlsx", "/" })
            {
                var r = await c.GetAsync(u);
                Assert.True(r.StatusCode == HttpStatusCode.OK, $"{u} -> {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
            }
            // writes: a new plant, a user, a blanket
            Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/api/v1/plants", new { code = "AAB", name = "Bawal", holding_days_default = 30, challan_source = "APP", gcs_copies = 1 })).StatusCode);
            var u2 = await c.PostAsJsonAsync("/api/v1/users", new { user_id = "fresh.user", full_name = "Fresh", plant_code = "AAB", roles = new[] { "FGWH" }, password = "Fresh@2026x" });
            Assert.True(u2.IsSuccessStatusCode, await u2.Content.ReadAsStringAsync());
        }
        // a database made by alpha.40 has no card columns: take them away, the next start must add them back and keep the data
        await using (var c = new SqlConnection(conn))
        {
            await c.OpenAsync();
            foreach (var sql in new[] { "ALTER TABLE pallets DROP COLUMN card_no, reg_state, seen_count, first_seen_at", "ALTER TABLE pallet_types DROP COLUMN is_default" })
            { await using var cmd = new SqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
        }
        using (var again = App(false))                                   // restart on the same database: nothing re-created, data kept
        {
            var c = again.CreateClient();
            var login = await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@2026x" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var tok = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString();
            c.DefaultRequestHeaders.Authorization = new("Bearer", tok);
            foreach (var u in new[] { "/api/v1/pallets?limit=50", "/api/v1/pallet-types", "/api/v1/card-pallets/pending", "/api/v1/reports/qr-migration" })
            {
                var r = await c.GetAsync(u);
                Assert.True(r.StatusCode == HttpStatusCode.OK, $"after upgrade {u} -> {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
            }
        }
    }
}
