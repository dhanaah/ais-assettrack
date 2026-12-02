using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Endpoints;

public record PlantFtpIn(string plant, bool gcs_enabled = false, string? gcs_folder = null, string? gcs_done_folder = null,
    string? gcs_host = null, int? gcs_port = null, string? gcs_user = null, string? gcs_password = null);

/// <summary>GCS inbox upload and loading records. Developed by RYZ Systems</summary>
public static class GcsEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1");

        g.MapPost("/integrations/gcs-inbox/upload", async (HttpContext ctx, AppDb db, AuthService auth, GcsApply gcs) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("INTEGRATION_CONFIG") || p.Has("LOGISTICS_APPROVE") || p.Has("CHALLAN_REQUEST"))) throw new ApiError(403, "Not allowed");
            if (!ctx.Request.HasFormContentType) throw new ApiError(400, "file required");
            var form = await ctx.Request.ReadFormAsync();
            var f = form.Files.GetFile("file") ?? throw new ApiError(400, "file required");
            var plant = p.Plant ?? (form["plant"].ToString() ?? "").ToUpperInvariant();
            if (plant.Length == 0) throw new ApiError(400, "plant required");
            using var ms = new MemoryStream(); await f.CopyToAsync(ms);
            var outp = new Dictionary<string, int> { ["created"] = 0, ["updated"] = 0, ["skipped"] = 0, ["cancelled"] = 0 };
            var list = new List<string?>();
            List<Dictionary<string, string>> rows;
            try { rows = GcsReader.ParseFile(f.FileName, ms.ToArray()); } catch (Exception e) { throw new ApiError(400, $"Cannot read {f.FileName}: {e.Message}"); }
            foreach (var (head, items) in GcsReader.GroupRows(rows))
            {
                var (what, k) = await gcs.Apply(plant, head, f.FileName, items);
                outp[what]++;
                if (k != null) list.Add(k.GcsNo);
                await db.SaveChangesAsync();
            }
            auth.Audit(p, "GCS_UPLOAD", "settings", "gcs-inbox", ctx, newValue: new { file = f.FileName, outp });
            await db.SaveChangesAsync();
            return Results.Ok(new { created = outp["created"], updated = outp["updated"], skipped = outp["skipped"], cancelled = outp["cancelled"], gcs = list });
        }).DisableAntiforgery();

        g.MapGet("/integrations/gcs-inbox", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            if (!(p.Has("INTEGRATION_CONFIG") || p.Has("REPORTS_ALL") || p.Has("LOGISTICS_APPROVE"))) throw new ApiError(403, "Not allowed");
            var c = await GcsCfg.Load(db);
            var settings = new Dictionary<string, object?>
            {
                ["gcs_enabled"] = c.Enabled, ["gcs_host"] = c.Host, ["gcs_port"] = c.Port, ["gcs_user"] = c.User, ["gcs_password"] = string.IsNullOrEmpty(c.Password) ? "" : "••••••",
                ["gcs_folder"] = c.Folder, ["gcs_pattern"] = c.Pattern, ["gcs_done_folder"] = c.DoneFolder, ["gcs_interval_sec"] = c.IntervalSec,
                ["gcs_plant"] = c.Plant, ["gcs_tls"] = c.Tls
            };
            var q = db.Plants.Where(x => x.Active);
            if (p.Plant != null) q = q.Where(x => x.Code == p.Plant);
            var plants = (await q.OrderBy(x => x.Code).ToListAsync()).Select(x => new
            {
                code = x.Code, name = x.Name, gcs_enabled = x.GcsEnabled == true, gcs_folder = x.GcsFolder, gcs_done_folder = x.GcsDoneFolder,
                gcs_host = x.GcsHost, gcs_port = x.GcsPort, gcs_user = x.GcsUser, has_password = !string.IsNullOrEmpty(x.GcsPassword),
                status = GcsInbox.PlantState.TryGetValue(x.Code, out var st) ? st : new PullState()
            });
            return Results.Ok(new { settings, status = GcsInbox.State, plants });
        });

        g.MapPost("/integrations/gcs-inbox", async (System.Text.Json.JsonElement body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            foreach (var k in GcsCfg.Keys)
            {
                if (!body.TryGetProperty(k, out var v)) continue;
                if (k == "gcs_password" && (v.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrEmpty(v.GetString()))) continue;
                string? val = k is "gcs_enabled" or "gcs_tls" ? (v.ValueKind == System.Text.Json.JsonValueKind.True ? "1" : "0")
                    : v.ValueKind == System.Text.Json.JsonValueKind.Null ? null : v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : v.GetRawText();
                if (val == "") val = null;
                if (k == "gcs_plant" && val != null) val = val.ToUpperInvariant();
                var row = await db.Settings.FindAsync(k);
                if (row is null) { row = new Setting { Key = k }; db.Settings.Add(row); }
                row.Value = val; row.UpdatedAt = DateTime.UtcNow;
            }
            auth.Audit(p, "GCS_SETTINGS", "settings", "gcs-inbox", ctx);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/integrations/gcs-inbox/plant", async (PlantFtpIn body, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            var pl = await db.Plants.FindAsync(body.plant.ToUpperInvariant()) ?? throw new ApiError(404, "Unknown plant");
            p.RequirePlant(pl.Code);
            if (body.gcs_enabled && string.IsNullOrWhiteSpace(body.gcs_folder)) throw new ApiError(400, "Set the FTP folder for this plant first");
            static string? T(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            pl.GcsEnabled = body.gcs_enabled; pl.GcsFolder = T(body.gcs_folder); pl.GcsDoneFolder = T(body.gcs_done_folder);
            pl.GcsHost = T(body.gcs_host); pl.GcsPort = body.gcs_port; pl.GcsUser = T(body.gcs_user);
            if (!string.IsNullOrEmpty(body.gcs_password)) pl.GcsPassword = body.gcs_password;
            auth.Audit(p, "GCS_PLANT_FTP", "plant", pl.Code, ctx, newValue: body with { gcs_password = null });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/integrations/gcs-inbox/pull", async (string? plant, HttpContext ctx, AppDb db, AuthService auth, GcsInbox inbox) =>
        {
            var p = await auth.Current(ctx); p.Require("INTEGRATION_CONFIG");
            Dictionary<string, object?> res;
            try { res = await inbox.Pull(plant ?? p.Plant); }
            catch (Exception e) { GcsInbox.State.last_error = e.Message; throw new ApiError(502, $"GCS inbox pull failed: {e.Message}"); }
            auth.Audit(p, "GCS_PULL", "settings", "gcs-inbox", ctx, newValue: res);
            await db.SaveChangesAsync();
            return Results.Ok(res);
        });

        g.MapGet("/picklists/{no}", async (string no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx);
            var k = await db.PickLists.FindAsync(no) ?? throw new ApiError(404, "Pick list not found");
            p.RequirePlant(k.PlantCode);
            var d = Row.Of(k);
            d["items"] = (await db.PickListItems.Where(x => x.PicklistNo == no).OrderBy(x => x.LineNo).ToListAsync()).Select(Row.Of);
            d["gcs_lpns"] = (await db.GcsLpns.Where(x => x.PicklistNo == no).OrderBy(x => x.Id).ToListAsync()).Select(Row.Of);
            return Results.Ok(d);
        });
    }
}
