using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Returns;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace AssetTrack.Api.Endpoints;

public record StaffLoginIn(string user_id, string password);
public record ReceiveIn(List<string> scanned, string? picklist_no = null, string? gcs = null, string? client_ref = null);
public record ValidateIn(List<string> tags);
public record ExtSlipIn(List<string> pallets, string vehicle_no, string? customer_challan_no = null, DateTime? customer_challan_date = null, string? driver_name = null,
    string? driver_mobile = null, string? transporter = null, string? client_ref = null, string? slip_no = null, string? remarks = null);
public record PairIn(string label);

/// <summary>External customer API (/api/ext/v1) and its key / customer-HHT pairing admin - same as external.py. Auth: X-API-Key = the
/// customer's system key, or a paired customer HHT key ("aisd_...") with the customer staff sign-in (X-Staff-Token). Only the customer's
/// own pallets are visible; only Option A return slips can be made. Developed by RYZ Systems</summary>
public static class ExternalEndpoints
{
    const int StaffDays = 30;
    sealed class Caller { public required Customer C; public CustomerDevice? Dev; public string? Staff; public bool StaffBad; }

    static async Task<Caller> Auth(HttpContext ctx, AppDb db, AuthService auth)
    {
        var key = ctx.Request.Headers["X-API-Key"].ToString();
        if (key.Length < 12) throw new ApiError(401, "X-API-Key header required");
        var prefix = key[..8];
        if (key.StartsWith("aisd_"))
        {
            foreach (var d in await db.CustomerDevices.Where(x => x.KeyPrefix == prefix && x.RevokedAt == null).ToListAsync())
            {
                if (!AuthService.CheckPw(key, d.KeyHash)) continue;
                var c = await db.Customers.FindAsync(d.CustomerId);
                if (c is null || !c.Active) break;
                d.LastSeen = DateTime.UtcNow;
                var route = ctx.Request.Headers["X-Route"].ToString(); d.LastRoute = route.Length > 0 ? route[..Math.Min(10, route.Length)] : null;
                var av = ctx.Request.Headers["X-App-Version"].ToString(); d.AppVersion = av.Length > 0 ? av[..Math.Min(15, av.Length)] : null;
                await db.SaveChangesAsync();
                var tok = ctx.Request.Headers["X-Staff-Token"].ToString();
                var staff = await auth.CustStaff(tok, c);
                return new Caller { C = c, Dev = d, Staff = staff, StaffBad = tok.Length > 0 && staff is null };
            }
            throw new ApiError(401, "This HHT is not paired (or was removed) - pair it again from AIS");
        }
        foreach (var c in await db.Customers.Where(x => x.ApiKeyPrefix == prefix && x.Active).ToListAsync())
            if (c.ApiKeyHash != null && AuthService.CheckPw(key, c.ApiKeyHash)) return new Caller { C = c };
        throw new ApiError(401, "Invalid API key");
    }

    /// <summary>Customer HHT actions are done by a signed-in Customer Staff user; system keys (EXT_API) are not.</summary>
    static async Task<string?> NeedStaff(Caller k, string perm, AppDb db, AuthService auth)
    {
        if (k.Dev is null) return null;
        if (k.Staff is null)
            throw new ApiError(401, k.StaffBad ? "STAFF_SIGNIN: your sign-in on this HHT is no longer valid (expired, password changed or AIS server changed) - sign in again"
                : "STAFF_SIGNIN: customer staff sign-in required (user ID + password on the HHT)");
        var u = await db.Users.Include(x => x.Roles).FirstOrDefaultAsync(x => x.UserId == k.Staff && x.Active);
        if (u is null || !(await auth.LoadPerms(u)).Contains(perm)) throw new ApiError(403, $"User {k.Staff} may not do this ({perm})");
        return k.Staff;
    }

    static string? Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();
    static void Audit(AppDb db, string user, string plant, string action, string entity, string id, object? val, HttpContext ctx)
    {
        var j = val is null ? null : JsonSerializer.Serialize(val);
        db.AuditLog.Add(new AuditLog { UserId = user.Length > 40 ? user[..40] : user, PlantCode = plant, Action = action, Entity = entity, EntityId = id, NewValue = j is { Length: > 4000 } ? j[..4000] : j, Ip = Ip(ctx) });
    }

