using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Data;

namespace AssetTrack.Api.Integration;

/// <summary>Oracle EBS link (same switches as integration.py). appsettings "Integration": Mode STUB (default - made-up numbers for
/// testing) / OFF (every call fails, nothing invented) / LIVE (calls the AIS EBS web services); EbsChallanUrl, EbsAuth "user:pass",
/// TimeoutSec. Every call is written to integration_log. Developed by RYZ Systems</summary>
public class Ebs(AppDb db, IConfiguration conf, IHttpClientFactory http)
{
    string Mode => (conf["Integration:Mode"] ?? Environment.GetEnvironmentVariable("PALLET_INTEGRATION_MODE") ?? "STUB").ToUpperInvariant();
    string? Cfg(string key, string env) => conf[$"Integration:{key}"] is { Length: > 0 } v ? v : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e : null;

    void Log(string op, string reference, bool ok, string msg, object? req = null, object? resp = null) =>
        db.IntegrationLogs.Add(new IntegrationLog
        {
            System = "EBS", Op = op, Ref = reference, Ok = ok ? 1 : 0, Message = msg.Length > 500 ? msg[..500] : msg,
            Request = req is null ? null : JsonSerializer.Serialize(req), Response = resp is null ? null : JsonSerializer.Serialize(resp),
        });

    async Task<JsonObject> Post(string url, object payload)
    {
        var c = http.CreateClient("ebs");
        c.Timeout = TimeSpan.FromSeconds(int.TryParse(Cfg("TimeoutSec", "PALLET_INTEGRATION_TIMEOUT"), out var t) ? t : 20);
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        if (Cfg("EbsAuth", "PALLET_EBS_AUTH") is { } a) req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(a)));
        var r = await c.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<JsonObject>() ?? [];
    }

    /// <summary>Returnable pallet challan from Oracle. (ok, challan no., message)</summary>
    public async Task<(bool Ok, string? No, string Msg)> CreateChallan(PickList k)
    {
        var payload = new { so_number = k.SoNumber, picklist_no = k.PicklistNo };
        switch (Mode)
        {
            case "OFF": Log("CHALLAN", k.PicklistNo, false, "OFF", payload); return (false, null, "EBS unavailable");
            case "STUB":
                var c = $"ORC-{k.PlantCode}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000:D5}";
                Log("CHALLAN", k.PicklistNo, true, "stub", payload, new { challan = c }); return (true, c, "stub");
        }
        var url = Cfg("EbsChallanUrl", "PALLET_EBS_CHALLAN_URL");
        if (url is null) { Log("CHALLAN", k.PicklistNo, false, "no URL", payload); return (false, null, "Oracle challan URL not set (appsettings Integration:EbsChallanUrl)"); }
        try
        {
            var resp = await Post(url, payload);
            var no = resp["challan_no"]?.ToString();
            if (string.IsNullOrWhiteSpace(no)) { Log("CHALLAN", k.PicklistNo, false, "no challan_no in the answer", payload, resp); return (false, null, "Oracle answered without a challan number"); }
            Log("CHALLAN", k.PicklistNo, true, "ok", payload, resp); return (true, no, "ok");
        }
        catch (Exception e) { Log("CHALLAN", k.PicklistNo, false, e.Message, payload); return (false, null, e.Message); }
    }
}
