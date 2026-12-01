using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Bench;

/// <summary>Dispatch Planning Bench link settings (same keys as the Python server). Developed by RYZ Systems</summary>
public class BenchCfg
{
    public static readonly string[] Keys = ["bench_enabled", "bench_url", "bench_user", "bench_password", "bench_plant", "bench_plant_map",
        "bench_customer_map", "bench_interval_sec", "bench_days", "bench_source", "bench_sql_server", "bench_sql_database", "bench_sql_user",
        "bench_sql_password", "bench_sql_url", "bench_sql_schema"];
    public static readonly string[] Secret = ["bench_password", "bench_sql_password"];
    public Dictionary<string, string?> V = new();
    public string? this[string k] => V.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : null;
    public bool Enabled => this["bench_enabled"] == "1";
    public int IntervalSec => Math.Max(10, int.TryParse(this["bench_interval_sec"], out var i) ? i : 30);
    public int Days => int.TryParse(this["bench_days"], out var d) ? d : 3;
    public string Source => (this["bench_source"] ?? "AUTO").ToUpperInvariant();
    public string Schema => this["bench_sql_schema"] ?? "dbo";
    public string Databases => this["bench_sql_database"] ?? "AIS_DPB_*";

    public static async Task<BenchCfg> Load(AppDb db) =>
        new() { V = await db.Settings.Where(x => Keys.Contains(x.Key)).ToDictionaryAsync(x => x.Key, x => x.Value) };

    public bool ApiReady => this["bench_url"] != null && this["bench_user"] != null;
    public bool SqlPossible(bool appOnSqlServer) => this["bench_sql_url"] != null || this["bench_sql_server"] != null || appOnSqlServer;
    public string Way(bool appOnSqlServer) => Source == "AUTO" ? (SqlPossible(appOnSqlServer) ? "SQL" : "API") : Source;

    public static string CheckSchema(string v) =>
        Regex.IsMatch(v.Trim(), "^[A-Za-z_][A-Za-z0-9_]{0,63}$") ? v.Trim() : throw new InvalidOperationException($"Bench SQL schema not valid: '{v}'");

    public static List<string> DbList(string v)
    {
        var o = new List<string>();
        foreach (var x in v.Replace(',', ';').Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            o.Add(Regex.IsMatch(x, @"^[A-Za-z0-9_]{1,100}\*?$") ? x : throw new InvalidOperationException($"Bench SQL database name not valid: '{x}'"));
        return o;
    }
}

/// <summary>Answers the two Bench questions (recent trips; cards of one trip) + shared masters - by API or SQL.</summary>
public interface IBenchSource { Task<JsonObject> Fetch(string path); string Name { get; } }

/// <summary>The Bench web server (portable / SQLite Bench, or fallback).</summary>
public class BenchApi(BenchCfg cfg, HttpClient http) : IBenchSource
{
    static string? token;
    public string Name => "API";
    async Task<string> Login()
    {
        var r = await http.PostAsJsonAsync(cfg["bench_url"]!.TrimEnd('/') + "/api/auth/login", new { username = cfg["bench_user"], password = cfg["bench_password"] });
        r.EnsureSuccessStatusCode();
        return token = (await r.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>();
    }
    async Task<HttpResponseMessage> Get(string path, string tok)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, cfg["bench_url"]!.TrimEnd('/') + path);
        req.Headers.Authorization = new("Bearer", tok);
        return await http.SendAsync(req);
    }
    public async Task<JsonObject> Fetch(string path)
    {
        var r = await Get(path, token ?? await Login());
        if (r.StatusCode == System.Net.HttpStatusCode.Unauthorized) r = await Get(path, await Login());
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!;
    }
}

/// <summary>Reads the Bench tables directly (AIS_DPB_MASTER / AIS_DPB_&lt;PLANT&gt;): picklist_dispatch, pick_log,
/// pdi_inspections, part_master, trips, ais_plants, ais_customers, customer_master. Read only. SQL Server 2008 R2 safe T-SQL.</summary>
public class BenchSql(BenchCfg cfg, string? appConn) : IBenchSource
{
    public string Name => "SQL";
    readonly Dictionary<string, Dictionary<string, string>> parts = new();
    string? defaultPlant; bool defaultRead;