    static string SlipQr(ReturnSlip sl, AuthService auth)
    {
        var body = $"AIS1|RS|{sl.SlipNo}|{sl.PlantCode}|{sl.CustomerCode}|{sl.VehicleNo}|{sl.DeclaredQty}|{sl.CreatedAt:yyMMddHHmm}";
        return $"{body}|{auth.Sign(body)}";
    }
    static string LabelToken(string slip, AuthService auth) => auth.Sign("LABEL|" + slip) + auth.Sign("LABEL2|" + slip);

    static async Task<Dictionary<string, object?>> SlipOut(ReturnSlip sl, AppDb db, AuthService auth)
    {
        var lines = await db.ReturnSlipLines.Where(l => l.SlipNo == sl.SlipNo).ToListAsync();
        return new()
        {
            ["slip_no"] = sl.SlipNo, ["status"] = sl.Status, ["plant"] = sl.PlantCode, ["customer"] = sl.CustomerCode, ["vehicle_no"] = sl.VehicleNo,
            ["customer_challan_no"] = sl.CustomerChallanNo, ["declared_qty"] = sl.DeclaredQty, ["created_at"] = sl.CreatedAt, ["closed_at"] = sl.ClosedAt,
            ["qr_payload"] = SlipQr(sl, auth), ["label_url"] = $"/api/ext/v1/return-slip/{sl.SlipNo}/label?t={LabelToken(sl.SlipNo, auth)}",
            ["pallets"] = lines.Select(l => new { pallet_no = l.PalletNo, received = l.Received, exception = l.Exception }).ToList(),
        };
    }

    static IQueryable<PickList> Incoming(AppDb db, Customer c)
    {
        var since = DateTime.UtcNow.AddDays(-20);
        return db.PickLists.Where(k => k.CustomerCode == c.Code && k.PlantCode == c.PlantCode && (k.Status == "DISPATCHED" || k.Status == "CLOSED") && k.UpdatedAt >= since)
            .OrderByDescending(k => k.UpdatedAt);
    }

    static async Task<Dictionary<string, object?>> Delivery(PickList k, AppDb db)
    {
        var pals = await db.PickListLines.Where(l => l.PicklistNo == k.PicklistNo).Select(l => l.PalletNo).ToListAsync();
        var got = await db.CustomerReceipts.Where(r => r.PicklistNo == k.PicklistNo).ToDictionaryAsync(r => r.PalletNo);
        return new()
        {
            ["picklist_no"] = k.PicklistNo, ["gcs_no"] = k.GcsNo, ["challan_no"] = k.ChallanNo, ["invoice_no"] = k.InvoiceNo, ["vehicle_no"] = k.VehicleNo, ["dispatched"] = k.UpdatedAt,
            ["pallets"] = pals.Select(x => new { pallet_no = x, @ref = Loading.ShortRef(x), received = got.ContainsKey(x) }).ToList(),
            ["expected"] = pals.Count, ["received"] = pals.Count(got.ContainsKey), ["extra"] = got.Values.Where(r => !r.OnLoad).Select(r => Loading.ShortRef(r.PalletNo)).ToList(),
        };
    }

    static async Task<List<string>> Vehicles(AppDb db, Customer c)
    {
        var since = DateTime.UtcNow.AddDays(-120); var o = new List<string>();
        void Add(string? v) { v = (v ?? "").ToUpperInvariant().Replace(" ", ""); if (v.Length > 0 && !o.Contains(v)) o.Add(v); }
        foreach (var v in await db.PickLists.Where(k => k.CustomerCode == c.Code && k.PlantCode == c.PlantCode && k.VehicleNo != null && k.CreatedAt >= since).OrderByDescending(k => k.CreatedAt).Select(k => k.VehicleNo).Take(200).ToListAsync()) Add(v);
        foreach (var v in await db.ReturnSlips.Where(s => s.CustomerCode == c.Code && s.VehicleNo != null && s.CreatedAt >= since).OrderByDescending(s => s.CreatedAt).Select(s => s.VehicleNo).Take(200).ToListAsync()) Add(v);
        foreach (var t in await db.Transporters.ToListAsync())
        {
            if (t.PlantCodes is { Length: > 0 } pcs && !pcs.Split(';').Select(x => x.Trim()).Contains(c.PlantCode)) continue;
            foreach (var v in (t.Vehicles ?? "").Replace(',', ';').Split(';')) Add(v);
        }
        return o.Take(300).ToList();
    }

