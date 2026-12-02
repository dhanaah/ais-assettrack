using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Integration;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Returns;

public record SlipIn(string customer_code, string mode, string? vehicle_no = null, List<string>? pallets = null, int? declared_qty = null,
    string? slip_no = null, string? customer_challan_no = null, string? driver_name = null, string? driver_mobile = null, string? remarks = null,
    List<string>? doc_pallets = null, List<string>? doc_unread = null, string? doc_text = null, int? doc_read_qty = null,
    Dictionary<string, int>? doc_types = null, int? doc_total = null, int doc_photo_count = 0);
public record GateInIn(string? qr = null, string? vehicle_no = null, string? supervisor_pin = null);
public record CloseIn(string? supervisor_pin = null, string? remarks = null);

/// <summary>Empty pallet returns at the IN gate (same rules as documents.py): Option B slip made by IN-gate security (a count;
/// pallets scanned at the pallet yard), gate-in of an Option A slip (signed QR) or of another AIS plant's challan, the IN-gate
/// register with one GCS inward per vehicle, slip close (short / exceptions need the supervisor PIN) and exception resolve.
/// Developed by RYZ Systems</summary>
public class Slips(AppDb db, AuthService auth, Ebs ebs, GateOut gate, ServerOptions opt, GcsApply apply, IServiceProvider sp)
{
    public async Task<string> DocNumber(string plant, string kind) => $"{plant}-{kind}-{await db.NextSeq($"{plant}:{kind}"):D6}";

    // ------------------------------------------------------------------ slip QR
    public record SlipQr(string? SlipNo, string? Plant = null, string? Customer = null, string? Vehicle = null, int Qty = 0, bool Signed = false,
        bool Offline = false, string? Error = null, int? DeviceId = null, List<string>? Refs = null);