    public string ConnString()
    {
        var server = cfg["bench_sql_server"];
        SqlConnectionStringBuilder b;
        if (server is null)
        {
            if (appConn is null) throw new InvalidOperationException("Bench SQL Server name not set (AssetTrack itself is not on SQL Server)");
            b = new SqlConnectionStringBuilder(appConn);
        }
        else b = new SqlConnectionStringBuilder { DataSource = server, IntegratedSecurity = true, TrustServerCertificate = true, Encrypt = false };
        if (cfg["bench_sql_user"] is { } u) { b.IntegratedSecurity = false; b.UserID = u; b.Password = cfg["bench_sql_password"] ?? ""; }
        b.InitialCatalog = "master"; b.ApplicationName = "AIS AssetTrack (Bench read)";
        return b.ConnectionString;
    }

    string T(string db, string table) => $"[{db}].[{BenchCfg.CheckSchema(cfg.Schema)}].[{table}]";
    static string? S(object? v) { var s = v is null or DBNull ? null : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Trim(); return string.IsNullOrEmpty(s) ? null : s; }
    public static string? DbPlant(string? db) { if (db is null || !db.Contains('_')) return null; var t = db[(db.LastIndexOf('_') + 1)..].ToUpperInvariant(); return t == "MASTER" ? null : t; }

    static async Task<List<Dictionary<string, object?>>> Rows(SqlConnection c, string sql, params (string, object)[] args)
    {
        await using var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        await using var rd = await cmd.ExecuteReaderAsync();
        var o = new List<Dictionary<string, object?>>();
        while (await rd.ReadAsync())
        {
            var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rd.FieldCount; i++) d[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            o.Add(d);
        }
        return o;
    }

    public async Task<List<string>> Databases(SqlConnection c)
    {
        var o = new List<string>();
        foreach (var x in BenchCfg.DbList(cfg.Databases))
            if (x.EndsWith('*'))
                foreach (var r in await Rows(c, "SELECT name FROM sys.databases WHERE name LIKE @p AND state_desc = 'ONLINE' AND HAS_DBACCESS(name) = 1 ORDER BY name",
                                             ("@p", x[..^1].Replace("_", "[_]") + "%")))
                    o.Add((string)r["name"]!);
            else o.Add(x);
        return o.Distinct().ToList();
    }

    async Task<string?> DefaultPlant(SqlConnection c, string db)
    {
        if (defaultRead) return defaultPlant;
        defaultRead = true;
        try { var r = await Rows(c, $"SELECT code FROM {T(db, "ais_plants")} ORDER BY is_default DESC, code"); defaultPlant = r.Count > 0 ? S(r[0]["code"])?.ToUpperInvariant() : null; }
        catch { }
        return defaultPlant;
    }