    static List<string> LanAddresses(IConfiguration conf)
    {
        var o = new List<string>();
        void Add(string? x) { x = (x ?? "").Trim(); if (x.Length > 0 && !o.Contains(x) && !x.StartsWith("127.") && !x.StartsWith("169.254.")) o.Add(x); }
        Add(conf["AssetTrack:PublicName"] ?? Environment.GetEnvironmentVariable("PUBLIC_NAME"));
        try { var fq = Dns.GetHostEntry("").HostName; if (fq.Contains('.') && !fq.EndsWith(".local") && !fq.EndsWith(".localdomain")) Add(fq); } catch { }
        try { using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); s.Connect("10.255.255.255", 1); Add((s.LocalEndPoint as IPEndPoint)?.Address.ToString()); } catch { }
        try { foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork)) Add(ip.ToString()); } catch { }
        Add(Dns.GetHostName());
        return o;
    }
    // ports put in the HHT setup / pairing QR: the setting, else the port this server answers on (8101 for the .NET site) and 80
    static int[] Ports(IConfiguration conf, int? current = null) => ((conf["AssetTrack:ServerPorts"] ?? Environment.GetEnvironmentVariable("PALLET_SERVER_PORTS") ?? "").Replace(';', ',').Split(',')
        .Select(x => int.TryParse(x.Trim(), out var n) ? n : 0).Where(n => n > 0).ToArray()) is { Length: > 0 } p ? p
        : new[] { current ?? 8101, 8101, 80 }.Where(n => n > 0).Distinct().ToArray();
    public static List<string> LanAddressesPublic(IConfiguration c) => LanAddresses(c);
    public static int[] PortsPublic(IConfiguration c, int? current = null) => Ports(c, current);
    static string B64Url(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static void Map(WebApplication app)
    {
        var x = app.MapGroup("/api/ext/v1");

        x.MapGet("/ping", () => Results.Ok(new { app = "AIS AssetTrack", version = Program.Version, ok = true }));

        x.MapPost("/staff-login", async (StaffLoginIn body, HttpContext ctx, AppDb db, AuthService auth, ServerOptions opt) =>
        {
            var k = await Auth(ctx, db, auth);
            if (k.Dev is null) throw new ApiError(400, "Only on a paired customer HHT");
            var u = await db.Users.Include(r => r.Roles).FirstOrDefaultAsync(r => r.UserId == body.user_id.Trim().ToLower());
            if (u is null || !u.Active || !u.RoleCodes.Contains("CUST_STAFF")) { AuthService.BurnTime(body.password); throw new ApiError(401, "Invalid user or password"); }
            if (u.LockedUntil > DateTime.UtcNow) throw new ApiError(423, "Account locked - try later");
            if (!AuthService.CheckPw(body.password, u.PasswordHash))
            {
                if (++u.FailedLogins >= opt.MaxFailedLogins) (u.LockedUntil, u.FailedLogins) = (DateTime.UtcNow.AddMinutes(opt.LockMinutes), 0);
                await db.SaveChangesAsync(); throw new ApiError(401, "Invalid user or password");
            }
            if (u.CustomerCode != k.C.Code || u.PlantCode != k.C.PlantCode) throw new ApiError(403, $"User {u.UserId} is not staff of {k.C.Code}");
            (u.FailedLogins, u.LastLogin) = (0, DateTime.UtcNow);
            Audit(db, u.UserId, k.C.PlantCode, "CUST_STAFF_LOGIN", "device", k.Dev.Label.Length > 40 ? k.Dev.Label[..40] : k.Dev.Label, null, ctx);
            await db.SaveChangesAsync();
            var perms = (await auth.LoadPerms(u)).Where(p => p is "CUST_RECEIVE" or "CUST_RETURN").Order().ToList();
            return Results.Ok(new { token = auth.MakeCustToken(u, $"{k.C.PlantCode}/{k.C.Code}", StaffDays), user_id = u.UserId, name = u.FullName, perms, days = StaffDays });
        });

        x.MapGet("/me", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var k = await Auth(ctx, db, auth); var pl = await db.Plants.FindAsync(k.C.PlantCode);
            return Results.Ok(new
            {
                customer = k.C.Code, name = k.C.Name, plant = k.C.PlantCode, plant_name = pl?.Name ?? k.C.PlantCode, holding_limit_days = k.C.HoldingLimitDays,
                device = k.Dev?.Label, device_id = k.Dev?.Id, sign_key = k.Dev is null ? null : auth.DeviceSignKey(k.Dev.Id), vehicles = await Vehicles(db, k.C),
                staff = k.Staff, staff_ok = !k.StaffBad,
            });
        });

        x.MapGet("/vehicles", async (HttpContext ctx, AppDb db, AuthService auth) => Results.Ok(new { vehicles = await Vehicles(db, (await Auth(ctx, db, auth)).C) }));

        x.MapGet("/holding", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var c = (await Auth(ctx, db, auth)).C; var now = DateTime.UtcNow;
            var rows = await db.Pallets.Where(p => p.CustomerCode == c.Code && p.HomePlant == c.PlantCode && p.Status == "AT_CUSTOMER").OrderBy(p => p.DispatchDate).ToListAsync();
            var limit = c.HoldingLimitDays is > 0 ? c.HoldingLimitDays.Value : (await db.Plants.FindAsync(c.PlantCode))?.HoldingDaysDefault ?? 30;
            return Results.Ok(new
            {
                customer = c.Code, plant = c.PlantCode, count = rows.Count, holding_limit_days = limit,
                pallets = rows.Select(p => new { pallet_no = p.PalletNo, tag = p.CurrentTag, type = p.PalletType, challan = p.ChallanRef, dispatched = p.DispatchDate,
                    days = p.DispatchDate is { } d ? (int?)(int)(now - d).TotalDays : null, overdue = p.DispatchDate is { } d2 && (now - d2).TotalDays >= limit + 1 }),
            });
        });

        x.MapPost("/validate", async (ValidateIn body, HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var c = (await Auth(ctx, db, auth)).C;
            if (body.tags.Count is < 1 or > 500) throw new ApiError(422, "1 to 500 tags");
            var o = new List<object>(); var okN = 0;
            foreach (var t in body.tags)
            {
                var pal = await ld.Resolve(t);
                if (pal is null) o.Add(new { scanned = t, ok = false, reason = "unknown tag" });
                else if (pal.CustomerCode != c.Code || pal.Status != "AT_CUSTOMER")
                    o.Add(new { scanned = t, ok = false, pallet_no = pal.PalletNo, reason = pal.CustomerCode != null && pal.CustomerCode != c.Code ? "not at your site in AIS records" : $"ledger shows {pal.Status}" });
                else { o.Add(new { scanned = t, ok = true, pallet_no = pal.PalletNo, type = pal.PalletType }); okN++; }
            }
            return Results.Ok(new { results = o, ok_count = okN });
        });

        x.MapGet("/incoming", async (HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var c = (await Auth(ctx, db, auth)).C; var o = new List<Dictionary<string, object?>>();
            foreach (var k in await Incoming(db, c).Take(60).ToListAsync()) o.Add(await Delivery(k, db));
            bool Open(Dictionary<string, object?> d) => (int)d["received"]! < (int)d["expected"]! || ((List<string?>)d["extra"]!).Count > 0;
            return Results.Ok(new { deliveries = o.Where(Open).Take(40).Concat(o.Where(d => !Open(d)).Take(10)) });
        });

        x.MapPost("/receive", async (ReceiveIn body, HttpContext ctx, AppDb db, AuthService auth, Loading ld) =>
        {
            var k = await Auth(ctx, db, auth); var c = k.C;
            if (body.scanned.Count is < 1 or > 500) throw new ApiError(422, "1 to 500 scans");
            var staff = await NeedStaff(k, "CUST_RECEIVE", db, auth);
            var pk = body.picklist_no != null ? await db.PickLists.FindAsync(body.picklist_no) : null;
            if (pk is null && body.gcs != null)
            {
                var gs = body.gcs.Trim(); var g = gs.StartsWith("AIS1|GCS|") ? gs.Split('|')[2] : gs.ToUpperInvariant();
                pk = await Incoming(db, c).FirstOrDefaultAsync(p => p.GcsNo == g || p.ChallanNo == g);
            }
            if (pk is null || pk.CustomerCode != c.Code || pk.PlantCode != c.PlantCode) throw new ApiError(404, "Delivery not found for this customer");
            if (pk.Status is not ("DISPATCHED" or "CLOSED")) throw new ApiError(400, "This delivery has not left AIS yet - receive it after the vehicle is gated out");
            var on = (await db.PickListLines.Where(l => l.PicklistNo == pk.PicklistNo).Select(l => l.PalletNo).ToListAsync()).ToHashSet();
            var who = staff ?? $"EXT:{c.Code}"; var res = new List<object>();
            foreach (var sc in body.scanned)
            {
                var pal = await ld.Resolve(sc); var pno = pal?.PalletNo ?? (sc.Trim().Length > 40 ? sc.Trim()[..40] : sc.Trim());
                if (!db.CustomerReceipts.Local.Any(r => r.PicklistNo == pk.PicklistNo && r.PalletNo == pno) && !await db.CustomerReceipts.AnyAsync(r => r.PicklistNo == pk.PicklistNo && r.PalletNo == pno))
                    db.CustomerReceipts.Add(new CustomerReceipt { PicklistNo = pk.PicklistNo, PlantCode = pk.PlantCode, CustomerCode = c.Code, PalletNo = pno, OnLoad = on.Contains(pno), ReceivedBy = who, Device = k.Dev?.Label });
                res.Add(new { scanned = sc, pallet_no = pno, @ref = Loading.ShortRef(pno), on_load = on.Contains(pno) });
            }
            Audit(db, who, c.PlantCode, "CUST_RECEIVE", "picklist", pk.PicklistNo, body, ctx);
            await db.SaveChangesAsync();
            var d = await Delivery(pk, db); d["results"] = res; return Results.Ok(d);
        });

        x.MapPost("/return-slip", async (ExtSlipIn body, HttpContext ctx, AppDb db, AuthService auth, Loading ld, Slips slips, Zones zones) =>
        {
            var k = await Auth(ctx, db, auth); var c = k.C;
            if (body.pallets.Count is < 1 or > 500) throw new ApiError(422, "1 to 500 pallets");
            var staff = await NeedStaff(k, "CUST_RETURN", db, auth);
            if (await db.Plants.FindAsync(c.Code) != null) throw new ApiError(400, "Other AIS plants return pallets with a challan only - not a return slip");
            var who = k.Dev != null ? (staff ?? $"HHT:{c.Code}:{k.Dev.Label}") : $"EXT:{c.Code}"; who = who.Length > 40 ? who[..40] : who;
            if (body.client_ref != null)
            {
                var r0 = $"ref:{body.client_ref}";
                if (await db.ReturnSlips.FirstOrDefaultAsync(s => s.CustomerCode == c.Code && s.PlantCode == c.PlantCode && (s.Remarks == r0 || s.Remarks!.StartsWith(r0 + " |"))) is { } dup)
                { var d0 = await SlipOut(dup, db, auth); d0["duplicate"] = true; return Results.Ok(d0); }
            }
            var off = (body.slip_no ?? "").Trim().ToUpperInvariant();
            if (off.Length > 0 && !(k.Dev != null && off.StartsWith($"RO-{c.PlantCode}-{k.Dev.Id}-"))) throw new ApiError(400, "Offline slip number not issued to this HHT");
            var warnings = new List<string>();
            if (off.Length > 0 && await db.ReturnSlips.FindAsync(off) is { } opened)        // opened at the AIS gate from its printed QR: add the details
            {
                if (opened.CustomerCode != c.Code || opened.PlantCode != c.PlantCode) throw new ApiError(400, "Slip belongs to another customer");
                opened.CustomerChallanNo ??= body.customer_challan_no; opened.DriverName ??= body.driver_name; opened.DriverMobile ??= body.driver_mobile;
                var have = await db.ReturnSlipLines.Where(l => l.SlipNo == off).ToDictionaryAsync(l => l.PalletNo);
                foreach (var sc in body.pallets)
                {
                    var pal = await ld.Resolve(sc); var pno = pal?.PalletNo ?? sc;
                    var sr = pal != null ? Loading.ShortRef(pno) : null;
                    if (!have.ContainsKey(pno) && sr != null && have.Remove(sr, out var sl0)) { sl0.PalletNo = pno.Length > 30 ? pno[..30] : pno; have[pno] = sl0; }
                    if (have.TryGetValue(pno, out var line)) { if (opened.Status != "CLOSED") { line.Declared = true; if (line.Exception == "EXCESS") line.Exception = null; } continue; }
                    if (opened.Status == "CLOSED") { warnings.Add($"slip already closed at AIS - {pno} on the HHT list is not on the closed slip"); continue; }
                    if (pal is { Status: "AT_CUSTOMER" } && pal.CustomerCode == c.Code) PalletRules.Move(db, pal, "IN_RETURN", "RETURN_SLIP_EXT", $"EXT:{c.Code}", customer: c.Code, reference: off);
                    else if (pal is null) warnings.Add($"{sc}: unknown tag, listed as declared");
                    db.ReturnSlipLines.Add(have[pno] = new ReturnSlipLine { SlipNo = off, PalletNo = pno.Length > 30 ? pno[..30] : pno, Declared = true });
                }
                if (opened.Status != "CLOSED") { if (body.client_ref != null) opened.Remarks = $"ref:{body.client_ref}"; opened.DeclaredQty = Math.Max(opened.DeclaredQty, have.Count); }
                Audit(db, $"EXT:{c.Code}", c.PlantCode, opened.Status == "CLOSED" ? "RETURN_SLIP_OFFLINE_MERGE_CLOSED" : "RETURN_SLIP_OFFLINE_MERGE", "slip", off, body, ctx);
                await db.SaveChangesAsync();
                var dm = await SlipOut(opened, db, auth); dm["warnings"] = warnings; dm["duplicate"] = true; return Results.Ok(dm);
            }
            var no = off.Length > 0 ? off : await slips.DocNumber(c.PlantCode, "RTS");
            var slip = new ReturnSlip
            {
                SlipNo = no, PlantCode = c.PlantCode, CustomerCode = c.Code, Mode = "A", VehicleNo = body.vehicle_no.ToUpperInvariant().Replace(" ", ""),
                CustomerChallanNo = body.customer_challan_no, CustomerChallanDate = body.customer_challan_date, DriverName = body.driver_name, DriverMobile = body.driver_mobile,
                Source = k.Dev != null ? "CUST_HHT" : "EXT_API", CreatedBy = who, Status = "OPEN",
                Remarks = body.client_ref != null ? $"ref:{body.client_ref}" + (body.remarks != null ? $" | {body.remarks}" : "") : body.remarks,
            };
            var seen = new HashSet<string>();
            foreach (var sc in body.pallets)
            {
                var pal = await ld.Resolve(sc); string pno;
                if (pal is null) { warnings.Add($"{sc}: unknown tag, listed as declared"); pno = sc; }
                else
                {
                    pno = pal.PalletNo;
                    // returned but the dispatch was never scanned: correct the ledger - only this plant's pallet, not inside the plant
                    var may = pal.HomePlant == c.PlantCode && pal.LocationPlant is null && (pal.Status == "AVAILABLE"
                        || pal.Status == "ALLOCATED" && pal.PicklistNo != null && (await db.PickLists.FindAsync(pal.PicklistNo))?.CustomerCode == c.Code);
                    if (may && pal.Status is "AVAILABLE" or "ALLOCATED")
                    {
                        warnings.Add(zones.Miss(pal, c.PlantCode, "RETURN_SLIP", "OUT_GATE", "AT_CUSTOMER", "AUTO_CORRECTED",
                            $"{pal.PalletNo} returned by {c.Code} but ledger shows {pal.Status} - dispatch was never scanned", $"EXT:{c.Code}", null, no));
                        PalletRules.Move(db, pal, "IN_RETURN", "RETURN_SLIP_MISSED_DISPATCH", $"EXT:{c.Code}", customer: c.Code, reference: no, force: true);
                        Zones.SetLoad(pal, "EMPTY");
                    }
                    else if (pal.CustomerCode != c.Code || pal.Status != "AT_CUSTOMER")
                        warnings.Add(pal.CustomerCode != null && pal.CustomerCode != c.Code ? $"{pno}: not at your site in AIS records" : $"{pno}: ledger shows {pal.Status}");
                    else PalletRules.Move(db, pal, "IN_RETURN", "RETURN_SLIP_EXT", $"EXT:{c.Code}", customer: c.Code, reference: no);
                }
                if (seen.Add(pno)) db.ReturnSlipLines.Add(new ReturnSlipLine { SlipNo = no, PalletNo = pno.Length > 30 ? pno[..30] : pno, Declared = true });
            }
            slip.DeclaredQty = seen.Count;
            db.ReturnSlips.Add(slip);
            Audit(db, $"EXT:{c.Code}", c.PlantCode, "RETURN_SLIP_CREATE_EXT", "slip", no, body, ctx);
            await db.SaveChangesAsync();
            var d = await SlipOut(slip, db, auth); d["warnings"] = warnings; return Results.Ok(d);
        });

        x.MapGet("/return-slip/{slip_no}", async (string slip_no, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var c = (await Auth(ctx, db, auth)).C;
            var sl = await db.ReturnSlips.FindAsync(slip_no);
            if (sl is null || sl.CustomerCode != c.Code || sl.PlantCode != c.PlantCode) throw new ApiError(404, "Slip not found");
            return Results.Ok(await SlipOut(sl, db, auth));
        });

        x.MapGet("/return-slip/{slip_no}/label", async (string slip_no, string? t, AppDb db, AuthService auth) =>
        {
            var sl = await db.ReturnSlips.FindAsync(slip_no);
            if (sl is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(t ?? ""), Encoding.UTF8.GetBytes(LabelToken(slip_no, auth))))
                throw new ApiError(403, "Invalid label link");
            return Results.Content(await SlipLabelHtml(sl, db, auth), "text/html; charset=utf-8");
        });

        // ---------------------------------------------------------------- key management and customer HHT pairing (internal)
        var g = app.MapGroup("/api/v1");
        g.MapPost("/customers/{plant}/{code}/api-key", async (string plant, string code, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var c = await db.Customers.FirstOrDefaultAsync(x2 => x2.Code == code && x2.PlantCode == plant.ToUpper()) ?? throw new ApiError(404, "Customer not found");
            var key = "ais_" + Base64UrlToken(30);
            (c.ApiKeyHash, c.ApiKeyPrefix) = (AuthService.HashPw(key), key[..8]);
            auth.Audit(p, "CUSTOMER_API_KEY", "customer", $"{code}@{plant}", ctx, c.PlantCode); await db.SaveChangesAsync();
            return Results.Ok(new { customer = code, plant = plant.ToUpper(), api_key = key, note = "Shown once. Share with the customer over a secure channel." });
        });
        g.MapDelete("/customers/{plant}/{code}/api-key", async (string plant, string code, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var c = await db.Customers.FirstOrDefaultAsync(x2 => x2.Code == code && x2.PlantCode == plant.ToUpper()) ?? throw new ApiError(404, "Customer not found");
            (c.ApiKeyHash, c.ApiKeyPrefix) = (null, null);
            auth.Audit(p, "CUSTOMER_API_KEY_REVOKE", "customer", $"{code}@{plant}", ctx, c.PlantCode); await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/customers/{cid:int}/devices", async (int cid, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var c = await db.Customers.FindAsync(cid) ?? throw new ApiError(404, "Customer not found"); p.RequirePlant(c.PlantCode);
            return Results.Ok((await db.CustomerDevices.Where(d => d.CustomerId == cid).OrderByDescending(d => d.Id).ToListAsync()).Select(d => new
            { id = d.Id, label = d.Label, created_at = d.CreatedAt, created_by = d.CreatedBy, last_seen = d.LastSeen, last_route = d.LastRoute, app_version = d.AppVersion, revoked = d.RevokedAt != null }));
        });
        g.MapPost("/customers/{cid:int}/devices", async (int cid, PairIn body, HttpContext ctx, AppDb db, AuthService auth, IConfiguration conf) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var c = await db.Customers.FindAsync(cid) ?? throw new ApiError(404, "Customer not found"); p.RequirePlant(c.PlantCode);
            if (string.IsNullOrWhiteSpace(body.label) || body.label.Length > 60) throw new ApiError(422, "label 1 to 60 characters");
            var key = "aisd_" + Base64UrlToken(30);
            var d = new CustomerDevice { CustomerId = c.Id, Label = body.label.Trim(), KeyPrefix = key[..8], KeyHash = AuthService.HashPw(key), CreatedBy = p.User.UserId };
            db.CustomerDevices.Add(d); await db.SaveChangesAsync();
            var lan = LanAddresses(conf); var wan = (conf["AssetTrack:PublicApiUrl"] ?? Environment.GetEnvironmentVariable("PALLET_PUBLIC_API_URL") ?? "").Trim().TrimEnd('/');
            var text = "AISCUST1|" + B64Url(JsonSerializer.Serialize(new { v = 1, p = c.PlantCode, c = c.Code, n = c.Name, k = key, d = d.Label, i = d.Id, s = auth.DeviceSignKey(d.Id), lan, ports = Ports(conf, ctx.Request.Host.Port ?? (ctx.Request.IsHttps ? 443 : 80)), wan }));
            var svg = new SvgQRCode(new QRCodeGenerator().CreateQrCode(text, QRCodeGenerator.ECCLevel.L)).GetGraphic(4, "#0f172a", "#ffffff");
            auth.Audit(p, "CUSTOMER_HHT_PAIR", "customer", $"{c.Code}@{c.PlantCode}", ctx, c.PlantCode, newValue: new { device = d.Label }); await db.SaveChangesAsync();
            return Results.Ok(new { id = d.Id, label = d.Label, pairing = text, qr_svg = svg, lan, wan, note = "Scan this QR on the customer's HHT (Login screen > Customer device). Shown once." });
        });
        g.MapDelete("/customers/{cid:int}/devices/{did:int}", async (int cid, int did, HttpContext ctx, AppDb db, AuthService auth) =>
        {
            var p = await auth.Current(ctx); p.Require("GLOBAL_MASTERS");
            var d = await db.CustomerDevices.FindAsync(did);
            if (d is null || d.CustomerId != cid) throw new ApiError(404, "Device not found");
            var c = (await db.Customers.FindAsync(cid))!; p.RequirePlant(c.PlantCode);
            d.RevokedAt = DateTime.UtcNow;
            auth.Audit(p, "CUSTOMER_HHT_REMOVE", "customer", $"{c.Code}@{c.PlantCode}", ctx, c.PlantCode, newValue: new { device = d.Label }); await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });
    }

    public static async Task<string> SlipLabelHtml(ReturnSlip sl, AppDb db, AuthService auth)
    {
        var slip_no = sl.SlipNo;
            var c = await db.Customers.FirstOrDefaultAsync(x2 => x2.Code == sl.CustomerCode && x2.PlantCode == sl.PlantCode);
        var pl = await db.Plants.FindAsync(sl.PlantCode);
        var lines = await db.ReturnSlipLines.Where(l => l.SlipNo == slip_no).Select(l => l.PalletNo).ToListAsync();
        var svg = new SvgQRCode(new QRCodeGenerator().CreateQrCode(SlipQr(sl, auth), QRCodeGenerator.ECCLevel.M)).GetGraphic(5);
        static string E(object? v) => WebUtility.HtmlEncode(v?.ToString() ?? "");
        var rows = string.Concat(lines.Select((p, i) => $"<tr><td>{i + 1}</td><td>{E(p)}</td><td>{E(Loading.ShortRef(p))}</td></tr>"));
        const string css = "@page{size:A4;margin:12mm}body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#111;margin:0}.top{display:flex;justify-content:space-between;align-items:flex-start;border:2px solid #1e3a8a;padding:10px;border-radius:6px}h1{font-size:20px;margin:0;color:#1e3a8a}.qr svg{width:150px;height:150px}table{border-collapse:collapse;width:100%;margin-top:10px}th,td{border:1px solid #94a3b8;padding:4px 6px;text-align:left}th{background:#1e3a8a;color:#fff}.kv td{border:none;padding:2px 6px}.foot{margin-top:16px;font-size:10px;color:#64748b;display:flex;justify-content:space-between}.sign{display:flex;gap:10px;margin-top:22px}.sign div{flex:1;border:1px solid #94a3b8;height:60px;padding:4px;font-weight:bold}@media print{button{display:none}}";
        var html = $$"""
<!doctype html><html><head><meta charset="utf-8"><title>Pallet Return Slip {{E(sl.SlipNo)}}</title><style>{{css}}</style></head><body>
<div class="top"><div><h1>PALLET RETURN SLIP</h1><div>Returnable pallets of Asahi India Glass Ltd - plant <b>{{E(sl.PlantCode)}} {{E(pl?.Name)}}</b></div>
<table class="kv"><tr><td>Slip No</td><td><b>{{E(sl.SlipNo)}}</b></td></tr><tr><td>Customer</td><td><b>{{E(c?.Name ?? sl.CustomerCode)}}</b> ({{E(sl.CustomerCode)}})</td></tr>
<tr><td>Vehicle</td><td><b>{{E(sl.VehicleNo)}}</b></td></tr><tr><td>Customer challan</td><td>{{E(sl.CustomerChallanNo)}}</td></tr><tr><td>Driver</td><td>{{E(sl.DriverName)}} {{E(sl.DriverMobile)}}</td></tr>
<tr><td>Pallets</td><td><b>{{sl.DeclaredQty}}</b></td></tr><tr><td>Made</td><td>{{sl.CreatedAt.ToString("dd-MMM-yy HH:mm", CultureInfo.InvariantCulture)}} UTC</td></tr></table></div>
<div class="qr">{{svg}}<div style="text-align:center;font-size:10px">Scan at the AIS IN gate</div></div></div>
<table><tr><th>#</th><th>Pallet</th><th>Ref</th></tr>{{rows}}</table>
<div class="sign"><div>Customer (stores)</div><div>Driver</div><div>AIS security (IN gate)</div></div>
<div class="foot"><span>AIS AssetTrack v{{Program.Version}} · Developed by RYZ Systems</span><span><button onclick="print()">Print</button></span></div>
</body></html>
""";
        return html;
    }

    static string Base64UrlToken(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
