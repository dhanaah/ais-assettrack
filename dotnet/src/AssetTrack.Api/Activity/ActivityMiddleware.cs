using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace AssetTrack.Api.Activity;

/// <summary>Activity log: every state-changing request (and logins, prints, exports) with user, plant, device, result and time taken;
/// secrets in the body are masked. Same naming as activity.py. A logging failure never breaks the request. Developed by RYZ Systems</summary>
public class ActivityMiddleware(RequestDelegate next, IServiceScopeFactory scopes)
{
    static readonly (string M, string Pre, string Act, string Ent)[] Actions =
    [
        ("POST", "/api/v1/auth/login", "LOGIN", "user"), ("POST", "/api/v1/auth/change-password", "CHANGE_PASSWORD", "user"), ("POST", "/api/v1/auth/set-pin", "SET_PIN", "user"),
        ("POST", "/api/v1/plants", "PLANT_SAVE", "plant"), ("POST", "/api/v1/roles", "ROLE_SAVE", "role"), ("POST", "/api/v1/users", "USER_SAVE", "user"),
        ("POST", "/api/v1/customers", "CUSTOMER_SAVE", "customer"), ("POST", "/api/v1/transporters", "TRANSPORTER_SAVE", "transporter"),
        ("POST", "/api/v1/tag-batches", "TAG_BATCH", "tag_batch"), ("POST", "/api/v1/pallets", "PALLET_REGISTER", "pallet"),
        ("POST", "/api/v1/import/masters", "IMPORT_MASTERS", "file"), ("POST", "/api/v1/sync/push", "SYNC_PUSH", "events"), ("GET", "/api/v1/sync/pull", "SYNC_PULL", "cache"),
        ("POST", "/api/v1/picklists", "PICKLIST_CREATE", "picklist"), ("POST", "/api/v1/slips", "RETURN_SLIP_CREATE", "slip"),
        ("POST", "/api/ext/v1/return-slip", "EXT_RETURN_SLIP", "slip"), ("POST", "/api/ext/v1/validate", "EXT_VALIDATE", "tags"), ("GET", "/api/ext/v1/holding", "EXT_HOLDING", "ledger"),
        ("GET", "/print/challan/", "PRINT_CHALLAN", "picklist"), ("GET", "/print/slip/", "PRINT_SLIP", "slip"), ("GET", "/api/v1/reports/export/", "EXPORT", "report"),
        ("POST", "/api/v1/reports/integration/retry", "INTEGRATION_RETRY", "queue"), ("POST", "/api/v1/jobs/retry", "JOB_RETRY", "queue"),
    ];
    static readonly Dictionary<string, string> Sub = new()
    {
        ["confirm"] = "PICKLIST_CONFIRM", ["challan"] = "CHALLAN_CREATE", ["approve"] = "LOGISTICS_APPROVE", ["gate-out"] = "GATE_OUT", ["reduce-qty"] = "PICKLIST_REDUCE_QTY",
        ["gate-in"] = "GATE_IN", ["close"] = "SLIP_CLOSE", ["resolve"] = "EXCEPTION_RESOLVE", ["assign-tag"] = "TAG_ASSIGN", ["status"] = "PALLET_STATUS", ["unlock"] = "USER_UNLOCK",
        ["block"] = "DEVICE_BLOCK", ["api-key"] = "CUSTOMER_API_KEY",
    };
    static readonly HashSet<string> SecretKeys = ["password", "old_password", "new_password", "pin", "supervisor_pin", "api_key"];

