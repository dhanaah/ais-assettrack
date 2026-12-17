using System.Text.Json;
using System.Text.Json.Nodes;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Sync;

public record EventIn(string event_id, string device_id, string event_type, JsonObject payload, DateTime local_ts, bool offline = false, string? app_version = null);
public record PushIn(List<EventIn> events);

/// <summary>HHT event push (idempotent by event_id), same rules as sync.py. On .NET so far: PALLET_SCAN_YARD (pallet yard receiving
/// against a return slip / other-plant challan / no document), DAMAGE_MARK, TAG_REPLACE_REQ, HEARTBEAT. One bad event never
/// breaks the batch: it is REJECTED and the rest go on. Developed by RYZ Systems</summary>
public class EventSync(AppDb db, Loading loading, Zones zones, Dock dock, Pdi pdi)
{
    static readonly string[] Later = [];
    const int RetentionDays = 90;

    public async Task<object> Push(PushIn body, Principal p, HttpContext ctx)
    {
        p.RequireHht();
        if (p.Plant is null) throw new ApiError(400, "Only plant users push events");
        if (await db.Devices.FindAsync(ctx.Request.Headers["x-device-id"].ToString().Trim()) is { Blocked: true }) throw new ApiError(403, "Device is blocked by admin");
        var results = new List<object>();
        foreach (var e in body.events.OrderBy(x => x.local_ts.ToUniversalTime()))
        {
            if (await db.Events.FindAsync(e.event_id) is { } ex) { results.Add(new { e.event_id, status = ex.Status, result = ex.Result, duplicate = true }); continue; }
            var dev = await db.Devices.FindAsync(e.device_id);
            if (dev is { Blocked: true }) { results.Add(new { e.event_id, status = "REJECTED", result = "device blocked" }); continue; }
            if (dev is null) { dev = new Device { DeviceId = e.device_id, PlantCode = p.Plant }; db.Devices.Add(dev); }
            dev.LastSeen = DateTime.UtcNow; dev.LastUser = p.User.UserId; dev.AppVersion = e.app_version;
            if (e.event_type == "HEARTBEAT")
            {
                dev.PendingReported = int.TryParse(e.payload["pending"]?.ToString(), out var pend) ? pend : 0;
                await db.SaveChangesAsync();
                results.Add(new { e.event_id, status = "APPLIED", result = "ok" }); continue;
            }
            var lt = e.local_ts.ToUniversalTime();
            if (lt >= new DateTime(2026, 1, 1) && lt < DateTime.UtcNow.AddDays(-RetentionDays))   // before 2026 = HHT clock reset
            {
                results.Add(new { e.event_id, status = "REJECTED", result = "scan too old - older than the event history kept" }); continue;
            }
            await db.SaveChangesAsync();                                  // device row first, outside the event's own transaction
            string status, msg;
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                try
                {
                    (status, msg) = await Apply(p, e);
                    if (status == "REJECTED") { await tx.RollbackAsync(); db.ChangeTracker.Clear(); await BindOnly(e); }
                    else { await db.SaveChangesAsync(); await tx.CommitAsync(); }
                }
                catch (Exception x)
                {
                    await tx.RollbackAsync(); db.ChangeTracker.Clear(); await BindOnly(e);
                    (status, msg) = x switch
                    {
                        ApiError a => ("REJECTED", a.Message),
                        KeyNotFoundException or NullReferenceException => ("REJECTED", "Missing field in the scan"),
                        FormatException or InvalidOperationException => ("REJECTED", $"Invalid event data ({x.GetType().Name})"),
                        _ => ("REJECTED", $"Scan refused - internal error ({x.GetType().Name}), report to IT"),
                    };
                }
            }
            db.Events.Add(new Event
            {
                EventId = e.event_id, DeviceId = e.device_id, UserId = p.User.UserId, PlantCode = p.Plant, EventType = e.event_type,
                Payload = e.payload.ToJsonString(), LocalTs = e.local_ts, AppVersion = e.app_version, Offline = e.offline, Status = status,
                Result = msg.Length > 300 ? msg[..300] : msg,
            });
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException)              // same event arrived twice at the same moment: keep the first
            {
                db.ChangeTracker.Clear();
                if (await db.Events.FindAsync(e.event_id) is { } first) { results.Add(new { e.event_id, status = first.Status, result = first.Result, duplicate = true }); continue; }
                throw;
            }
            results.Add(new { e.event_id, status, result = msg });
        }
        return new { results, server_time = DateTime.UtcNow.ToString("o") };
    }

    /// <summary>A refused scan still keeps the first-scan binding of a card pallet to its QR label (the label is physically on that pallet)</summary>
    async Task BindOnly(EventIn e)
    {
        try
        {
            foreach (var k in new[] { "scanned", "pallet", "tag" })
                if (S(e.payload, k) is { } v && Loading.ParsePalletQr(v) is { } q && await db.Pallets.FindAsync(q.PalletNo) is null
                    && !await db.Pallets.AnyAsync(x => x.CurrentTag == q.PalletNo) && await CardPallets.BindByLabel(db, q.PalletNo, null) != null)
                    await db.SaveChangesAsync();
        }
        catch (Exception) { db.ChangeTracker.Clear(); }
    }

    static string? S(JsonObject pl, string k) => pl[k]?.ToString() is { Length: > 0 } v ? v : null;
    static bool B(JsonObject pl, string k) => pl[k] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : v.ToString() is "1" or "true" or "True");
    static void Zone(Pallet pal, string zone) { pal.Zone = zone; pal.ZoneAt = DateTime.UtcNow; }
    static void Load(Pallet pal, string state) { if (pal.LoadState != state) { pal.LoadState = state; pal.LoadRef = null; pal.LoadChangedAt = DateTime.UtcNow; } }

    void Miss(Pallet? pal, string plant, string detected, string missed, string expected, string action, string message, Principal p, string device, string? cur = null) =>
        db.ScanMisses.Add(new ScanMiss
        {
            PlantCode = plant, PalletNo = pal?.PalletNo, DetectedAt = detected, MissedPoint = missed, FoundStatus = pal?.Status, ExpectedStatus = expected,
            LastRef = pal?.ChallanRef ?? pal?.PicklistNo, CurrentRef = cur, Action = action, Message = message.Length > 300 ? message[..300] : message,
            UserId = p.User.UserId, DeviceId = device,
            ResponsibleRole = missed switch { "RETURN_SLIP" => "SECURITY", "OUT_GATE" => "SECURITY", "YARD_IN" => "YARD", "DOCK_SCAN" => "DOCK", _ => null },
        });

    async Task<(string, string)> Apply(Principal p, EventIn e)
    {
        var pl = e.payload; var plant = p.Plant!;
        switch (e.event_type)
        {
            case "PALLET_SCAN_YARD": return await Yard(p, e, pl, plant);
            case "DAMAGE_MARK":
            {
                p.Require("DAMAGE_MARK");
                var pal = await loading.Resolve(S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'")) ?? throw new ApiError(400, "Unknown tag");
                if (plant != pal.LocationPlant && plant != pal.HomePlant) throw new ApiError(400, $"{pal.PalletNo} is not at {plant} - cannot mark damaged here");
                PalletRules.Move(db, pal, "DAMAGED", "DAMAGE_MARK", p.User.UserId, e.device_id, e.event_id, plant, remarks: S(pl, "remarks"));
                return ("APPLIED", pal.PalletNo);
            }
            case "PALLET_SCAN_DOCK" or "PALLET_UNSCAN_DOCK":
            {
                var k = await db.PickLists.FindAsync(S(pl, "picklist_no") ?? "");
                if (k is null || k.PlantCode != plant) throw new ApiError(400, "Pick list not found for this plant");
                var sc = S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'");
                if (k.LoadPoint == "YARD") p.RequireAny("EMPTY_RETURN", "DOCK_SCAN");          // empty return loaded at the Pallet Yard
                else
                {
                    p.RequireAny("DOCK_SCAN", "PACK_DISPATCH");
                    if (B(pl, "strict") && e.event_type == "PALLET_SCAN_DOCK" && k.DispatchType is "CUSTOMER" or "STOCK_TRANSFER" && S(pl, "pallet") is null
                        && await zones.Card(sc) is null && await zones.IsPalletQr(sc))
                        throw new ApiError(400, "Dispatch preparation: scan the pallet card - the pallet QR is scanned by Security at vehicle loading");
                }
                if (e.event_type == "PALLET_UNSCAN_DOCK") return ("APPLIED", await dock.Unscan(k, sc, plant, p.User.UserId, e.device_id, e.event_id));
                var (msg, alerts) = await dock.Scan(k, sc, plant, S(pl, "pallet"), p.User.UserId, e.device_id, e.event_id);
                return (alerts.Count > 0 ? "EXCEPTION" : "APPLIED", msg + (alerts.Count > 0 ? " | ⚠ " + string.Join(" | ", alerts) : ""));
            }
            case "PDI_MARK":
            {
                p.RequireAny("PDI_CHECK", "PACK_PDI");
                var k = await db.PickLists.FindAsync(S(pl, "picklist_no") ?? "");
                if (k is null || k.PlantCode != plant) throw new ApiError(400, "Pick list not found for this plant");
                var (msg, alerts) = await pdi.Mark(k, S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'"), S(pl, "result") ?? "OK", S(pl, "remarks"), p.User.UserId, e.device_id);
                return (alerts.Count > 0 ? "EXCEPTION" : "APPLIED", msg);
            }
            case "PALLET_MOVE":
            {
                var to = (S(pl, "to_zone") ?? "").ToUpperInvariant(); var ld = (S(pl, "load") ?? "").ToUpperInvariant();
                var sc = S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'");
                var empty = ld.Length > 0 ? ld == "EMPTY" : to is "PRODUCTION" or "YARD";
                p.RequireAny("INTERNAL_MOVE", to == "PACKING" && empty ? "YARD_TO_PACKING" : to == "PRODUCTION" && !empty ? "MOVE_FG_TO_PRODUCTION" : "MOVE_TO_" + to);
                var card = await zones.Card(sc);
                if (B(pl, "strict"))                       // HHT 2.20+: Yard routes = pallet QR, FGWH / Packing routes = pallet card
                {
                    if (empty && (card != null || CardPallets.Parse(sc) != null)) throw new ApiError(400, "Empty pallet move: scan the pallet QR, not the pallet card");
                    if (!empty && card is null && CardPallets.Parse(sc) is null)
                        throw new ApiError(400, await zones.IsPalletQr(sc) ? "Loaded pallet move: scan the pallet card (not the pallet QR)" : $"Pallet card {(sc.Length > 40 ? sc[..40] : sc)} not known - upload the WMS stock");
                }
                var pal = await loading.Resolve(sc) ?? (card?.PalletNo is { } cp ? await db.Pallets.FindAsync(cp) : null)
                          ?? (empty ? null : await CardPallets.FromCard(db, sc, plant, to == "FGWH" ? "PRODUCTION" : "FGWH", p.User.UserId, e.device_id, $"move to {to}"))
                          ?? throw new ApiError(400, $"Unknown pallet / LPN {sc}");
                if (card != null && card.PalletNo is null && pal.CardNo != null) card.PalletNo = pal.PalletNo;
                if ((pal.Zone ?? "") == "FGWH" && to == "PRODUCTION") p.RequireAny("INTERNAL_MOVE", "MOVE_FG_TO_PRODUCTION");   // the real route decides
                var (msg, alerts) = await zones.Move(pal, to, plant, S(pl, "load"), p.User.UserId, e.device_id, e.event_id, S(pl, "remarks"));
                return (alerts.Count > 0 ? "EXCEPTION" : "APPLIED", msg + (alerts.Count > 0 ? " | ⚠ " + string.Join(" | ", alerts) : ""));
            }
            case "PLANT_RECEIPT":
            {
                var zone = (S(pl, "zone") ?? "FGWH").ToUpperInvariant();
                p.Require(zone == "PACKING" ? "PACK_RECEIPT" : "PLANT_RECEIPT");
                var sc = S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'");
                Pallet? pal;
                if (B(pl, "strict"))                       // HHT 2.20+: scan the pallet card; the pallet is found from it
                {
                    var card = await zones.Card(sc) ?? throw new ApiError(400, await zones.IsPalletQr(sc)
                        ? "Other-plant material: scan the pallet card (not the pallet QR)" : $"Pallet card {(sc.Length > 40 ? sc[..40] : sc)} not known - not on a loading of the sending plant");
                    pal = (card.PalletNo is { } cp ? await db.Pallets.FindAsync(cp) : null) ?? throw new ApiError(400, $"Pallet card {(sc.Length > 40 ? sc[..40] : sc)} is not linked to a pallet");
                    var cref = pal.ChallanRef;
                    if (cref is null || !await db.GateEntries.AnyAsync(x => x.PlantCode == plant && x.Kind == "CHALLAN" && x.RefNo == cref))
                        throw new ApiError(400, $"Challan {cref ?? "-"} of {pal.PalletNo} is not endorsed at the IN gate - HOLD, send the vehicle to the IN gate");
                    if (S(pl, "ref") is { } want && want != cref) throw new ApiError(400, $"{pal.PalletNo} is on challan {cref}, not {want}");
                }
                else pal = await loading.Resolve(sc) ?? throw new ApiError(400, $"Unknown pallet {sc}");
                var (msg, alerts) = await zones.ReceiveFromPlant(pal, zone, plant, p.User.UserId, e.device_id, e.event_id, S(pl, "ref"));
                return (alerts.Count > 0 ? "EXCEPTION" : "APPLIED", msg + (alerts.Count > 0 ? " | ⚠ " + string.Join(" | ", alerts) : ""));
            }
            case "PALLET_BIND":                       // Tag a pallet (exceptions): QR tag / label + pallet card -> bound and locked
            {
                p.RequireAny("TAG_REPLACE_REQUEST", "YARD_SCAN");
                var tag = (S(pl, "tag") ?? throw new ApiError(400, "Missing field 'tag'")).Trim();
                var cardScan = S(pl, "card") ?? throw new ApiError(400, "Missing field 'card'");
                if (CardPallets.Parse(cardScan) is null) throw new ApiError(400, "Scan a code of the pallet card (pallet number not found in it)");
                var cpal = (await CardPallets.FromCard(db, cardScan, plant, "YARD", p.User.UserId, e.device_id, "tagging"))!;
                var label = Loading.ParsePalletQr(tag); var tno = label?.PalletNo ?? tag.ToUpperInvariant();
                if (cpal.CurrentTag != null)
                    return cpal.CurrentTag == tno ? ("APPLIED", $"{cpal.CardNo} already bound to {tno}")
                        : throw new ApiError(400, $"{cpal.CardNo} is locked to QR {cpal.CurrentTag} - only an admin can unbind it (console, with a reason)");
                if (label != null)
                {
                    if (await db.Pallets.FindAsync(tno) is { } other && other.PalletNo != cpal.PalletNo) throw new ApiError(400, $"QR {tno} is already registered as its own pallet - ask the admin to merge");
                    if (await db.Pallets.AnyAsync(x => x.CurrentTag == tno)) throw new ApiError(400, $"QR {tno} is already bound to another pallet");
                    CardPallets.Bind(db, cpal, tno, p.User.UserId, "TAG_SCREEN");
                }
                else
                {
                    await PalletRules.AssignTag(db, cpal, tno, p.User.UserId, "TAG_SCREEN");
                    cpal.RegState = "TAGGED";
                    db.PalletHistory.Add(new PalletHistory { PalletNo = cpal.PalletNo, EventType = "QR_BIND", PlantCode = plant, UserId = p.User.UserId, DeviceId = e.device_id,
                        EventId = e.event_id, Remarks = $"card pallet {cpal.CardNo} bound to tag {tno} - locked" });
                }
                return ("APPLIED", $"{cpal.CardNo} bound to {tno} - now QR tracked");
            }
            case "TAG_REPLACE_REQ":
            {
                p.Require("TAG_REPLACE_REQUEST");
                var sc = S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'");
                var pal = await loading.Resolve(sc);
                db.PalletHistory.Add(new PalletHistory { PalletNo = pal?.PalletNo ?? sc, EventType = "TAG_REPLACE_REQ", PlantCode = plant, UserId = p.User.UserId,
                    DeviceId = e.device_id, EventId = e.event_id, Remarks = S(pl, "remarks") });
                return ("APPLIED", "request logged");
            }
        }
        if (Later.Contains(e.event_type)) return ("REJECTED", $"{e.event_type} is not on the .NET server yet - use the Python server for this HHT");
        return ("EXCEPTION", $"Unknown event type {e.event_type} stored for review");
    }

    async Task<(string, string)> Yard(Principal p, EventIn e, JsonObject pl, string plant)
    {
        var slipNo = S(pl, "slip_no"); var scanned = S(pl, "scanned") ?? throw new ApiError(400, "Missing field 'scanned'");
        var slip = slipNo is null ? null : await db.ReturnSlips.FindAsync(slipNo);
        if (slipNo != null && slip is null)                     // other-plant challan (empty pallets): must be registered at the IN gate
        {
            p.Require("YARD_IN_PLANT");
            var ge = await db.GateEntries.FirstOrDefaultAsync(x => x.PlantCode == plant && x.Kind == "CHALLAN" && x.RefNo == slipNo)
                     ?? throw new ApiError(400, $"Challan {slipNo} is not endorsed at the IN gate - send the vehicle to the IN gate first");
            if (ge.YardClosedAt != null) throw new ApiError(400, $"Challan {slipNo} is already closed at the Yard - scan the pallet without a document");
            if (await db.PickLists.FirstOrDefaultAsync(x => x.ChallanNo == slipNo) is { DispatchType: "STOCK_TRANSFER" })
                throw new ApiError(400, $"Challan {slipNo} is material - receive it at FGWH / Packing (pallet card), not the Yard");
        }
        else p.Require("YARD_SCAN");
        if (slip != null && slip.PlantCode != plant) throw new ApiError(400, "Slip belongs to another plant");
        if (slip is { Status: "CLOSED" or "CLOSING" or "CANCELLED" }) throw new ApiError(400, $"Slip {slip.SlipNo} is {slip.Status} - scan the pallet without a slip");
        if (slip is { Mode: "A", Status: "OPEN" }) throw new ApiError(400, $"Slip {slip.SlipNo} is not endorsed at the IN gate - send the vehicle to the IN gate first");
        if (await zones.Card(scanned) != null || await db.PickListLpns.AnyAsync(x => x.LpnNo == scanned) || await db.BenchTripCards.AnyAsync(x => x.LpnNo == scanned))
            throw new ApiError(400, "Pallet Yard: scan the pallet QR, not the pallet card");

        var pal = await loading.Resolve(scanned); var registered = false;
        if (pal is null && Loading.ParsePalletQr(scanned) is { } info) { pal = await loading.RegisterFromQr(info, plant, p.User.UserId); registered = pal != null; }
        async Task SlipLine(string pno, string? exc)          // a re-scan on the same slip never adds a second row
        {
            if (slip != null && !db.ReturnSlipLines.Local.Any(x => x.SlipNo == slip.SlipNo && x.PalletNo == pno)
                && !await db.ReturnSlipLines.AnyAsync(x => x.SlipNo == slip.SlipNo && x.PalletNo == pno))
                db.ReturnSlipLines.Add(new ReturnSlipLine { SlipNo = slip.SlipNo, PalletNo = pno, Declared = false, Received = true, Exception = exc });
        }
        if (pal is null)
        {
            await SlipLine(scanned.Length > 30 ? scanned[..30] : scanned, "UNKNOWN");
            var qi = Loading.ParsePalletQr(scanned);
            return ("EXCEPTION", $"Unknown tag {(scanned.Length > 40 ? scanned[..40] : scanned)} quarantined{(qi?.Owner != null ? $" - owner plant {qi.Owner} not in Plant master" : "")}");
        }
        if (registered)
        {
            await SlipLine(pal.PalletNo, pal.HomePlant == plant ? null : "FOREIGN");
            return ("EXCEPTION", $"NEW pallet {pal.PalletNo} registered from its QR label ({pal.PalletType}, owner {pal.HomePlant}) -> {pal.Status} in Yard");
        }
        if (pal.HomePlant != plant && pal.Status is "AT_CUSTOMER" or "IN_TRANSIT" && pal.CustomerCode == plant)
            throw new ApiError(400, $"{pal.PalletNo} is loaded material from {pal.HomePlant} - receive at FGWH / Packing, not Yard");
        if (pal.Status == "ALLOCATED" && await db.PickListLpns.AnyAsync(x => x.PalletNo == pal.PalletNo && x.PicklistNo == pal.PicklistNo))
            throw new ApiError(400, $"{pal.PalletNo} is LOADED on {pal.PicklistNo} - Pallet Yard takes empty pallets only");

        // ---- check_yard: which scan point was skipped
        string? alert = null; var refNo = slip?.SlipNo;
        if (pal.Status == "ALLOCATED" && pal.PicklistNo != null && await db.PickLists.FindAsync(pal.PicklistNo) is { Status: "APPROVED" or "CHALLANED" or "READY" } bpk)
        {
            var m = $"{pal.PalletNo} is on {bpk.PicklistNo} ({bpk.Status}) - not gated out yet; check vehicle";
            Miss(pal, plant, "YARD", "OUT_GATE", "IN_RETURN", "BLOCKED", m, p, e.device_id, refNo);
            return ("EXCEPTION", $"⚠ MISSED SCAN (OUT_GATE): {m}");
        }
        if (pal.Status == "AT_CUSTOMER" && slip is null)
        {
            var m = $"{pal.PalletNo} came back from {pal.CustomerCode} without return slip / IN-gate scan";
            Miss(pal, plant, "YARD", "RETURN_SLIP", "IN_RETURN", "AUTO_CORRECTED", m, p, e.device_id); alert = "MISSED SCAN (RETURN_SLIP): " + m;
        }
        else if (pal.Status == "AT_CUSTOMER" && slip is { Mode: "A" or "B1" } && !await db.ReturnSlipLines.AnyAsync(x => x.SlipNo == slip.SlipNo && x.PalletNo == pal.PalletNo && x.Declared))
        {
            var m = $"{pal.PalletNo} received but not scanned on slip {slip.SlipNo}";
            Miss(pal, plant, "YARD", "RETURN_SLIP", "IN_RETURN", "ALERT", m, p, e.device_id, refNo); alert = "MISSED SCAN (RETURN_SLIP): " + m;
        }
        else if (pal.Status == "IN_TRANSIT" && pal.HomePlant != plant)
        {
            var m = $"{pal.PalletNo} was sent to {pal.HomePlant} but arrived at {plant}";
            Miss(pal, plant, "YARD", "EMPTY_RETURN_DEST", $"home {pal.HomePlant}", "ALERT", m, p, e.device_id, refNo); alert = "MISSED SCAN (EMPTY_RETURN_DEST): " + m;
        }

        if (pal.Status == "ALLOCATED" && pal.PicklistNo != null && await db.PickLists.FindAsync(pal.PicklistNo) is { } pk)
        {   // still on a pick list that is not gated out: taken off it so it cannot be dispatched twice
            var ln = await db.PickListLines.FirstOrDefaultAsync(x => x.PicklistNo == pk.PicklistNo && x.PalletNo == pal.PalletNo);
            if (ln?.LoadedAt != null) return ("EXCEPTION", $"⚠ {pal.PalletNo} is loaded on vehicle {pk.VehicleNo ?? pk.PicklistNo} - Yard scan not applied, check the pallet");
            if (pk.Status is not ("DISPATCHED" or "CLOSED" or "CANCELLED"))
            {
                db.PickListLpns.RemoveRange(await db.PickListLpns.Where(x => x.PicklistNo == pk.PicklistNo && x.PalletNo == pal.PalletNo).ToListAsync());
                if (ln != null) db.PickListLines.Remove(ln);
                PalletRules.Move(db, pal, pal.HomePlant != plant ? "HELD" : "AVAILABLE", "DOCK_UNSCAN", p.User.UserId, e.device_id, e.event_id, plant, reference: pk.PicklistNo, force: true);
                pal.PicklistNo = null;
                var rel = $"{pal.PalletNo} taken off pick list {pk.PicklistNo} ({pk.Status}) - scan it again at the Dock if it is still needed";
                alert = alert != null ? $"{alert} | {rel}" : rel;
            }
        }
        if (pal.HomePlant != plant)
        {
            if (!B(pl, "accept_foreign")) throw new ApiError(400, $"Foreign pallet {pal.PalletNo} ({pal.HomePlant}) - not accepted");
            PalletRules.Move(db, pal, "HELD", "YARD_SCAN_FOREIGN", p.User.UserId, e.device_id, e.event_id, plant, reference: slip?.SlipNo, force: true);
            Zone(pal, "YARD"); Load(pal, "EMPTY");
            await SlipLine(pal.PalletNo, "FOREIGN");
            return ("EXCEPTION", $"{pal.PalletNo} HELD for {pal.HomePlant}" + (alert != null ? $" | ⚠ {alert}" : ""));
        }
        string? exc = null;
        if (slip != null)
        {
            var line = db.ReturnSlipLines.Local.FirstOrDefault(x => x.SlipNo == slip.SlipNo && x.PalletNo == pal.PalletNo)
                       ?? await db.ReturnSlipLines.FirstOrDefaultAsync(x => x.SlipNo == slip.SlipNo && x.PalletNo == pal.PalletNo);
            if (line != null) line.Received = true;
            else
            {
                var same = pal.CustomerCode == slip.CustomerCode || pal.CustomerCode is null;
                // Option B is a count: a pallet of this customer is received; one already in the plant was not on this vehicle
                exc = slip.Mode == "B2" && pal.Status is not ("AT_CUSTOMER" or "IN_RETURN" or "IN_TRANSIT") ? "ALREADY_IN"
                    : same ? (slip.Mode == "B2" ? null : "EXCESS") : "CROSS_CUSTOMER";
                db.ReturnSlipLines.Add(line = new ReturnSlipLine { SlipNo = slip.SlipNo, PalletNo = pal.PalletNo, Declared = false, Received = true, Exception = exc });
            }
            if (slip.Status is "OPEN" or "PENDING_VERIFICATION" or "IN_GATE") slip.Status = "RECEIVING";
            if (B(pl, "damaged")) line.Exception = "DAMAGED";
        }
        // a DAMAGED / UNDER_REPAIR pallet stays so at the Yard - only the repair release makes it AVAILABLE again
        var dmg = B(pl, "damaged");
        var to = dmg ? "DAMAGED" : pal.Status is "DAMAGED" or "UNDER_REPAIR" ? pal.Status : "AVAILABLE";
        if (to is "DAMAGED" or "UNDER_REPAIR" && !dmg) alert = (alert != null ? $"{alert} | " : "") + $"{pal.PalletNo} stays {to} (release it after repair)";
        PalletRules.Move(db, pal, to, "YARD_SCAN", p.User.UserId, e.device_id, e.event_id, plant, reference: slip?.SlipNo, remarks: S(pl, "remarks"),
            force: pal.Status is "AVAILABLE" or "ALLOCATED" || to == pal.Status);
        Zone(pal, "YARD"); Load(pal, "EMPTY");
        foreach (var l in await db.Lpns.Where(x => x.PalletNo == pal.PalletNo && (x.Status == "AVAILABLE" || x.Status == "RESERVED" || x.Status == "REJECTED")).ToListAsync())
            l.PalletNo = null;                    // empty at the Yard: stale part-card links (incl. PDI-rejected glass taken off) dropped
        return (exc != null || alert != null || dmg ? "EXCEPTION" : "APPLIED", $"{pal.PalletNo} {to}" + (exc != null ? $" ({exc})" : "") + (alert != null ? $" | ⚠ {alert}" : ""));
    }
}
