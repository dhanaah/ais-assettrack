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
    void LogSys(string sys, string op, string reference, bool ok, string msg, object? req = null, object? resp = null) =>
        db.IntegrationLogs.Add(new IntegrationLog { System = sys, Op = op, Ref = reference, Ok = ok ? 1 : 0, Message = msg.Length > 500 ? msg[..500] : msg,
            Request = req is null ? null : JsonSerializer.Serialize(req), Response = resp is null ? null : JsonSerializer.Serialize(resp) });

    public void QueueRetry(string kind, string reference, string error)
    {
        var q = db.RetryQueue.Local.FirstOrDefault(x => x.Kind == kind && x.Ref == reference && x.Status == "PENDING")
                ?? db.RetryQueue.FirstOrDefault(x => x.Kind == kind && x.Ref == reference && x.Status == "PENDING");
        if (q is null) { q = new RetryQueue { Kind = kind, Ref = reference }; db.RetryQueue.Add(q); }
        q.LastError = error.Length > 500 ? error[..500] : error;
    }

    /// <summary>GCS inward for a vehicle bringing pallets in (plant GCS endpoint /inward). (ok, gcs no., message)</summary>
    public async Task<(bool Ok, string? No, string Msg)> CreateGcsInward(string reference, string plant, string? vehicle, int qty, string? party)
    {
        var payload = new { slip_no = reference, vehicle, qty, customer = party };
        switch (Mode)
        {
            case "OFF": LogSys("GCS", "IN_CREATE", reference, false, "OFF", payload); return (false, null, "GCS unavailable - manual gate-pass mode");
            case "STUB":
                var g = $"GCS-I-{plant}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000:D5}";
                LogSys("GCS", "IN_CREATE", reference, true, "stub", payload, new { gcs = g }); return (true, g, "stub");
        }
        try
        {
            var ep = (await db.Plants.FindAsync(plant))?.GcsEndpoint ?? throw new InvalidOperationException("plant GCS endpoint not set");
            var resp = await Post(ep.TrimEnd('/') + "/inward", payload);
            var no = resp["gcs_no"]?.ToString();
            LogSys("GCS", "IN_CREATE", reference, true, "ok", payload, resp); return (true, no, "ok");
        }
        catch (Exception e) { LogSys("GCS", "IN_CREATE", reference, false, e.Message, payload); return (false, null, e.Message); }
    }

    public async Task<bool> CloseGcsInward(ReturnSlip sl, int received, bool queueOnFail = true)
    {
        if (Mode == "LIVE")
        {
            try
            {
                var ep = (await db.Plants.FindAsync(sl.PlantCode))?.GcsEndpoint ?? throw new InvalidOperationException("plant GCS endpoint not set");
                await Post(ep.TrimEnd('/') + $"/inward/{sl.GcsInNo}/close", new { qty = received });
                LogSys("GCS", "IN_CLOSE", sl.SlipNo, true, "ok"); return true;
            }
            catch (Exception e) { LogSys("GCS", "IN_CLOSE", sl.SlipNo, false, e.Message); if (queueOnFail) QueueRetry("GCS_IN_CLOSE", sl.SlipNo, e.Message); return false; }
        }
        LogSys("GCS", "IN_CLOSE", sl.SlipNo, Mode == "STUB", $"{Mode.ToLowerInvariant()} qty={received}");
        return true;
    }
    async Task<JsonObject> Get(string url, string query)
    {
        var c = http.CreateClient("ebs");
        c.Timeout = TimeSpan.FromSeconds(int.TryParse(Cfg("TimeoutSec", "PALLET_INTEGRATION_TIMEOUT"), out var t) ? t : 20);
        var req = new HttpRequestMessage(HttpMethod.Get, url + (url.Contains('?') ? "&" : "?") + query);
        if (Cfg("EbsAuth", "PALLET_EBS_AUTH") is { } a) req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(a)));
        var r = await c.SendAsync(req); r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<JsonObject>() ?? [];
    }

    /// <summary>Confirmation 1: EBS accepts the LPN sub-inventory transfer and returns its transaction id.</summary>
    public async Task<(bool Ok, string? TxnId, string Msg)> SubinvTransfer(LpnTxn t)
    {
        var payload = new { lpn = t.LpnNo, org = t.PlantCode, from_subinv = t.FromSubinv, to_subinv = t.ToSubinv, to_locator = t.ToLocator, qty = t.Qty, reason = t.Reason, @ref = t.PicklistNo };
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "SUBINV_XFER", t.LpnNo, false, "OFF", payload); return (false, null, "EBS unavailable - queued");
            case "STUB": var tid = $"MTL{t.Id:D7}"; LogSys("EBS", "SUBINV_XFER", t.LpnNo, true, "stub", payload, new { txn_id = tid }); return (true, tid, "stub");
        }
        try
        {
            var url = Cfg("EbsSubinvUrl", "PALLET_EBS_SUBINV_URL") ?? throw new InvalidOperationException("Integration:EbsSubinvUrl not set");
            var resp = await Post(url, payload);
            var st = (resp["status"]?.ToString() ?? "S").ToUpperInvariant();
            if (st is not ("S" or "SUCCESS" or "OK")) throw new InvalidOperationException(resp["message"]?.ToString() ?? $"EBS status {st}");
            var id = (resp["txn_id"] ?? resp["TRANSACTION_ID"])?.ToString();
            LogSys("EBS", "SUBINV_XFER", t.LpnNo, true, "ok", payload, resp); return (true, id, "ok");
        }
        catch (Exception e) { LogSys("EBS", "SUBINV_XFER", t.LpnNo, false, e.Message, payload); return (false, null, e.Message); }
    }

    /// <summary>Confirmation 2: EBS on-hand read back - the LPN really sits in the target sub-inventory.</summary>
    public async Task<(bool Ok, string? Sub, string Msg)> VerifyOnhand(LpnTxn t)
    {
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "ONHAND_VERIFY", t.LpnNo, false, "OFF"); return (false, null, "EBS unavailable");
            case "STUB": LogSys("EBS", "ONHAND_VERIFY", t.LpnNo, true, "stub", null, new { subinventory = t.ToSubinv }); return (true, t.ToSubinv, "stub");
        }
        try
        {
            var url = Cfg("EbsOnhandUrl", "PALLET_EBS_ONHAND_URL") ?? throw new InvalidOperationException("Integration:EbsOnhandUrl not set");
            var resp = await Get(url, $"lpn={Uri.EscapeDataString(t.LpnNo)}&org={Uri.EscapeDataString(t.PlantCode)}");
            var sub = (resp["subinventory"] ?? resp["SUBINVENTORY_CODE"])?.ToString() ?? "";
            var ok = string.Equals(sub, t.ToSubinv, StringComparison.OrdinalIgnoreCase);
            LogSys("EBS", "ONHAND_VERIFY", t.LpnNo, ok, ok ? "ok" : $"EBS shows {sub}", null, resp);
            return (ok, sub, ok ? "ok" : $"EBS on-hand shows {(sub.Length > 0 ? sub : "nothing")}, expected {t.ToSubinv}");
        }
        catch (Exception e) { LogSys("EBS", "ONHAND_VERIFY", t.LpnNo, false, e.Message); return (false, null, e.Message); }
    }

    /// <summary>Sales order in EBS after PDI: FG part dispatch from the blanket order (PO / schedule), else a returnable pallet SO.</summary>
    public async Task<(bool Ok, string? So, string Msg)> PostSaleOrder(PickList k)
    {
        object payload;
        if (k.PartNo != null)
        {
            var bo = k.BlanketId is { } bid ? await db.BlanketOrders.FindAsync(bid) : null;
            var lpns = db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo && x.PdiResult == "OK").Select(x => new { lpn = x.LpnNo, qty = x.Qty }).ToList();
            var plant = await db.Plants.FindAsync(k.PlantCode);
            payload = new { org_id = plant?.EbsOrgId, order_type = k.DispatchType == "STOCK_TRANSFER" ? "INTERNAL" : "STANDARD", customer = k.CustomerCode, to_plant = k.ToPlant,
                blanket_no = bo?.BlanketNo, po_number = k.PoNumber, item = k.PartNo, customer_item = bo?.CustomerPartNo, qty = k.PartQty, picklist_no = k.PicklistNo, lpns, pallets = k.Qty };
        }
        else payload = new { org_id = (string?)null, customer = k.CustomerCode, item = k.PalletType ?? "PALLET", qty = k.Qty, picklist_no = k.PicklistNo, returnable = true };
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "SO_CREATE", k.PicklistNo, false, "integration OFF", payload); return (false, null, "EBS unavailable (OFF) - queued");
            case "STUB": var so = $"SO{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 10_000_000}"; LogSys("EBS", "SO_CREATE", k.PicklistNo, true, "stub", payload, new { so }); return (true, so, $"stub SO {so}");
        }
        try
        {
            var url = Cfg("EbsSoUrl", "PALLET_EBS_SO_URL") ?? throw new InvalidOperationException("Integration:EbsSoUrl not set");
            var resp = await Post(url, payload);
            var so = (resp["so_number"] ?? resp["ORDER_NUMBER"])?.ToString();
            LogSys("EBS", "SO_CREATE", k.PicklistNo, true, "ok", payload, resp); return (true, so, "ok");
        }
        catch (Exception e) { LogSys("EBS", "SO_CREATE", k.PicklistNo, false, e.Message, payload); return (false, null, e.Message); }
    }
    /// <summary>WMS on-hand stock of a plant from EBS (STUB returns what AssetTrack already holds, so test data stays stable).</summary>
    public async Task<(bool Ok, List<Dictionary<string, object?>>? Rows, string Msg)> PullWmsStock(string plant)
    {
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "WMS_PULL", plant, false, "OFF"); return (false, null, "EBS unavailable - upload the WMS Excel instead");
            case "STUB":
                var rows = db.Lpns.Where(l => l.PlantCode == plant && (l.Status == "AVAILABLE" || l.Status == "RESERVED" || l.Status == "PICKED" || l.Status == "PDI_OK")).ToList()
                    .Select(l => new Dictionary<string, object?> { ["LPN"] = l.LpnNo, ["PART_NO"] = l.PartNo, ["QTY"] = l.Qty, ["SUBINVENTORY"] = l.WmsSubinv ?? l.Subinventory,
                        ["LOCATOR"] = l.Locator, ["PALLET_NO"] = l.PalletNo, ["PART_DESC"] = l.PartDesc }).ToList();
                LogSys("EBS", "WMS_PULL", plant, true, $"stub {rows.Count} rows"); return (true, rows, "stub");
        }
        try
        {
            var url = Cfg("EbsWmsStockUrl", "PALLET_EBS_WMS_STOCK_URL") ?? throw new InvalidOperationException("Integration:EbsWmsStockUrl not set");
            var org = (await db.Plants.FindAsync(plant))?.EbsOrgId ?? plant;
            var c = http.CreateClient("ebs");
            var req = new HttpRequestMessage(HttpMethod.Get, url + (url.Contains('?') ? "&" : "?") + "org=" + Uri.EscapeDataString(org));
            if (Cfg("EbsAuth", "PALLET_EBS_AUTH") is { } a) req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(a)));
            var r = await c.SendAsync(req); r.EnsureSuccessStatusCode();
            var node = JsonNode.Parse(await r.Content.ReadAsStringAsync());
            var arr = node as JsonArray ?? node?["rows"] as JsonArray ?? [];
            var rows = arr.OfType<JsonObject>().Select(o => o.ToDictionary(kv => kv.Key, kv => (object?)kv.Value?.ToString())).ToList();
            LogSys("EBS", "WMS_PULL", plant, true, $"{rows.Count} rows"); return (true, rows, "ok");
        }
        catch (Exception e) { LogSys("EBS", "WMS_PULL", plant, false, e.Message); return (false, null, e.Message); }
    }

    public string ModeName => Mode;
    /// <summary>Empty pallets back to the origin plant: EBS makes the delivery challan AND the e-way bill.</summary>
    public async Task<(bool Ok, string? Challan, string? Ewb, string Msg)> CreateReturnChallan(PickList k, List<string> pallets)
    {
        var fp = await db.Plants.FindAsync(k.PlantCode); var tp = k.ToPlant is null ? null : await db.Plants.FindAsync(k.ToPlant);
        var payload = new { from_org = fp?.EbsOrgId ?? k.PlantCode, to_org = tp?.EbsOrgId ?? k.ToPlant, from_gstin = fp?.Gstin, to_gstin = tp?.Gstin, picklist_no = k.PicklistNo,
            vehicle = k.VehicleNo, transporter = k.TransporterCode, qty = pallets.Count, pallets, purpose = "RETURN OF EMPTY RETURNABLE PALLETS", ewaybill = true };
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "RETURN_CHALLAN", k.PicklistNo, false, "OFF", payload); return (false, null, null, "EBS unavailable");
            case "STUB":
                var n = DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000;
                var c = $"ORC-RT-{k.PlantCode}-{n:D5}"; var ewb = n.ToString("D12");
                LogSys("EBS", "RETURN_CHALLAN", k.PicklistNo, true, "stub", payload, new { challan_no = c, ewaybill_no = ewb }); return (true, c, ewb, "stub");
        }
        try
        {
            var url = Cfg("EbsReturnChallanUrl", "PALLET_EBS_RETURN_CHALLAN_URL") ?? throw new InvalidOperationException("Integration:EbsReturnChallanUrl not set");
            var resp = await Post(url, payload);
            var c = resp["challan_no"]?.ToString(); var ewb = (resp["ewaybill_no"] ?? resp["EWB_NO"])?.ToString();
            if (string.IsNullOrEmpty(c) || string.IsNullOrEmpty(ewb)) throw new InvalidOperationException(resp["message"]?.ToString() ?? "EBS did not return challan / e-way bill number");
            LogSys("EBS", "RETURN_CHALLAN", k.PicklistNo, true, "ok", payload, resp); return (true, c, ewb, "ok");
        }
        catch (Exception e) { LogSys("EBS", "RETURN_CHALLAN", k.PicklistNo, false, e.Message, payload); return (false, null, null, e.Message); }
    }
    public async Task<(bool Ok, string? Inv, DateTime? Date, string Msg)> FetchInvoice(PickList k)
    {
        switch (Mode)
        {
            case "OFF": LogSys("EBS", "INVOICE_FETCH", k.PicklistNo, false, "OFF"); return (false, null, null, "EBS unavailable");
            case "STUB":
                var inv = $"INV{k.PlantCode}{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 1_000_000:D6}";
                LogSys("EBS", "INVOICE_FETCH", k.PicklistNo, true, "stub", new { so = k.SoNumber }, new { invoice_no = inv }); return (true, inv, DateTime.UtcNow, "stub");
        }
        try
        {
            var url = Cfg("EbsInvoiceUrl", "PALLET_EBS_INVOICE_URL") ?? throw new InvalidOperationException("Integration:EbsInvoiceUrl not set");
            var resp = await Get(url, "so=" + Uri.EscapeDataString(k.SoNumber ?? ""));
            var inv = (resp["invoice_no"] ?? resp["TRX_NUMBER"])?.ToString();
            if (string.IsNullOrEmpty(inv)) { LogSys("EBS", "INVOICE_FETCH", k.PicklistNo, false, "not yet invoiced", new { so = k.SoNumber }, resp); return (false, null, null, $"Invoice not yet generated in EBS for SO {k.SoNumber}"); }
            var dt = DateTime.TryParse((resp["invoice_date"] ?? resp["TRX_DATE"])?.ToString(), out var d) ? d : DateTime.UtcNow;
            LogSys("EBS", "INVOICE_FETCH", k.PicklistNo, true, "ok", new { so = k.SoNumber }, resp); return (true, inv, dt, "ok");
        }
        catch (Exception e) { LogSys("EBS", "INVOICE_FETCH", k.PicklistNo, false, e.Message); return (false, null, null, e.Message); }
    }

    public async Task<(bool Ok, string? Gcs, string Msg)> CreateGcsOutward(PickList k)
    {
        var payload = new { challan_no = k.ChallanNo, vehicle = k.VehicleNo, qty = k.Qty, customer = k.CustomerCode, transporter = k.TransporterCode };
        switch (Mode)
        {
            case "OFF": LogSys("GCS", "OUT_CREATE", k.PicklistNo, false, "OFF", payload); return (false, null, "GCS unavailable - manual gate-pass mode");
            case "STUB":
                var g = $"GCS-O-{k.PlantCode}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000:D5}";
                LogSys("GCS", "OUT_CREATE", k.PicklistNo, true, "stub", payload, new { gcs = g }); return (true, g, "stub");
        }
        try
        {
            var ep = (await db.Plants.FindAsync(k.PlantCode))?.GcsEndpoint ?? throw new InvalidOperationException("plant GCS endpoint not set");
            var resp = await Post(ep.TrimEnd('/') + "/outward", payload);
            var g = resp["gcs_no"]?.ToString(); LogSys("GCS", "OUT_CREATE", k.PicklistNo, true, "ok", payload, resp); return (true, g, "ok");
        }
        catch (Exception e) { LogSys("GCS", "OUT_CREATE", k.PicklistNo, false, e.Message, payload); return (false, null, e.Message); }
    }
}