    /// <summary>AIS1|RS|slip|plant|cust|vehicle|qty|yyMMddHHmm|sig8 (check code verified), RTS|slip|..., or a bare slip number.
    /// AIS1|RO|... (printed offline by a customer HHT) is recognised but opened only on the Python server for now.</summary>
    public SlipQr ParseQr(string code)
    {
        var s = (code ?? "").Trim();
        if (s.StartsWith("AIS1|RO|"))      // printed by a customer HHT without network, signed with that HHT's own key
        {
            var p = s.Split('|');
            if (p.Length != 11) return new(null, Error: "QR format not recognised");
            var body = string.Join("|", p[..10]); int? dev = int.TryParse(p[8], out var dv) ? dv : null;
            var ok = false;
            if (dev is { } d)
            {
                var key = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(opt.JwtSecret), System.Text.Encoding.UTF8.GetBytes($"DEVSIGN|{d}"))).ToLowerInvariant()[..32];
                var sig = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(body)))[..10];
                ok = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(sig), System.Text.Encoding.ASCII.GetBytes(p[10].ToUpperInvariant()));
            }
            return new(p[2], p[3], p[4], p[5], int.TryParse(p[6], out var oq) ? oq : 0, true, true,
                ok ? null : "QR check code invalid - slip altered or not made by a paired AIS HHT", dev, p[9].Split(',').Where(x => x.Length > 0).ToList());
        }
        if (s.StartsWith("AIS1|RS|"))
        {
            var p = s.Split('|');
            if (p.Length != 9) return new(null, Error: "QR format not recognised");
            var body = string.Join("|", p[..8]); var sig = p[8];
            var ok = sig != "-" && string.Equals(sig, Loading.Sig(body, opt.JwtSecret), StringComparison.OrdinalIgnoreCase);
            return new(p[2], p[3], p[4], p[5], int.TryParse(p[6], out var q) ? q : 0, sig != "-",
                Error: ok || sig == "-" ? null : "QR check code invalid - label altered or not issued by AssetTrack");
        }
        if (s.StartsWith("RTS|"))
        {
            var p = s.Split('|');
            return p.Length > 1 && p[1].Length > 0 ? new(p[1]) : new(null, Error: "QR format not recognised");
        }
        return new(s);
    }

    /// <summary>Slip printed by a customer HHT without network reached the AIS gate first: open it from the QR (pallets from the
    /// type + serial list on it). The HHT adds the rest when it is online.</summary>
    async Task<ReturnSlip> OpenOffline(Principal p, SlipQr q)
    {
        var d = q.DeviceId is { } did ? await db.CustomerDevices.FindAsync(did) : null;
        var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == q.Customer && x.PlantCode == q.Plant);
        if (d is null || d.RevokedAt != null || cust is null || d.CustomerId != cust.Id) throw new ApiError(400, "Slip printed by an HHT that is not paired with this customer - HOLD VEHICLE");
        if (q.Plant != p.Plant) throw new ApiError(400, $"Slip is for plant {q.Plant} - HOLD VEHICLE");
        var by = $"HHT:{cust.Code}:{d.Label}";
        var sl = new ReturnSlip { SlipNo = q.SlipNo!, PlantCode = q.Plant!, CustomerCode = cust.Code, Mode = "A", VehicleNo = string.IsNullOrEmpty(q.Vehicle) ? null : q.Vehicle,
            Source = "GATE_RO", CreatedBy = by.Length > 40 ? by[..40] : by, DeclaredQty = q.Qty, Status = "OPEN", Remarks = "printed offline - opened at gate" };
        db.ReturnSlips.Add(sl);
        var seen = new HashSet<string>(); var cache = new Dictionary<string, string?>();
        foreach (var r in q.Refs ?? [])
        {
            var pno = await apply.PalletFromRef(r, p.Plant!, cache) ?? r;
            if (!seen.Add(pno)) continue;
            if (await db.Pallets.FindAsync(pno) is { Status: "AT_CUSTOMER" } pal && pal.CustomerCode == cust.Code)
                Pallets.PalletRules.Move(db, pal, "IN_RETURN", "RETURN_SLIP_OFFLINE", p.User.UserId, customer: cust.Code, reference: sl.SlipNo);
            db.ReturnSlipLines.Add(new ReturnSlipLine { SlipNo = sl.SlipNo, PalletNo = pno.Length > 30 ? pno[..30] : pno, Declared = true });
        }
        sl.DeclaredQty = Math.Max(q.Qty, seen.Count);
        auth.Audit(p, "RETURN_SLIP_OFFLINE_OPEN", "slip", sl.SlipNo, null, p.Plant, newValue: new { device = d.Label, refs = q.Refs });
        return sl;
    }

    // ------------------------------------------------------------------ Option B at the IN gate
    public async Task<Dictionary<string, object?>> Create(SlipIn body, Principal p, HttpContext ctx)
    {
        p.RequireHht();
        if (p.Plant is null) throw new ApiError(400, "Plant user required");
        var mode = body.mode.Trim().ToUpperInvariant();
        if (mode == "A") throw new ApiError(403, "Option A return slips are made only on the customer's HHT");
        if (!mode.StartsWith('B')) throw new ApiError(400, "mode must be B");
        p.Require("RETURN_SLIP_B");
        var declared = body.declared_qty;
        if (mode == "B1") declared ??= (body.pallets ?? []).Distinct().Count();          // older HHT apps: count only, yard scans the pallets
        mode = "B2";
        if (await db.Plants.FindAsync(body.customer_code) != null)
            throw new ApiError(400, $"{body.customer_code} is an AIS plant - other-plant returns come with that plant's challan only (scan the challan at the IN gate)");
        var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == body.customer_code && x.PlantCode == p.Plant) ?? throw new ApiError(400, "Customer not mapped to this plant");
        if (declared is null or 0) throw new ApiError(400, "declared_qty required for B2");
        if (body.doc_photo_count < 1) throw new ApiError(400, "Option B needs photo proof - take a photo of the customer's document");
        var no = body.slip_no ?? await DocNumber(p.Plant, "RTS");          // checks first: a refused slip never uses up a number
        if (await db.ReturnSlips.FindAsync(no) is { } old)
        {
            if (body.slip_no != null && old.PlantCode == p.Plant && old.CustomerCode == body.customer_code && old.Mode == mode)
            {
                var ge0 = await db.GateEntries.FirstOrDefaultAsync(x => x.PlantCode == p.Plant && x.RefNo == old.SlipNo);
                var d0 = Row.Of(old); d0["duplicate"] = true; d0["gate_entry"] = ge0?.EntryNo; return d0;
            }
            throw new ApiError(400, "Slip number exists");
        }
        var sl = new ReturnSlip
        {
            SlipNo = no, PlantCode = p.Plant, CustomerCode = cust.Code, Mode = mode, VehicleNo = body.vehicle_no?.ToUpperInvariant().Replace(" ", ""),
            CustomerChallanNo = body.customer_challan_no, DriverName = body.driver_name, DriverMobile = body.driver_mobile,
            Source = ctx.Request.Headers["x-device"].ToString() is "" or "WEB" ? "WEB" : "HHT", CreatedBy = p.User.UserId, Remarks = body.remarks,
            DeclaredQty = declared.Value, Status = "PENDING_VERIFICATION",
        };
        var warnings = new List<string>();
        if (body.doc_text is { Length: > 0 } && body.doc_pallets is not { Count: > 0 })     // read offline on the HHT: match now on the server
        {
            var dm = await sp.GetRequiredService<DocRead>().Match(p.Plant, cust.Code, body.doc_text);
            static IEnumerable<string> Pn(object? l) => ((IEnumerable<object>)l!).Select(x => (string)x.GetType().GetProperty("pallet_no")!.GetValue(x)!);
            body = body with
            {
                doc_pallets = Pn(dm["matched"]).Concat(Pn(dm["probable"])).ToList(), doc_unread = (List<string>)dm["unread"]!, doc_read_qty = body.doc_read_qty ?? (int)dm["read"]!,
                doc_types = body.doc_types is { Count: > 0 } ? body.doc_types : ((IEnumerable<object>)dm["type_counts"]!).ToDictionary(x => (string)x.GetType().GetProperty("type")!.GetValue(x)!, x => (int)x.GetType().GetProperty("doc_qty")!.GetValue(x)!),
                doc_total = body.doc_total ?? (int?)dm["stated_total"],
            };
        }
        if (body.doc_pallets is { Count: > 0 } || body.doc_text != null || body.doc_types is { Count: > 0 } || body.doc_total != null)
        {
            var cand = (body.doc_pallets ?? []).Distinct().ToList();
            var pals = (await db.Pallets.Where(x => cand.Contains(x.PalletNo)).Select(x => x.PalletNo).ToListAsync()).Take(500).ToList();
            sl.DocPallets = JsonSerializer.Serialize(pals); sl.DocUnread = JsonSerializer.Serialize((body.doc_unread ?? []).Take(60));
            sl.DocText = body.doc_text is { Length: > 20000 } t ? t[..20000] : body.doc_text ?? "";
            sl.DocReadQty = body.doc_read_qty ?? pals.Count;
            var types = (body.doc_types ?? []).Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key.ToUpperInvariant() is { Length: > 15 } k ? k[..15] : kv.Key.ToUpperInvariant(), kv => kv.Value);
            sl.DocTypes = types.Count > 0 ? JsonSerializer.Serialize(types) : null;
            sl.DocTotal = body.doc_total ?? (types.Count > 0 ? types.Values.Sum() : (int?)null) ?? (sl.DocReadQty > 0 ? sl.DocReadQty : null);
            if (sl.DocTotal is { } dt && dt != declared) warnings.Add($"Customer document says {dt} pallet(s), count entered {declared}");
        }
        db.ReturnSlips.Add(sl);
        auth.Audit(p, "RETURN_SLIP_CREATE", "slip", no, ctx, p.Plant, newValue: body);
        var (ge, _) = await Register(p, "SLIP_B", no, cust.Code, sl.VehicleNo, sl.DeclaredQty, ctx);     // made at the IN gate itself
        sl.GcsInNo = ge.GcsInNo;
        await db.SaveChangesAsync();
        var d = Row.Of(sl); d["warnings"] = warnings; d["gate_entry"] = ge.EntryNo; return d;
    }

    /// <summary>One IN-gate register entry + GCS inward per inward vehicle document (repeat scans return the same entry).</summary>
    public async Task<(GateEntry Ge, string Msg)> Register(Principal p, string kind, string reference, string? party, string? vehicle, int qty, HttpContext ctx)
    {
        var ge = db.GateEntries.Local.FirstOrDefault(x => x.PlantCode == p.Plant && x.RefNo == reference)
                 ?? await db.GateEntries.FirstOrDefaultAsync(x => x.PlantCode == p.Plant && x.RefNo == reference);
        if (ge != null) return (ge, "already registered");
        var (ok, gcs, msg) = await ebs.CreateGcsInward(reference, p.Plant!, vehicle, qty, party);
        ge = new GateEntry { EntryNo = await DocNumber(p.Plant!, "GE"), PlantCode = p.Plant!, Kind = kind, RefNo = reference, FromParty = party,
            VehicleNo = vehicle, Qty = qty, GcsInNo = ok ? gcs : null, CreatedBy = p.User.UserId };
        db.GateEntries.Add(ge);
        if (!ok) ebs.QueueRetry("GCS_IN_GE", ge.EntryNo, msg);
        auth.Audit(p, "GATE_ENTRY", "gate_entry", ge.EntryNo, ctx, p.Plant, newValue: new { kind, @ref = reference, from = party, qty, gcs, msg });
        return (ge, msg);
    }

    // ------------------------------------------------------------------ gate in
    public async Task<Dictionary<string, object?>> GateIn(string no, GateInIn? body, Principal p, HttpContext ctx)
    {
        p.RequireHht(); p.Require("IN_GATE_SCAN");
        if (p.Plant is null) throw new ApiError(400, "Plant user required");
        if (no.StartsWith("CHL|") || !no.StartsWith("AIS1|") && !no.StartsWith("RTS|") && await db.ReturnSlips.FindAsync(no) is null)
            if (await InterplantChallan(p, no) is { } k) return await GateInChallan(p, k, ctx);
        var qrText = no.StartsWith("AIS1|") || no.StartsWith("RTS|") ? no : body?.qr;
        var q = qrText != null ? ParseQr(qrText) : null;
        if (q != null)
        {
            if (q.Error != null)
            {
                auth.Audit(p, "GATE_IN_QR_REJECTED", "slip", q.SlipNo, ctx, p.Plant, newValue: new { qr = qrText }); await db.SaveChangesAsync();
                throw new ApiError(400, q.Error + " - HOLD VEHICLE");
            }
            no = q.SlipNo!;
        }
        var sl = await db.ReturnSlips.FindAsync(no);
        if (sl is null && q is { Offline: true }) sl = await OpenOffline(p, q);
        if (sl is null) throw new ApiError(404, "Slip not found - create Mode B slip");
        if (q != null && !q.Signed && sl.Source == "EXT_API" && qrText!.StartsWith("AIS1|"))
            throw new ApiError(400, "Customer label without check code - not issued by AssetTrack - HOLD VEHICLE");
        if (sl.Mode == "A" && sl.Source is "CUST_HHT" or "EXT_API" or "GATE_RO" && q is not { Signed: true })
        {
            if (string.IsNullOrEmpty(body?.supervisor_pin) || await gate.VerifyPin(sl.PlantCode, body.supervisor_pin) is null)
                throw new ApiError(400, "Option A slip: scan the QR printed on the slip (check code) - HOLD VEHICLE, or supervisor PIN");
            auth.Audit(p, "GATE_IN_NO_QR_PIN", "slip", sl.SlipNo, ctx, p.Plant, newValue: new { scanned = no });
        }
        if (q?.Vehicle is { Length: > 0 } qv && sl.VehicleNo != null && qv != sl.VehicleNo)
            throw new ApiError(400, $"QR vehicle {qv} differs from the slip ({sl.VehicleNo}) - HOLD VEHICLE");
        if (q?.Plant is { Length: > 0 } && (q.Plant != sl.PlantCode || q.Customer != sl.CustomerCode))
            throw new ApiError(400, "QR does not match the slip record - HOLD VEHICLE");
        if (q?.Vehicle is { Length: > 0 } qv2 && body?.vehicle_no is { Length: > 0 } gv && qv2 != gv.ToUpperInvariant().Replace(" ", ""))
            throw new ApiError(400, $"Vehicle mismatch: label {qv2} vs gate {gv} - HOLD VEHICLE");
        p.RequirePlant(sl.PlantCode);
        if (sl.Status is not ("OPEN" or "PENDING_VERIFICATION")) throw new ApiError(400, $"Slip is {sl.Status}");
        var (ge, msg) = await Register(p, sl.Mode == "A" ? "SLIP_A" : "SLIP_B", no, sl.CustomerCode, sl.VehicleNo, sl.DeclaredQty, ctx);
        sl.GcsInNo = ge.GcsInNo;
        sl.Status = sl.Mode != "B2" ? "IN_GATE" : "PENDING_VERIFICATION";
        auth.Audit(p, "GATE_IN", "slip", no, ctx, p.Plant, newValue: new { gate_entry = ge.EntryNo, gcs = ge.GcsInNo, msg });
        await db.SaveChangesAsync();
        var d = Row.Of(sl); d["gcs_message"] = msg; d["gate_entry"] = ge.EntryNo; return d;
    }

    async Task<PickList?> InterplantChallan(Principal p, string scanned)
    {
        var sc = scanned.StartsWith("CHL|") ? scanned.Split('|')[1] : scanned;
        var k = await db.PickLists.Where(x => x.ChallanNo == sc || x.PicklistNo == sc).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync();
        if (k is null) return scanned.StartsWith("CHL|") ? throw new ApiError(404, $"Challan {sc} not found - HOLD VEHICLE") : null;
        if (k.DispatchType is not ("EMPTY_RETURN" or "STOCK_TRANSFER") || (k.ToPlant ?? k.CustomerCode) != p.Plant)
            throw new ApiError(400, $"Challan {sc} is not addressed to {p.Plant} - HOLD VEHICLE");
        return k;
    }

    async Task<Dictionary<string, object?>> GateInChallan(Principal p, PickList k, HttpContext ctx)
    {
        if (k.Status is not ("DISPATCHED" or "CLOSED"))
            throw new ApiError(400, $"Challan {k.ChallanNo} not gated out at {k.PlantCode} yet (status {k.Status}) - HOLD VEHICLE");
        var seen = await db.GateEntries.AnyAsync(x => x.PlantCode == p.Plant && x.RefNo == k.ChallanNo);
        var n = await db.PickListLines.CountAsync(x => x.PicklistNo == k.PicklistNo); var qty = n > 0 ? n : k.Qty;
        var (ge, _) = await Register(p, "CHALLAN", k.ChallanNo!, k.PlantCode, k.VehicleNo, qty, ctx);
        if (!seen) auth.Audit(p, "GATE_IN_CHALLAN", "picklist", k.PicklistNo, ctx, p.Plant, newValue: new { challan = k.ChallanNo, from = k.PlantCode, qty, gate_entry = ge.EntryNo });
        await db.SaveChangesAsync();
        return new()
        {
            ["kind"] = "CHALLAN", ["slip_no"] = k.ChallanNo, ["challan_no"] = k.ChallanNo, ["from_plant"] = k.PlantCode, ["customer_code"] = k.PlantCode,
            ["vehicle_no"] = k.VehicleNo, ["declared_qty"] = qty, ["status"] = "IN_GATE", ["repeat"] = seen, ["gate_entry"] = ge.EntryNo,
            ["gcs_in_no"] = ge.GcsInNo, ["gcs_message"] = "Other-plant return on challan - registered at gate, receive the pallets at the pallet yard",
        };
    }

    // ------------------------------------------------------------------ close
    public async Task<Dictionary<string, object?>> Close(string no, CloseIn body, Principal p, HttpContext ctx)
    {
        p.RequireHht();
        var sl = await db.ReturnSlips.FindAsync(no);
        if (sl is null)
        {
            var ge = await db.GateEntries.FirstOrDefaultAsync(x => x.PlantCode == p.Plant && x.Kind == "CHALLAN" && x.RefNo == no) ?? throw new ApiError(404, "Not found");
            var kc = await db.PickLists.FirstOrDefaultAsync(x => x.ChallanNo == ge.RefNo);
            if (kc?.DispatchType == "STOCK_TRANSFER") p.RequireAny("RECONCILE_CLOSE", "PLANT_RECEIPT", "PACK_RECEIPT");
            else p.RequireAny("RECONCILE_CLOSE", "YARD_IN_PLANT");
            return await CloseChallan(p, ge, kc, body, ctx);
        }
        p.Require("RECONCILE_CLOSE"); p.RequirePlant(sl.PlantCode);
        if (sl.Status == "CLOSED") throw new ApiError(400, "Already closed");
        var lines = await db.ReturnSlipLines.Where(x => x.SlipNo == no).ToListAsync();
        var shortL = lines.Where(l => l.Declared && !l.Received).ToList();
        var exc = lines.Where(l => l.Exception != null && !l.Resolved && !shortL.Contains(l)).ToList();
        var pinOk = !string.IsNullOrEmpty(body.supervisor_pin) && await gate.VerifyPin(sl.PlantCode, body.supervisor_pin) != null;
        if (sl.Mode == "B2")
        {
            if (JsonSerializer.Deserialize<List<string>>(sl.DocPhotos ?? "[]")!.Count == 0 && !pinOk)
                throw new ApiError(403, "Option B photo proof is not on the server yet - let the gate HHT sync, or supervisor PIN to close without it");
            var got = lines.Count(l => l.Received && l.Exception != "ALREADY_IN");
            if (got != sl.DeclaredQty && !pinOk)
                throw new ApiError(403, $"Option B count {sl.DeclaredQty} but {got} pallet(s) scanned at the yard - supervisor PIN to close with the difference");
        }
        if (shortL.Count + exc.Count > 0 && !pinOk) throw new ApiError(403, $"{shortL.Count + exc.Count} open exception(s): supervisor PIN required to close");
        foreach (var l in shortL)
        {
            l.Exception ??= "SHORT";
            if (await db.Pallets.FindAsync(l.PalletNo) is { Status: "IN_RETURN" } pal)
            {
                var keep = pal.DispatchDate;                           // keep the original aging
                PalletRules.Move(db, pal, "AT_CUSTOMER", "RETURN_SHORT", p.User.UserId, customer: sl.CustomerCode, reference: no, remarks: "not received", force: true);
                pal.DispatchDate = keep ?? pal.DispatchDate;
            }
        }
        var received = lines.Count(l => l.Received);
        // single close: only one request moves the slip to CLOSED
        var n = await db.ReturnSlips.Where(x => x.SlipNo == no && x.Status != "CLOSED").ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "CLOSED").SetProperty(x => x.ClosedAt, DateTime.UtcNow));
        if (n == 0) throw new ApiError(400, "Already closed");
        sl.Status = "CLOSED"; sl.ClosedAt = DateTime.UtcNow;
        if (sl.GcsInNo != null) await ebs.CloseGcsInward(sl, received);
        auth.Audit(p, "RETURN_SLIP_CLOSE", "slip", no, ctx, sl.PlantCode, newValue: new { received, @short = shortL.Count, exceptions = exc.Count, body.remarks });
        await db.SaveChangesAsync();
        var d = Row.Of(sl); d["received"] = received; d["short"] = shortL.Select(l => l.PalletNo).ToList();
        d["exceptions"] = exc.Select(l => new object?[] { l.PalletNo, l.Exception }).ToList(); d["doc"] = await DocCompare(sl);
        return d;
    }

    async Task<Dictionary<string, object?>> CloseChallan(Principal p, GateEntry ge, PickList? k, CloseIn body, HttpContext ctx)
    {
        if (ge.YardClosedAt != null) throw new ApiError(400, "Already closed");
        var on = k is null ? [] : await db.PickListLines.Where(x => x.PicklistNo == k.PicklistNo).Select(x => x.PalletNo).ToListAsync();
        var st = k?.DispatchType == "STOCK_TRANSFER";
        var pals = await db.Pallets.Where(x => on.Contains(x.PalletNo)).ToDictionaryAsync(x => x.PalletNo);
        var got = on.Where(x => pals.GetValueOrDefault(x) is { } pal && pal.LocationPlant == p.Plant &&
            (pal.Status is "AVAILABLE" or "DAMAGED" && pal.Zone == "YARD" || st && pal.Status is "IN_WIP" or "HELD" or "AVAILABLE" or "ALLOCATED")).ToList();
        var shortL = on.Except(got).ToList();
        if (shortL.Count > 0 && (string.IsNullOrEmpty(body.supervisor_pin) || await gate.VerifyPin(p.Plant, body.supervisor_pin) is null))
            throw new ApiError(403, $"{shortL.Count} pallet(s) on the challan not received - supervisor PIN to close");
        ge.YardClosedAt = DateTime.UtcNow;
        foreach (var x in shortL)          // closed short with a PIN: each missing pallet is recorded for follow-up with the sending plant
        {
            var pal = pals.GetValueOrDefault(x);
            db.ScanMisses.Add(new ScanMiss
            {
                PlantCode = p.Plant, PalletNo = x, DetectedAt = "CHALLAN_CLOSE", MissedPoint = "YARD_IN", FoundStatus = pal?.Status,
                ExpectedStatus = $"received on challan {ge.RefNo}", LastRef = pal?.ChallanRef ?? pal?.PicklistNo, CurrentRef = ge.RefNo, Action = "ALERT",
                Message = $"{x} on challan {ge.RefNo} from {ge.FromParty ?? "-"} not received - challan closed short with supervisor PIN", UserId = p.User.UserId, ResponsibleRole = "YARD",
            });
        }
        auth.Audit(p, "CHALLAN_YARD_CLOSE", "gate_entry", ge.EntryNo, ctx, p.Plant, newValue: new { challan = ge.RefNo, received = got.Count, @short = shortL, body.remarks });
        await db.SaveChangesAsync();
        return new() { ["slip_no"] = ge.RefNo, ["status"] = "CLOSED", ["received"] = got.Count, ["short"] = shortL, ["exceptions"] = new List<object>() };
    }

    /// <summary>Customer's document vs pallets received at the yard (by pallet no., by type, total).</summary>
    public async Task<Dictionary<string, object?>?> DocCompare(ReturnSlip sl)
    {
        if (sl.DocPallets is null && sl.DocTypes is null && sl.DocTotal is null) return null;
        var doc = JsonSerializer.Deserialize<List<string>>(sl.DocPallets ?? "[]")!;
        var got = await db.ReturnSlipLines.Where(x => x.SlipNo == sl.SlipNo && x.Received).Select(x => x.PalletNo).ToListAsync();
        var rtype = got.GroupBy(x => GcsApply.PalletIdRe.Match(x ?? "") is { Success: true } m ? m.Groups[2].Value : "?").ToDictionary(g => g.Key, g => g.Count());
        var dtype = JsonSerializer.Deserialize<Dictionary<string, int>>(sl.DocTypes ?? "{}")!;
        return new()
        {
            ["doc_qty"] = sl.DocReadQty, ["doc_total"] = sl.DocTotal, ["declared_qty"] = sl.DeclaredQty, ["received"] = got.Count,
            ["by_type"] = dtype.Keys.Union(rtype.Keys).Order().Select(k => new { type = k, doc_qty = dtype.TryGetValue(k, out var v) ? v : (int?)null, received = rtype.GetValueOrDefault(k) }).ToList(),
            ["on_doc_not_received"] = doc.Where(x => !got.Contains(x)).Select(Loading.ShortRef).ToList(),
            ["received_not_on_doc"] = got.Where(x => !doc.Contains(x)).Select(Loading.ShortRef).ToList(),
            ["unread"] = JsonSerializer.Deserialize<List<string>>(sl.DocUnread ?? "[]"),
        };
    }
}