    async Task<string?> AisCode(SqlConnection c, string db, string? code)
    {
        if (!parts.TryGetValue(db, out var m))
        {
            m = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var r in await Rows(c, $"SELECT ais_code, hmil_part_no FROM {T(db, "part_master")}"))
                    if (S(r["ais_code"]) is { } a) { m[a] = a; if (S(r["hmil_part_no"]) is { } h) m.TryAdd(h, a); }
            }
            catch { }
            parts[db] = m;
        }
        return code != null && m.TryGetValue(code, out var v) ? v : code;
    }

    static JsonObject Detail(Dictionary<string, object?> d)
    {
        JsonObject? q = null;
        try { if (S(d.GetValueOrDefault("quality_notes")) is { } s) q = JsonNode.Parse(s) as JsonObject; } catch { }
        var checks = q?["params"] is JsonObject p ? string.Join(" ", p.Select(kv => $"{kv.Key}:{(kv.Value?.ToString().ToUpperInvariant() == "OK" ? "OK" : kv.Value?.ToString())}")) : "";
        var insp = q?["inspector"]?.ToString();
        return new JsonObject { ["inspector"] = string.IsNullOrWhiteSpace(insp) ? S(d.GetValueOrDefault("inspector_name")) : insp.Trim(), ["checks"] = checks.Length > 0 ? checks : null };
    }

    /// <summary>Bench shared masters: ais_plants / ais_customers in the master database, and which plants serve each customer
    /// (customer_master of every plant database). complete = false when a plant database could not be read.</summary>
    async Task<JsonObject> Shared(SqlConnection c)
    {
        var dbs = await Databases(c);
        var mdb = dbs.FirstOrDefault(d => DbPlant(d) is null) ?? dbs.FirstOrDefault() ?? throw new InvalidOperationException("no Bench database found");
        var dflt = await DefaultPlant(c, mdb);
        static int Act(object? v) => v is null ? 1 : Convert.ToInt32(v);
        var plants = new JsonArray();
        foreach (var r in await Rows(c, $"SELECT * FROM {T(mdb, "ais_plants")}"))
            plants.Add(new JsonObject { ["code"] = S(r.GetValueOrDefault("code"))?.ToUpperInvariant() ?? "", ["name"] = S(r.GetValueOrDefault("name")) ?? "",
                ["org_code"] = S(r.GetValueOrDefault("org_code")) ?? "", ["active"] = Act(r.GetValueOrDefault("active")) });
        var custs = new Dictionary<string, JsonObject>();
        foreach (var r in await Rows(c, $"SELECT * FROM {T(mdb, "ais_customers")}"))
        {
            var o = new JsonObject { ["active"] = Act(r.GetValueOrDefault("active")) };
            foreach (var k in new[] { "code", "name", "oracle_cust_no", "ctype", "gstin", "address", "city", "state" }) o[k] = S(r.GetValueOrDefault(k)) ?? "";
            custs[(S(r.GetValueOrDefault("code")) ?? "").ToUpperInvariant()] = o;
        }
        var serve = new Dictionary<string, SortedSet<string>>(); var complete = true;
        foreach (var dbn in dbs)
        {
            var pl = DbPlant(dbn) ?? dflt;
            try
            {
                foreach (var r in await Rows(c, $"SELECT code FROM {T(dbn, "customer_master")}"))
                    if (pl != null) { var k = (S(r["code"]) ?? "").ToUpperInvariant(); if (!serve.TryGetValue(k, out var set)) serve[k] = set = []; set.Add(pl); }
            }
            catch { complete = false; }
        }
        var arr = new JsonArray();
        foreach (var (k, v) in custs) { v["code"] = k; v["plants"] = new JsonArray(serve.GetValueOrDefault(k, []).Select(x => (JsonNode?)x).ToArray()); arr.Add(v); }
        return new JsonObject { ["plants"] = plants, ["customers"] = arr, ["complete"] = complete };
    }

    public async Task<JsonObject> Fetch(string path)
    {
        await using var c = new SqlConnection(ConnString());
        await c.OpenAsync();
        if (path.StartsWith("/api/masters/shared")) return await Shared(c);
        if (path.StartsWith("/api/dispatches/recent")) return new JsonObject { ["dispatches"] = await Trips(c) };
        if (path.StartsWith("/api/picks"))
        {
            var q = System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + path).Query);
            return new JsonObject { ["picks"] = await Picks(c, int.Parse(q["dispatch_id"]!), q["_db"] ?? "") };
        }
        throw new InvalidOperationException($"not a Bench read: {path}");
    }

    async Task<JsonArray> Trips(SqlConnection c)
    {
        var since = DateTime.Now.AddDays(-(cfg.Days + 1)).ToString("yyyy-MM-ddTHH:mm:ss");
        var o = new JsonArray();
        foreach (var db in await Databases(c))
        {
            var plant = DbPlant(db) ?? await DefaultPlant(c, db);
            var pls = await Rows(c, $"SELECT * FROM {T(db, "picklist_dispatch")} WHERE sent_at >= @s", ("@s", since));
            var veh = new Dictionary<string, string?>();
            try
            {
                foreach (var r in await Rows(c, $"SELECT id, vehicle FROM {T(db, "trips")} WHERE id IN (SELECT trip_id FROM {T(db, "picklist_dispatch")} WHERE sent_at >= @s)", ("@s", since)))
                    if (S(r["id"]) is { } id) veh[id] = S(r["vehicle"]);
            }
            catch { }
            foreach (var t in pls)
                o.Add(new JsonObject
                {
                    ["id"] = S(t["id"]), ["trip_id"] = S(t.GetValueOrDefault("trip_id")), ["ais_plant"] = plant, ["section"] = S(t.GetValueOrDefault("section")) ?? "MAIN",
                    ["customer_code"] = S(t.GetValueOrDefault("customer_code")), ["segment"] = S(t.GetValueOrDefault("segment")), ["shift_name"] = S(t.GetValueOrDefault("shift_name")),
                    ["vehicle"] = (S(t.GetValueOrDefault("trip_id")) is { } tid ? veh.GetValueOrDefault(tid) : null) ?? S(t.GetValueOrDefault("vehicle")),
                    ["dispatch_status"] = S(t.GetValueOrDefault("dispatch_status")), ["sent_at"] = S(t.GetValueOrDefault("sent_at") is DateTime dt ? dt.ToString("s") : t.GetValueOrDefault("sent_at")),
                    ["so_no"] = S(t.GetValueOrDefault("so_number")), ["_db"] = db
                });
        }
        return o;
    }

    async Task<JsonArray> Picks(SqlConnection c, int pid, string db)
    {
        var head = (await Rows(c, $"SELECT * FROM {T(db, "picklist_dispatch")} WHERE id = @p", ("@p", pid))).FirstOrDefault() ?? new();
        var rows = await Rows(c, $"SELECT * FROM {T(db, "pick_log")} WHERE dispatch_id = @p ORDER BY id", ("@p", pid));
        var dec = await Rows(c, $"SELECT * FROM {T(db, "pdi_inspections")} WHERE dispatch_id = @p ORDER BY id", ("@p", pid));
        var last = new Dictionary<string, Dictionary<string, object?>>();
        foreach (var r in dec) if (S(r.GetValueOrDefault("lpn")) is { } l) last[l.ToUpperInvariant()] = r;
        var seg = S(head.GetValueOrDefault("segment"));
        var o = new JsonArray(); var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            if (S(r.GetValueOrDefault("picked_lpn")) is not { } lpn) continue;
            seen.Add(lpn.ToUpperInvariant());
            var d = last.GetValueOrDefault(lpn.ToUpperInvariant()) ?? new();
            var x = new JsonObject { ["picked_lpn"] = lpn, ["item_code"] = await AisCode(c, db, S(r.GetValueOrDefault("item_code"))),
                ["qty"] = r.GetValueOrDefault("qty") is { } q ? Convert.ToDouble(q) : 0, ["sub_inv"] = S(r.GetValueOrDefault("sub_inv")),
                ["pdi_status"] = S(d.GetValueOrDefault("status")) ?? "Pending", ["pdi_reason"] = S(d.GetValueOrDefault("rejection_reason")), ["segment"] = seg };
            foreach (var kv in Detail(d)) x[kv.Key] = kv.Value?.DeepClone();
            o.Add(x);
        }
        foreach (var (lpn, d) in last)
            if (seen.Add(lpn))
            {
                var x = new JsonObject { ["picked_lpn"] = lpn, ["item_code"] = await AisCode(c, db, S(d.GetValueOrDefault("item_code"))), ["qty"] = 0,
                    ["pdi_status"] = S(d.GetValueOrDefault("status")), ["pdi_reason"] = S(d.GetValueOrDefault("rejection_reason")), ["gone"] = true, ["segment"] = seg };
                foreach (var kv in Detail(d)) x[kv.Key] = kv.Value?.DeepClone();
                o.Add(x);
            }
        if (S(head.GetValueOrDefault("closed_partial")) != "1" && S(head.GetValueOrDefault("items_json")) is { } ij)
        {
            JsonArray? items = null; try { items = JsonNode.Parse(ij) as JsonArray; } catch { }
            foreach (var it in items?.OfType<JsonObject>() ?? [])
            {
                var code = (it["item_code"] ?? it["itemCode"])?.ToString();
                foreach (var xn in it["lpns"] as JsonArray ?? [])
                {
                    var lpn = (xn is JsonObject xo ? xo["lpn"]?.ToString() : xn?.ToString())?.Trim();
                    if (string.IsNullOrEmpty(lpn) || !seen.Add(lpn.ToUpperInvariant())) continue;
                    o.Add(new JsonObject { ["picked_lpn"] = lpn, ["item_code"] = await AisCode(c, db, code),
                        ["qty"] = xn is JsonObject x2 && x2["qty"] is { } qn ? qn.GetValue<double>() : 0, ["pdi_status"] = "PLANNED",
                        ["segment"] = it["segment"]?.ToString() ?? seg });
                }
            }
        }
        return o;
    }

    /// <summary>"Test SQL read": per plant database the counts of pick lists, picked LPNs and PDI decisions.</summary>
    public async Task<object> Test()
    {
        await using var c = new SqlConnection(ConnString());
        await c.OpenAsync();
        var dbs = await Databases(c);
        if (dbs.Count == 0) throw new InvalidOperationException($"no Bench database found for {cfg.Databases} that this login can open");
        var o = new List<object>();
        foreach (var db in dbs)
        {
            async Task<object?> One(string sql) { await using var cmd = new SqlCommand(sql, c); return await cmd.ExecuteScalarAsync(); }
            o.Add(new { database = db, plant = DbPlant(db) ?? await DefaultPlant(c, db) ?? cfg["bench_plant"] ?? "default",
                picklists = await One($"SELECT COUNT(*) FROM {T(db, "picklist_dispatch")}"), picked = await One($"SELECT COUNT(*) FROM {T(db, "pick_log")}"),
                pdi = await One($"SELECT COUNT(*) FROM {T(db, "pdi_inspections")}"), last_sent = (await One($"SELECT MAX(sent_at) FROM {T(db, "picklist_dispatch")}"))?.ToString() });
        }
        return new { ok = true, databases = o };
    }
}
