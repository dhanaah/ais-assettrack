using System.Text.Json.Nodes;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Bench;

/// <summary>Shared masters from the Dispatch Planning Bench, copied one way on every Bench pull (same as benchmasters.py):
/// Plant (code + name, Oracle org once) and Customer (Oracle customer no. = AssetTrack code; name, type, GSTIN, address, city,
/// state, active; one row per AIS plant serving it). AssetTrack-only fields are never touched. A plant / customer the Bench no
/// longer has is released (lock removed) - only when the Bench sent a complete list. Developed by RYZ Systems</summary>
public static class BenchMasters
{
    static readonly string[] CTypes = ["OEM", "OES", "AFM", "EXP"];
    /// <summary>Bench customer code -> Oracle customer no., refreshed on every sync (used for new trips).</summary>
    public static Dictionary<string, string> OracleMap { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public static object? LastResult { get; set; }

    static string S(JsonNode? n) => (n?.ToString() ?? "").Trim();
    static bool Flag(JsonNode? n) => n is null || S(n) is not ("0" or "false" or "False");
    static string? Nz(string s) => s.Length > 0 ? s : null;
    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;

    public static async Task<Dictionary<string, object?>> Sync(AppDb db, IBenchSource src)
    {
        var data = await src.Fetch("/api/masters/shared");
        var plants = (data["plants"] as JsonArray ?? []).OfType<JsonObject>().Where(p => S(p["code"]).Length > 0).ToList();
        var custs = (data["customers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        int changed = 0; var missing = new List<string>();
        foreach (var p in plants)
        {
            var code = Cut(S(p["code"]).ToUpperInvariant(), 10); var name = S(p["name"]);
            var obj = await db.Plants.FindAsync(code);
            if (obj is null) { obj = new Plant { Code = code, Name = name.Length > 0 ? name : code, Active = Flag(p["active"]) }; db.Plants.Add(obj); }
            if (name.Length > 0 && obj.Name != name || obj.FromBench != true) changed++;
            obj.Name = Cut(name.Length > 0 ? name : obj.Name ?? code, 100); obj.FromBench = true;
            if (string.IsNullOrEmpty(obj.EbsOrgId) && S(p["org_code"]) is { Length: > 0 } org) obj.EbsOrgId = Cut(org, 20);
        }
        await db.SaveChangesAsync();
        var omap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in custs)
        {
            var bcode = S(c["code"]).ToUpperInvariant(); var ora = S(c["oracle_cust_no"]);
            if (ora.Length == 0) { missing.Add(bcode); continue; }
            omap[bcode] = ora;
            var ct = S(c["ctype"]).ToUpperInvariant();
            string name = Cut(S(c["name"]) is { Length: > 0 } nm ? nm : ora, 120); string? ctype = CTypes.Contains(ct) ? ct : null,
                gstin = Nz(S(c["gstin"])), addr = Nz(S(c["address"])), city = Nz(S(c["city"])), state = Nz(S(c["state"]));
            var active = Flag(c["active"]);
            foreach (var pn in (c["plants"] as JsonArray ?? []).Select(x => S(x).ToUpperInvariant()))
            {
                if (await db.Plants.FindAsync(pn) is null) continue;
                var obj = await db.Customers.FirstOrDefaultAsync(x => x.Code == ora && x.PlantCode == pn);
                if (obj is null && bcode != ora)          // earlier row under the Bench short code -> renamed to the Oracle no.
                {
                    var old = await db.Customers.FirstOrDefaultAsync(x => x.Code == bcode && x.PlantCode == pn);
                    if (old != null && !await db.PickLists.AnyAsync(x => x.PlantCode == pn && x.CustomerCode == bcode)) { old.Code = ora; obj = old; }
                }
                if (obj is null) { obj = new Customer { Code = ora, PlantCode = pn, ReturnMode = "B", Chargeable = true }; db.Customers.Add(obj); }
                if (obj.Name != name || obj.Ctype != ctype || obj.Gstin != gstin || obj.Address != addr || obj.City != city || obj.State != state
                    || obj.Active != active || obj.FromBench != true || obj.BenchCode != bcode) changed++;
                (obj.Name, obj.Ctype, obj.Gstin, obj.Address, obj.City, obj.State, obj.Active) = (name, ctype, gstin, addr, city, state, active);
                obj.BenchCode = bcode; obj.FromBench = true;
            }
        }
        await db.SaveChangesAsync();
        var released = data["complete"]?.GetValue<bool>() == false ? 0 : await Release(db, plants, custs);
        OracleMap = omap;
        return new() { ["ok"] = true, ["plants"] = plants.Count, ["customers"] = omap.Count, ["changed"] = changed, ["missing_oracle_no"] = missing, ["released"] = released };
    }

    static async Task<int> Release(AppDb db, List<JsonObject> plants, List<JsonObject> custs)
    {
        var n = 0;
        if (plants.Count > 0)
        {
            var have = plants.Select(p => Cut(S(p["code"]).ToUpperInvariant(), 10)).ToHashSet();
            foreach (var o in await db.Plants.Where(x => x.FromBench == true).ToListAsync())
                if (!have.Contains(o.Code)) { o.FromBench = false; n++; }
        }
        if (custs.Count > 0)
        {
            var have = custs.SelectMany(c => (c["plants"] as JsonArray ?? []).Select(pl => (S(c["oracle_cust_no"]), S(pl).ToUpperInvariant()))).ToHashSet();
            foreach (var o in await db.Customers.Where(x => x.FromBench == true).ToListAsync())
                if (!have.Contains((o.Code, o.PlantCode)))
                {
                    o.FromBench = false; n++;
                    o.Notes = Cut("No longer in the Dispatch Planning Bench - can be deleted. " + o.Notes, 250);
                }
        }
        if (n > 0) await db.SaveChangesAsync();
        return n;
    }
}