    public static (string? Act, string? Ent, string? Ref) Classify(string method, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4 && parts[1] == "v1" && method != "GET")        // sub-actions first: /slips/X/gate-in is a gate-in, not a slip create
        {
            if (Sub.TryGetValue(parts[^1], out var a)) return (a, parts[2].TrimEnd('s'), string.Join("/", parts[3..^1]));
            if (parts.Length >= 5 && parts[^2] == "resolve") return ("EXCEPTION_RESOLVE", "slip_line", $"{parts[3]}/{parts[^1]}");
        }
        foreach (var (m, pre, act, ent) in Actions)
            if (method == m && path.StartsWith(pre)) { var r = path[pre.Length..].Trim('/'); return (act, ent, r.Length > 0 ? r : null); }
        return (null, null, null);
    }

    static string? Scrub(byte[] body)
    {
        if (body.Length == 0) return null;
        JsonNode? j;
        try { j = JsonNode.Parse(body); } catch { return $"<{body.Length} bytes>"; }
        JsonNode? Walk(JsonNode? n) => n switch
        {
            JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, SecretKeys.Contains(kv.Key) ? (JsonNode?)"***" : Walk(kv.Value)))),
            JsonArray a => new JsonArray(a.Take(50).Select(Walk).Concat(a.Count > 50 ? [(JsonNode?)"…"] : []).ToArray()),
            null => null, _ => n.DeepClone(),
        };
        var s = Walk(j)?.ToJsonString() ?? "null";
        return s.Length > 4000 ? s[..4000] : s;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var method = ctx.Request.Method; var path = ctx.Request.Path.Value ?? "";
        var (action, entity, reference) = Classify(method, path);
        if (action is null) { await next(ctx); return; }
        byte[] body = [];
        if (method is "POST" or "PUT" or "DELETE" && !(ctx.Request.ContentType ?? "").Contains("multipart"))
        {
            ctx.Request.EnableBuffering();
            using var ms = new MemoryStream(); await ctx.Request.Body.CopyToAsync(ms); body = ms.ToArray(); ctx.Request.Body.Position = 0;
        }
        var orig = ctx.Response.Body; using var buf = new MemoryStream(); ctx.Response.Body = buf;
        var sw = Stopwatch.StartNew(); int status = 500; string? result = null;
        try
        {
            await next(ctx);
            status = ctx.Response.StatusCode;
            if (status >= 400)
            {
                var raw = Encoding.UTF8.GetString(buf.ToArray());
                try { result = JsonNode.Parse(raw)?["detail"]?.ToString(); } catch { result = raw; }
                if (result?.Length > 300) result = result[..300];
            }
        }
        catch (Exception e) { result = $"{e.GetType().Name}: {e.Message}"; if (result.Length > 300) result = result[..300]; throw; }
        finally
        {
            buf.Position = 0; await buf.CopyToAsync(orig); ctx.Response.Body = orig;
            try
            {
                string? user = null, device = ctx.Request.Headers["x-device-id"].ToString() is { Length: > 0 } dv ? dv : null;
                var authz = ctx.Request.Headers.Authorization.ToString();
                var tok = authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authz[7..] : ctx.Request.Query["tok"].ToString();
                if (tok.Length > 0) try { user = new JsonWebToken(tok).GetPayloadValue<string>("sub"); } catch { }
                if (user is null && ctx.Request.Headers["x-api-key"].ToString() is { Length: >= 8 } key) user = $"EXT:{key[..8]}…";
                var source = path.StartsWith("/api/ext/") ? "EXT" : ctx.Request.Headers["x-device"] == "HHT" || path.StartsWith("/api/v1/sync/") ? "HHT" : path.StartsWith("/api/v1/jobs") ? "SYSTEM" : "WEB";
                if (action == "LOGIN") try { var j = JsonNode.Parse(body); user = j?["user_id"]?.ToString(); device = j?["device_id"]?.ToString() ?? device; } catch { }
                if (action == "SYNC_PUSH")
                    try
                    {
                        var evs = JsonNode.Parse(body)?["events"] as JsonArray ?? [];
                        device ??= evs.FirstOrDefault()?["device_id"]?.ToString();
                        result ??= $"{evs.Count} event(s): " + string.Join(", ", evs.Select(e => e?["event_type"]?.ToString() ?? "?").Distinct().Order()) is var r && r.Length > 220 ? r[..220] : r;
                    }
                    catch { }
                if (result is null && status < 400) result = "ok";
                using var s = scopes.CreateScope(); var db = s.ServiceProvider.GetRequiredService<AppDb>();
                string? plant = null;
                if (user != null && !user.StartsWith("EXT:")) plant = await db.Users.Where(u => u.UserId == user).Select(u => u.PlantCode).FirstOrDefaultAsync();
                if (plant is null && ctx.Request.Headers["x-plant"].ToString() is { Length: > 0 and <= 10 } xp) plant = xp.ToUpperInvariant();   // central user working for a plant
                string? Cut(string? v, int n) => v is null ? null : v.Length > n ? v[..n] : v;
                db.ActivityLogs.Add(new ActivityLog
                {
                    Source = source, UserId = Cut(user, 40), PlantCode = plant, DeviceId = Cut(device, 60), Action = action, Entity = entity, Ref = Cut(reference, 80),
                    Method = method, Path = Cut(path, 200), Status = status, Result = result, Detail = Scrub(body), DurationMs = (int)sw.ElapsedMilliseconds,
                    Ip = ctx.Connection.RemoteIpAddress?.ToString(), AppVersion = Cut(ctx.Request.Headers["x-app-version"].ToString() is { Length: > 0 } av ? av : null, 15),
                });
                await db.SaveChangesAsync();
            }
            catch { /* the activity log never breaks the request */ }
        }
    }
}
