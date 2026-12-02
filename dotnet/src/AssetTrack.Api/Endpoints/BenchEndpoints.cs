using System.Text.Json;
using AssetTrack.Api.Bench;
using AssetTrack.Api.Data;
using AssetTrack.Api.Security;

namespace AssetTrack.Api.Endpoints;

/// <summary>/dispatch-bench: settings, pull now, SQL test. Developed by RYZ Systems</summary>
public static class BenchEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");
        foreach (var path in new[] { "/integrations/dispatch-bench", "/integrations/hmil-bench" })
        {
            g.MapGet(path, async (HttpContext ctx, AppDb db, AuthService auth, BenchPull pull) =>
            {
                var p = await auth.Current(ctx);
                if (!(p.Has("INTEGRATION_CONFIG") || p.Has("REPORTS_ALL") || p.Has("REPORTS_PLANT"))) throw new ApiError(403, "Not allowed");
                var c = await BenchCfg.Load(db);
                var s = BenchCfg.Keys.Where(k => k != "bench_sql_url").ToDictionary(k => k, k => (object?)c[k]);
                s["bench_enabled"] = c.Enabled; s["bench_interval_sec"] = c.IntervalSec; s["bench_days"] = c.Days; s["bench_source"] = c.Source;
                s["bench_sql_schema"] = c.Schema; s["bench_sql_database"] = c.Databases;
                foreach (var k in BenchCfg.Secret) s[k] = c[k] != null ? "••••••" : "";
                var st = JsonSerializer.SerializeToNode(BenchPull.State)!.AsObject();
                st["way"] = c.Way(pull.AppSqlConn != null);
                st["masters"] = JsonSerializer.SerializeToNode(BenchMasters.LastResult);
                return Results.Ok(new { settings = s, status = st });
            });

            g.MapPost(path, async (JsonElement body, HttpContext ctx, AppDb db, AuthService auth) =>
            {
                var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
                string? Get(string k) => body.TryGetProperty(k, out var v) ? v.ValueKind switch
                { JsonValueKind.String => v.GetString(), JsonValueKind.Null => null, JsonValueKind.True => "1", JsonValueKind.False => "0", _ => v.GetRawText() } : null;
                var src = (Get("bench_source") ?? "AUTO").ToUpperInvariant();
                if (src is not ("AUTO" or "API" or "SQL")) throw new ApiError(400, "Bench source must be AUTO, API or SQL");
                try { if (Get("bench_sql_schema") is { Length: > 0 } sc) BenchCfg.CheckSchema(sc); if (Get("bench_sql_database") is { Length: > 0 } dbs) BenchCfg.DbList(dbs); }
                catch (InvalidOperationException e) { throw new ApiError(400, e.Message); }
                foreach (var k in BenchCfg.Keys)
                {
                    if (k == "bench_sql_url" || !body.TryGetProperty(k, out _)) continue;
                    var v = k == "bench_source" ? src : k == "bench_plant" ? Get(k)?.ToUpperInvariant() : Get(k);
                    if (BenchCfg.Secret.Contains(k) && string.IsNullOrEmpty(v)) continue;
                    if (k == "bench_enabled") v = v == "1" ? "1" : "0";
                    var row = await db.Settings.FindAsync(k);
                    if (row is null) { row = new Setting { Key = k }; db.Settings.Add(row); }
                    row.Value = string.IsNullOrEmpty(v) ? null : v; row.UpdatedAt = DateTime.UtcNow;
                }
                auth.Audit(p, "BENCH_SETTINGS", "settings", "dispatch-bench", ctx);
                await db.SaveChangesAsync();
                return Results.Ok(new { ok = true });
            });

            g.MapPost(path + "/pull", async (HttpContext ctx, AuthService auth, AppDb db, BenchPull pull) =>
            {
                var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
                try { var r = await pull.Pull(); auth.Audit(p, "BENCH_PULL", "settings", "dispatch-bench", ctx, newValue: r); await db.SaveChangesAsync(); return Results.Ok(r); }
                catch (Exception e) when (e is not ApiError) { BenchPull.State.last_error = e.Message; throw new ApiError(502, $"Dispatch Bench pull failed: {e.Message}"); }
            });
        }

        g.MapPost("/integrations/dispatch-bench/test-sql", async (HttpContext ctx, AuthService auth, AppDb db, BenchPull pull) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            try { return Results.Ok(await new BenchSql(await BenchCfg.Load(db), pull.AppSqlConn).Test()); }
            catch (Exception e) { throw new ApiError(502, $"Bench SQL read failed: {e.Message}"); }
        });

        g.MapGet("/bench-trips/{no}/cards", async (string no, HttpContext ctx, AuthService auth, AppDb db) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Trip not found");
            p.RequirePlant(k.PlantCode);
            return Results.Ok(db.BenchTripCards.Where(x => x.TripNo == no).OrderBy(x => x.Id).AsEnumerable().Select(Row.Of));
        });
    }
}
