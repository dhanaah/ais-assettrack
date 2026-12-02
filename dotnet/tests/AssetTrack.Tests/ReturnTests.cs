using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>Return slips: Option B at the IN gate, Option A gate-in by signed QR, IN-gate register, close rules. Developed by RYZ Systems</summary>
public class ReturnTests : IDisposable
{
    const string Secret = "RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR";
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atr_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public ReturnTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", Secret);
            b.UseSetting("AssetTrack:GcsScheduler", "0"); b.UseSetting("AssetTrack:BenchScheduler", "0"); b.UseSetting("AssetTrack:RetryJob", "0"); b.UseSetting("AssetTrack:PicklistSource", "APP");
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai" });
        db.Customers.Add(new Customer { Code = "5501", PlantCode = "AAC", Name = "Kia" });
        db.SaveChanges();
    }
    public void Dispose() { c.Dispose(); app.Dispose(); try { File.Delete(dbFile); } catch { } }
    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    async Task Admin()
    {
        var t = (await J(await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@123" }))).GetProperty("token").GetString();
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password") { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
        r.Headers.Authorization = new("Bearer", t);
        tok = (await J(await c.SendAsync(r))).GetProperty("token").GetString()!;
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        var u = db.Users.Single(x => x.UserId == "admin"); u.SupervisorAllowed = true; u.SupervisorPinHash = AssetTrack.Api.Security.AuthService.HashPw("2468");
        db.SaveChanges();
    }
    Task<HttpResponseMessage> Send(HttpMethod m, string url, object? body = null, bool hht = true)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Authorization = new("Bearer", tok);
        r.Headers.Add("x-plant", "AAC");
        if (hht) { r.Headers.Add("x-device", "HHT"); r.Headers.Add("x-device-id", "GATE-01"); }
        if (body != null) r.Content = JsonContent.Create(body);
        return c.SendAsync(r);
    }

    [Fact]
    public async Task Slip_exception_line_can_be_resolved()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.ReturnSlips.Add(new ReturnSlip { SlipNo = "RS-T-1", PlantCode = "AAC", CustomerCode = "C1", Status = "RECEIVING" });
            db.ReturnSlipLines.Add(new ReturnSlipLine { SlipNo = "RS-T-1", PalletNo = "P-X1", Declared = false, Received = true, Exception = "NOT_DECLARED" });
            db.SaveChanges();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/v1/slips/RS-T-1/resolve/P-NONE", hht: false)).StatusCode);
        var r = await Send(HttpMethod.Post, "/api/v1/slips/RS-T-1/resolve/P-X1", hht: false);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using var s2 = app.Services.CreateScope();
        Assert.True(s2.ServiceProvider.GetRequiredService<AppDb>().ReturnSlipLines.Single(x => x.PalletNo == "P-X1").Resolved);
    }

    [Fact]
    public async Task Option_b_slip_at_the_in_gate()
    {
        await Admin();
        Assert.Contains("photo proof", (await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4 }))).GetProperty("detail").GetString());
        Assert.Contains("AIS plant", (await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "AAC", mode = "B2", declared_qty = 4, doc_photo_count = 1 }))).GetProperty("detail").GetString());
        var sl = await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4, vehicle_no = "tn 01 ab 1", doc_photo_count = 1, doc_total = 5 }));
        var no = sl.GetProperty("slip_no").GetString()!;
        Assert.Equal("AAC-RTS-000001", no);
        Assert.Equal("PENDING_VERIFICATION", sl.GetProperty("status").GetString());
        Assert.StartsWith("GCS-I-AAC-", sl.GetProperty("gcs_in_no").GetString());
        Assert.Contains("says 5", sl.GetProperty("warnings")[0].GetString());
        var ge = await J(await Send(HttpMethod.Get, "/api/v1/gate-entries", hht: false));
        Assert.Equal(("SLIP_B", "PENDING_VERIFICATION"), (ge[0].GetProperty("kind").GetString(), ge[0].GetProperty("yard_status").GetString()));
        // same device number again: the same slip comes back
        var dup = await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 4, slip_no = no, doc_photo_count = 1 }));
        Assert.True(dup.GetProperty("duplicate").GetBoolean());
        // close: count 4 but nothing scanned at the yard -> PIN needed
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { })).StatusCode);
        var cl = await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { supervisor_pin = "2468", remarks = "driver count wrong" }));
        Assert.Equal("CLOSED", cl.GetProperty("status").GetString());
        Assert.Contains("Already closed", (await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { supervisor_pin = "2468" }))).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Option_a_slip_needs_the_signed_qr()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.ReturnSlips.Add(new ReturnSlip { SlipNo = "KIA-0007", PlantCode = "AAC", CustomerCode = "5501", Mode = "A", Source = "CUST_HHT", VehicleNo = "TN01AB1", DeclaredQty = 3 });
            db.SaveChanges();
        }
        var body = "AIS1|RS|KIA-0007|AAC|5501|TN01AB1|3|2612011030";
        Assert.Contains("check code invalid", (await J(await Send(HttpMethod.Post, $"/api/v1/slips/{Uri.EscapeDataString(body + "|ABCDEF12")}/gate-in"))).GetProperty("detail").GetString());
        Assert.Contains("scan the QR", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in"))).GetProperty("detail").GetString());
        var qr = body + "|" + Loading.Sig(body, Secret);
        Assert.Contains("Vehicle mismatch", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr, vehicle_no = "TN02X9" }))).GetProperty("detail").GetString());
        var r = await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr, vehicle_no = "tn01 ab1" }));
        Assert.Equal("IN_GATE", r.GetProperty("status").GetString());
        Assert.Contains("Slip is IN_GATE", (await J(await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr }))).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/slips/KIA-0007/gate-in", new { qr }, hht: false)).StatusCode);
    }
    object Ev(string id, string type, object payload) => new { event_id = id, device_id = "YARD-01", event_type = type, payload, local_ts = DateTime.UtcNow };

    [Fact]
    public async Task Yard_receives_the_option_b_pallets()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            for (var i = 1; i <= 3; i++)
                db.Pallets.Add(new Pallet { PalletNo = $"AIS-AAC-RW-0000{i}-000000{i}", HomePlant = "AAC", PalletType = "RW", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-9) });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00009-0000009", HomePlant = "AAC", PalletType = "RW", Status = "AVAILABLE", LocationPlant = "AAC" });
            db.SaveChanges();
        }
        var no = (await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 3, doc_photo_count = 1 }))).GetProperty("slip_no").GetString()!;
        var r = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new
        {
            events = new[]
            {
                Ev("e1", "PALLET_SCAN_YARD", new { slip_no = no, scanned = "AIS-AAC-RW-00001-0000001" }),
                Ev("e2", "PALLET_SCAN_YARD", new { slip_no = no, scanned = "AIS-AAC-RW-00002-0000002" }),
                Ev("e3", "PALLET_SCAN_YARD", new { slip_no = no, scanned = "AIS-AAC-RW-00003-0000003", damaged = true }),
                Ev("e4", "PALLET_SCAN_YARD", new { slip_no = no, scanned = "AIS-AAC-RW-00009-0000009" }),     // already in the plant
                Ev("e5", "PALLET_SCAN_YARD", new { scanned = "XX-UNKNOWN" }),
                Ev("e6", "PALLET_SCAN_DOCK", new { picklist_no = "P1", scanned = "X" }),
                Ev("e7", "PALLET_SCAN_YARD", new { slip_no = "NO-SUCH", scanned = "AIS-AAC-RW-00001-0000001" }),
            },
        }));
        var res = r.GetProperty("results").EnumerateArray().ToDictionary(x => x.GetProperty("event_id").GetString()!, x => (x.GetProperty("status").GetString(), x.GetProperty("result").GetString()));
        Assert.Equal(("APPLIED", "AIS-AAC-RW-00001-0000001 AVAILABLE"), res["e1"]);
        Assert.Equal("EXCEPTION", res["e3"].Item1); Assert.Contains("DAMAGED", res["e3"].Item2);
        Assert.Contains("ALREADY_IN", res["e4"].Item2);
        Assert.Contains("quarantined", res["e5"].Item2);
        Assert.Equal("REJECTED", res["e6"].Item1);
        Assert.Contains("not endorsed at the IN gate", res["e7"].Item2);
        // resend: answered from the inbox, never applied twice
        var again = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("e1", "PALLET_SCAN_YARD", new { slip_no = no, scanned = "AIS-AAC-RW-00001-0000001" }) } }));
        Assert.True(again.GetProperty("results")[0].GetProperty("duplicate").GetBoolean());
        var d = await J(await Send(HttpMethod.Get, $"/api/v1/slips/{no}", hht: false));
        Assert.Equal("RECEIVING", d.GetProperty("slip").GetProperty("status").GetString());
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var p1 = db.Pallets.Find("AIS-AAC-RW-00001-0000001")!;
            Assert.Equal(("AVAILABLE", "YARD", "EMPTY", (string?)null), (p1.Status, p1.Zone, p1.LoadState, p1.CustomerCode));
            Assert.Equal("DAMAGED", db.Pallets.Find("AIS-AAC-RW-00003-0000003")!.Status);
            db.ReturnSlips.Find(no)!.DocPhotos = "[\"p1.jpg\"]"; db.SaveChanges();        // photo proof synced from the gate HHT
        }
        // 3 counted at the gate, 3 received (the ALREADY_IN pallet does not count) -> but an open DAMAGED / ALREADY_IN exception: PIN
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { })).StatusCode);
        await Send(HttpMethod.Post, $"/api/v1/slips/{no}/resolve/AIS-AAC-RW-00003-0000003", hht: false);
        await Send(HttpMethod.Post, $"/api/v1/slips/{no}/resolve/AIS-AAC-RW-00009-0000009", hht: false);
        var cl = await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/close", new { }));
        Assert.Equal("CLOSED", cl.GetProperty("status").GetString());
    }
    [Fact]
    public async Task In_plant_moves_and_other_plant_receipt()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.Plants.Add(new Plant { Code = "ASP", Name = "Pune" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00010-0000010", HomePlant = "AAC", PalletType = "RW", Status = "AVAILABLE", LocationPlant = "AAC", Zone = "YARD" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-ASP-RW-00020-0000020", HomePlant = "ASP", PalletType = "RW", Status = "AT_CUSTOMER", CustomerCode = "AAC", ChallanRef = "ASP/00020" });
            db.Lpns.Add(new Lpn { LpnNo = "P555", PlantCode = "ASP", PartNo = "FG.1", Qty = 10, PalletNo = "AIS-ASP-RW-00020-0000020", Status = "DISPATCHED" });
            db.SaveChanges();
        }
        const string own = "AIS-AAC-RW-00010-0000010";
        var r = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new
        {
            events = new[]
            {
                Ev("m1", "PALLET_MOVE", new { scanned = own, to_zone = "PRODUCTION" }),
                Ev("m2", "PALLET_MOVE", new { scanned = own, to_zone = "DISPATCH" }),                  // Production -> Dispatch not allowed
                Ev("m3", "PALLET_MOVE", new { scanned = own, to_zone = "FGWH" }),
                Ev("m4", "PALLET_MOVE", new { scanned = own, to_zone = "PRODUCTION" }),                // no reason
                Ev("m5", "PALLET_MOVE", new { scanned = own, to_zone = "PRODUCTION", remarks = "lot out" }),
                Ev("m6", "PALLET_MOVE", new { scanned = own, to_zone = "PACKING" }),                   // skipped FGWH -> recorded
                Ev("r1", "PLANT_RECEIPT", new { scanned = "P555", zone = "FGWH", strict = true }),       // challan not at the IN gate
            },
        }));
        var res = r.GetProperty("results").EnumerateArray().ToDictionary(x => x.GetProperty("event_id").GetString()!, x => (x.GetProperty("status").GetString(), x.GetProperty("result").GetString()));
        Assert.Equal(("APPLIED", $"{own}: YARD -> PRODUCTION (EMPTY)"), res["m1"]);
        Assert.Contains("FGWH first", res["m2"].Item2);
        Assert.Equal("APPLIED", res["m3"].Item1);
        Assert.Contains("give the reason", res["m4"].Item2);
        Assert.Contains("FGWH -> PRODUCTION (LOADED)", res["m5"].Item2);
        Assert.Contains("FGWH first", res["m6"].Item2);
        Assert.Contains("not endorsed at the IN gate", res["r1"].Item2);
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.GateEntries.Add(new GateEntry { EntryNo = "AAC-GE-9", PlantCode = "AAC", Kind = "CHALLAN", RefNo = "ASP/00020", FromParty = "ASP" });
            db.SaveChanges();
        }
        var r2 = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("r2", "PLANT_RECEIPT", new { scanned = "P555", zone = "FGWH", strict = true }) } }));
        Assert.Contains("received at FGWH from ASP", r2.GetProperty("results")[0].GetProperty("result").GetString());
        using (var s = app.Services.CreateScope())
        {
            var pal = s.ServiceProvider.GetRequiredService<AppDb>().Pallets.Find("AIS-ASP-RW-00020-0000020")!;
            Assert.Equal(("IN_WIP", "FGWH", "AAC", (string?)null), (pal.Status, pal.Zone, pal.LocationPlant, pal.CustomerCode));
        }
    }
    [Fact]
    public async Task Dock_scan_of_part_cards_and_pallets()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.PickLists.Add(new PickList { PicklistNo = "PL-1", PlantCode = "AAC", CustomerCode = "5501", DispatchType = "CUSTOMER", PartNo = "FG.1", PartQty = 20, Qty = 2, Status = "OPEN" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00030-0000030", HomePlant = "AAC", PalletType = "RW", Status = "AVAILABLE", LocationPlant = "AAC", Zone = "FGWH" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00031-0000031", HomePlant = "AAC", PalletType = "RW", Status = "AVAILABLE", LocationPlant = "AAC", Zone = "YARD" });
            db.Lpns.Add(new Lpn { LpnNo = "L1", PlantCode = "AAC", PartNo = "FG.1", Qty = 10, PalletNo = "AIS-AAC-RW-00030-0000030" });
            db.Lpns.Add(new Lpn { LpnNo = "L2", PlantCode = "AAC", PartNo = "FG.1", Qty = 10, PalletNo = "AIS-AAC-RW-00030-0000030" });
            db.Lpns.Add(new Lpn { LpnNo = "L3", PlantCode = "AAC", PartNo = "FG.9", Qty = 5, PalletNo = "AIS-AAC-RW-00031-0000031" });
            db.Lpns.Add(new Lpn { LpnNo = "L4", PlantCode = "AAC", PartNo = "FG.1", Qty = 5, PalletNo = "AIS-AAC-RW-00031-0000031" });
            db.SaveChanges();
        }
        var r = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new
        {
            events = new[]
            {
                Ev("d1", "PALLET_SCAN_DOCK", new { picklist_no = "PL-1", scanned = "AIS-AAC-RW-00030-0000030" }),
                Ev("d2", "PALLET_SCAN_DOCK", new { picklist_no = "PL-1", scanned = "L3" }),        // wrong part
                Ev("d3", "PALLET_SCAN_DOCK", new { picklist_no = "PL-1", scanned = "L4" }),        // over the pick list balance
                Ev("d4", "PALLET_UNSCAN_DOCK", new { picklist_no = "PL-1", scanned = "L2" }),
                Ev("d5", "PALLET_SCAN_DOCK", new { picklist_no = "PL-1", scanned = "L4" }),        // balance freed; pallet in YARD -> missed move to Packing (nearest dispatch zone)
            },
        }));
        var res = r.GetProperty("results").EnumerateArray().ToDictionary(x => x.GetProperty("event_id").GetString()!, x => (x.GetProperty("status").GetString(), x.GetProperty("result").GetString()));
        Assert.Equal(("APPLIED", "AIS-AAC-RW-00030-0000030: 2 LPN (L1, L2)"), res["d1"]);
        Assert.Contains("is part FG.9", res["d2"].Item2);
        Assert.Contains("exceeds pick list balance", res["d3"].Item2);
        Assert.Equal(("APPLIED", "LPN L2 removed"), res["d4"]);
        Assert.Equal("EXCEPTION", res["d5"].Item1); Assert.Contains("MISSED SCAN (MOVE_YARD_PACKING)", res["d5"].Item2);
        using var s2 = app.Services.CreateScope();
        var db2 = s2.ServiceProvider.GetRequiredService<AppDb>();
        Assert.Equal(("ALLOCATED", "PL-1", "LOADED"), (db2.Pallets.Find("AIS-AAC-RW-00031-0000031")!.Status, db2.Pallets.Find("AIS-AAC-RW-00031-0000031")!.PicklistNo, db2.Pallets.Find("AIS-AAC-RW-00031-0000031")!.LoadState));
        Assert.Equal("AVAILABLE", db2.Lpns.Find("L2")!.Status);     // its reservation freed by the swap to L4
        Assert.Equal(2, db2.PickListLines.Count(x => x.PicklistNo == "PL-1"));
    }
    [Fact]
    public async Task Pdi_then_ebs_transfer_and_sales_order()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.Plants.Find("AAC")!.RejectSubinv = "REJ";
            db.SubInvRules.Add(new SubInvRule { PlantCode = "AAC", OkSubinv = "FG WH OE", OkLocator = "D1" });
            db.BlanketOrders.Add(new BlanketOrder { Id = 7, PlantCode = "AAC", CustomerCode = "5501", PartNo = "FG.1", BlanketNo = "BO-1", PoNumber = "PO-1", ScheduleQty = 100 });
            db.PickLists.Add(new PickList { PicklistNo = "PL-2", PlantCode = "AAC", CustomerCode = "5501", DispatchType = "CUSTOMER", PartNo = "FG.1", PartQty = 20, Qty = 1, Status = "PDI_PENDING", BlanketId = 7 });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00040-0000040", HomePlant = "AAC", Status = "ALLOCATED", PicklistNo = "PL-2", LocationPlant = "AAC", Zone = "FGWH" });
            foreach (var n in new[] { "M1", "M2" })
            {
                db.Lpns.Add(new Lpn { LpnNo = n, PlantCode = "AAC", PartNo = "FG.1", Qty = 10, PalletNo = "AIS-AAC-RW-00040-0000040", Status = "PICKED", PicklistNo = "PL-2", Subinventory = "FG STAGE" });
                db.PickListLpns.Add(new PickListLpn { PicklistNo = "PL-2", LpnNo = n, PalletNo = "AIS-AAC-RW-00040-0000040", PartNo = "FG.1", Qty = 10 });
            }
            db.PickListLines.Add(new PickListLine { PicklistNo = "PL-2", PalletNo = "AIS-AAC-RW-00040-0000040" });
            db.SaveChanges();
        }
        Assert.Contains("not yet checked", (await J(await Send(HttpMethod.Post, "/api/v1/picklists/PL-2/pdi-complete"))).GetProperty("detail").GetString());
        var r = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("q1", "PDI_MARK", new { picklist_no = "PL-2", scanned = "AIS-AAC-RW-00040-0000040", result = "OK" }) } }));
        Assert.Equal("2 LPN OK", r.GetProperty("results")[0].GetProperty("result").GetString());
        var c = await J(await Send(HttpMethod.Post, "/api/v1/picklists/PL-2/pdi-complete"));
        Assert.Equal("READY", c.GetProperty("status").GetString());          // STUB EBS: transfer accepted + verified, SO created
        Assert.StartsWith("SO", c.GetProperty("so_number").GetString());
        using var s2 = app.Services.CreateScope();
        var db2 = s2.ServiceProvider.GetRequiredService<AppDb>();
        Assert.Equal(("CONFIRMED", "FG WH OE", "D1", "PDI_OK"), (db2.Lpns.Find("M1")!.TxnState, db2.Lpns.Find("M1")!.Subinventory, db2.Lpns.Find("M1")!.Locator, db2.Lpns.Find("M1")!.Status));
        Assert.Equal(2, db2.LpnTxns.Count(t => t.PicklistNo == "PL-2" && t.Status == "CONFIRMED"));
        Assert.Equal(20, db2.BlanketOrders.Find(7)!.ReleasedQty);
    }
    [Fact]
    public async Task Wms_stock_upload_and_parts_masters()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.Lpns.Add(new Lpn { LpnNo = "OLD1", PlantCode = "AAC", PartNo = "FG.1", Qty = 4 });                                  // gone from WMS -> MISSING
            db.Lpns.Add(new Lpn { LpnNo = "R1", PlantCode = "AAC", PartNo = "FG.1", Qty = 8, Status = "RESERVED", ReservedFor = "PL-9", ReservedAt = DateTime.UtcNow });
            db.Lpns.Add(new Lpn { LpnNo = "PK1", PlantCode = "AAC", PartNo = "FG.1", Qty = 8, Status = "PICKED", PicklistNo = "PL-9", ReservedFor = "PL-9" });
            db.SaveChanges();
        }
        Assert.True((await J(await Send(HttpMethod.Get, "/api/v1/wms/status", hht: false))).GetProperty("stale").GetBoolean());
        var csv = "LPN,PART_NO,PART_DESC,QTY,SUBINVENTORY,LOCATOR,PALLET_NO\r\nN1,FG.1,\"Windshield, front\",40,FG-STORE,A-01,\r\nR1,FG.1,,8,FG-STORE,,\r\nPK1,FG.2,,9,FG-STORE,,\r\n,FG.3,,1,,,\r\n";
        var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(csv)), "file", "stock.csv" } };
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/wms/upload") { Content = form };
        req.Headers.Authorization = new("Bearer", tok); req.Headers.Add("x-plant", "AAC");
        var up = await J(await c.SendAsync(req));
        Assert.Equal((3, 1, 1, 1, 1), (up.GetProperty("rows").GetInt32(), up.GetProperty("bad_rows").GetInt32(), up.GetProperty("new").GetInt32(), up.GetProperty("missing").GetInt32(), up.GetProperty("protected").GetInt32()));
        Assert.Contains("in process (PICKED)", up.GetProperty("warnings")[0].GetString());
        Assert.False((await J(await Send(HttpMethod.Get, "/api/v1/wms/status", hht: false))).GetProperty("stale").GetBoolean());
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            Assert.Equal(("AVAILABLE", "Windshield, front", 40), (db.Lpns.Find("N1")!.Status, db.Lpns.Find("N1")!.PartDesc, db.Lpns.Find("N1")!.Qty));
            Assert.Equal("MISSING", db.Lpns.Find("OLD1")!.Status);
            Assert.Equal(("PICKED", "FG.1"), (db.Lpns.Find("PK1")!.Status, db.Lpns.Find("PK1")!.PartNo));
        }
        // blanket + open qty / free stock, sub-inventory rule
        var b = await J(await Send(HttpMethod.Post, "/api/v1/blankets", new { plant_code = "AAC", customer_code = "5501", part_no = "FG.1", blanket_no = "BO-9", po_number = "PO-9", schedule_qty = 100 }, hht: false));
        var bl = await J(await Send(HttpMethod.Get, "/api/v1/blankets", hht: false));
        Assert.Equal((100, 40), (bl[0].GetProperty("open_qty").GetInt32(), bl[0].GetProperty("free_stock").GetInt32()));
        Assert.Equal("FG WH OE", (await J(await Send(HttpMethod.Post, "/api/v1/subinv-rules", new { plant_code = "AAC", ok_subinv = "FG WH OE", customer_code = "" }, hht: false))).GetProperty("ok_subinv").GetString());
        // reservations + release with PIN
        var rs = await J(await Send(HttpMethod.Get, "/api/v1/reservations", hht: false));
        Assert.Equal(("PL-9", 1, 1), (rs[0].GetProperty("picklist_no").GetString(), rs[0].GetProperty("reserved_lpn").GetInt32(), rs[0].GetProperty("picked_lpn").GetInt32()));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/lpns/R1/release", new { supervisor_pin = "0000", reason = "x" }, hht: false)).StatusCode);
        Assert.Equal("AVAILABLE", (await J(await Send(HttpMethod.Post, "/api/v1/lpns/R1/release", new { supervisor_pin = "2468", reason = "list cancelled" }, hht: false))).GetProperty("status").GetString());
    }
    [Fact]
    public async Task Pick_list_release_reserve_cancel_and_yard_return()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.Plants.Add(new Plant { Code = "ASP", Name = "Pune" });
            db.WmsUploads.Add(new WmsUpload { BatchId = "W1", PlantCode = "AAC" });
            db.BlanketOrders.Add(new BlanketOrder { Id = 11, PlantCode = "AAC", CustomerCode = "5501", PartNo = "FG.5", BlanketNo = "BO-5", PoNumber = "PO-5", ScheduleQty = 50 });
            for (var i = 1; i <= 3; i++)
            {
                db.Lpns.Add(new Lpn { LpnNo = $"F{i}", PlantCode = "AAC", PartNo = "FG.5", Qty = 10, WmsSeenAt = DateTime.UtcNow.AddHours(-i) });   // F3 oldest
                db.Pallets.Add(new Pallet { PalletNo = $"AIS-AAC-RW-0005{i}-000005{i}", HomePlant = "AAC", Status = "AVAILABLE", LocationPlant = "AAC" });
            }
            db.Pallets.Add(new Pallet { PalletNo = "AIS-ASP-RW-00061-0000061", HomePlant = "ASP", Status = "HELD", LocationPlant = "AAC", Zone = "YARD" });
            db.SaveChanges();
        }
        Assert.Contains("only 50 open", (await J(await Send(HttpMethod.Post, "/api/v1/picklists", new { qty = 1, blanket_id = 11, part_qty = 60 }, hht: false))).GetProperty("detail").GetString());
        Assert.Contains("Only 30 of part FG.5 free", (await J(await Send(HttpMethod.Post, "/api/v1/picklists", new { qty = 1, blanket_id = 11, part_qty = 40 }, hht: false))).GetProperty("detail").GetString());
        var k = await J(await Send(HttpMethod.Post, "/api/v1/picklists", new { qty = 2, blanket_id = 11, part_qty = 15 }, hht: false));
        var no = k.GetProperty("picklist_no").GetString()!;
        Assert.Equal(new[] { "F3", "F2" }, k.GetProperty("reserved_lpns").EnumerateArray().Select(x => x.GetString()).ToArray());    // first in, first out
        Assert.Equal(35, (await J(await Send(HttpMethod.Get, "/api/v1/blankets", hht: false)))[0].GetProperty("open_qty").GetInt32());
        Assert.Contains("below scanned", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/reduce-qty", new { qty = 0, reason = "x", supervisor_pin = "2468" }, hht: false))).GetProperty("detail").GetString());
        Assert.Equal(1, (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/reduce-qty", new { qty = 1, reason = "truck small", supervisor_pin = "2468" }, hht: false))).GetProperty("qty").GetInt32());
        Assert.Equal("CANCELLED", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{no}/cancel", hht: false))).GetProperty("status").GetString());
        using (var s = app.Services.CreateScope())
            Assert.Equal(3, s.ServiceProvider.GetRequiredService<AppDb>().Lpns.Count(l => l.PartNo == "FG.5" && l.Status == "AVAILABLE" && l.ReservedFor == null));
        // empty pallets back to their owner plant, loaded at the Pallet Yard
        var opts = await J(await Send(HttpMethod.Get, "/api/v1/picklists/yard-return/options"));
        Assert.Equal(("ASP", 1), (opts[0].GetProperty("plant").GetString(), opts[0].GetProperty("pallets").GetInt32()));
        var rt = (await J(await Send(HttpMethod.Post, "/api/v1/picklists/yard-return", new { to_plant = "ASP", vehicle_no = "tn 05 x 1" }))).GetProperty("picklist_no").GetString()!;
        Assert.Contains("at least one", (await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{rt}/confirm"))).GetProperty("detail").GetString());
        var ev = await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("y1", "PALLET_SCAN_DOCK", new { picklist_no = rt, scanned = "AIS-ASP-RW-00061-0000061" }) } }));
        Assert.Equal($"AIS-ASP-RW-00061-0000061 EMPTY -> ASP", ev.GetProperty("results")[0].GetProperty("result").GetString());
        var cf = await J(await Send(HttpMethod.Post, $"/api/v1/picklists/{rt}/confirm"));
        Assert.Equal(("CHALLANED", 1), (cf.GetProperty("status").GetString(), cf.GetProperty("qty").GetInt32()));
        Assert.StartsWith("ORC-RT-AAC-", cf.GetProperty("challan_no").GetString());
        Assert.Equal(2, (await J(await Send(HttpMethod.Get, "/api/v1/picklists", hht: false))).GetArrayLength());
    }
    [Fact]
    public async Task Reports_dashboard_and_exports()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var c = db.Customers.Single(x => x.Code == "5501"); c.HoldingLimitDays = 20;
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00071-0000071", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-45), ChallanRef = "AAC/00001" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00072-0000072", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-5) });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00073-0000073", HomePlant = "AAC", Status = "AVAILABLE", LocationPlant = "AAC", Zone = "FGWH", LoadState = "LOADED" });
            db.PalletHistory.Add(new PalletHistory { PalletNo = "AIS-AAC-RW-00072-0000072", EventType = "GATE_OUT", FromStatus = "ALLOCATED", ToStatus = "AT_CUSTOMER", PlantCode = "AAC", Ts = DateTime.UtcNow.AddDays(-5) });
            db.ScanMisses.Add(new ScanMiss { PlantCode = "AAC", DetectedAt = "YARD", MissedPoint = "RETURN_SLIP", Action = "ALERT", ResponsibleRole = "SEC_IN" });
            db.SaveChanges();
        }
        var od = await J(await Send(HttpMethod.Get, "/api/v1/reports/overdue", hht: false));
        Assert.Equal((1, 45, 20), (od.GetArrayLength(), od[0].GetProperty("days").GetInt32(), od[0].GetProperty("limit").GetInt32()));
        var h = await J(await Send(HttpMethod.Get, "/api/v1/reports/customer-holding", hht: false));
        Assert.Equal((2, 1, 1, true), (h[0].GetProperty("qty").GetInt32(), h[0].GetProperty("b0_30").GetInt32(), h[0].GetProperty("b31_60").GetInt32(), h[0].GetProperty("overdue").GetBoolean()));
        var d = await J(await Send(HttpMethod.Get, "/api/v1/dashboard", hht: false));
        Assert.Equal((2, 1, 1), (d.GetProperty("kpis").GetProperty("at_customer").GetInt32(), d.GetProperty("kpis").GetProperty("overdue").GetInt32(), d.GetProperty("kpis").GetProperty("open_misses").GetInt32()));
        Assert.Equal(1, d.GetProperty("trend").EnumerateArray().Sum(x => x.GetProperty("dispatched").GetInt32()));
        var pp = await J(await Send(HttpMethod.Get, "/api/v1/reports/plant-position", hht: false));
        Assert.Equal((2, 1), (pp.GetProperty("summary").GetProperty("at_customers").GetInt32(), pp.GetProperty("summary").GetProperty("at_home").GetInt32()));
        Assert.Equal(1, (await J(await Send(HttpMethod.Get, "/api/v1/reports/live", hht: false))).GetArrayLength());
        foreach (var name in new[] { "pallets", "customer-holding", "overdue", "plant-position", "missed-scans", "picklists", "return-slips", "lpn-stock", "movements", "dashboard-holding" })
        {
            var x = await Send(HttpMethod.Get, $"/api/v1/reports/export/{name}.xlsx", hht: false);
            Assert.Equal(HttpStatusCode.OK, x.StatusCode);
            var b = await x.Content.ReadAsByteArrayAsync(); Assert.Equal((byte)'P', b[0]);       // xlsx = zip
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/v1/reports/export/nope.xlsx", hht: false)).StatusCode);
        var page = await (await Send(HttpMethod.Get, "/api/v1/reports/daily-exceptions", hht: false)).Content.ReadAsStringAsync();
        Assert.Contains("Daily Exception Report", page); Assert.Contains("AIS-AAC-RW-00071-0000071", page);
    }
    [Fact]
    public async Task Reminder_mails_dry_run()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var c = db.Customers.Single(x => x.Code == "5501"); (c.HoldingLimitDays, c.EmailTo, c.EscalationDays) = (20, "stores@kia.example; bad-address", 10);
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00081-0000081", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-40) });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00082-0000082", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-2) });
            db.SaveChanges();
        }
        var pv = await J(await Send(HttpMethod.Get, "/api/v1/reminders", hht: false));
        Assert.False(pv.GetProperty("smtp").GetProperty("configured").GetBoolean());
        var it = pv.GetProperty("items")[0];
        Assert.Equal(("ESCALATION", 1, 2, 1), (it.GetProperty("kind").GetString(), it.GetProperty("overdue").GetInt32(), it.GetProperty("total").GetInt32(), it.GetProperty("to").GetArrayLength()));
        var html = await (await Send(HttpMethod.Get, "/api/v1/reminders/preview/AAC/5501", hht: false)).Content.ReadAsStringAsync();
        Assert.Contains("AIS-AAC-RW-00081-0000081", html); Assert.Contains("escalation", html);
        var run = await J(await Send(HttpMethod.Post, "/api/v1/reminders/run", hht: false));
        Assert.Equal((1, true), (run.GetProperty("dry").GetInt32(), run.GetProperty("dry_run").GetBoolean()));
        var lg = await J(await Send(HttpMethod.Get, "/api/v1/reminders/log", hht: false));
        Assert.Equal("DRY", lg[0].GetProperty("status").GetString());
        var body = await (await Send(HttpMethod.Get, $"/api/v1/reminders/log/{lg[0].GetProperty("id").GetInt32()}", hht: false)).Content.ReadAsStringAsync();
        Assert.Contains("Dear Kia", body);
    }
    async Task<JsonElement> UploadCsv(string url, string csv)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(csv)), "file", "m.csv" } };
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        req.Headers.Authorization = new("Bearer", tok);
        return await J(await c.SendAsync(req));
    }

    [Fact]
    public async Task Master_excel_and_table_downloads()
    {
        await Admin();
        foreach (var k in new[] { "plants", "customers", "transporters", "pallet-types", "pallets" })
        {
            var t = await Send(HttpMethod.Get, $"/api/v1/masters/{k}/template.xlsx", hht: false);
            Assert.Equal(HttpStatusCode.OK, t.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/v1/masters/{k}/data.xlsx", hht: false)).StatusCode);
        }
        var up = await UploadCsv("/api/v1/masters/pallet-types/upload",
            "Code *,Description,HSN,Value per Pallet (Rs),Weight (kg),Active (Y/N)\r\nSAMPLE-F,x,,,,Y\r\nrw,Steel rack,7326,8500,140,Y\r\nBX,Box,7326,abc,,Y\r\n");
        Assert.Equal((1, 0, 1), (up.GetProperty("inserted").GetInt32(), up.GetProperty("updated").GetInt32(), up.GetProperty("skipped").GetInt32()));
        Assert.Contains("row 4: Value per Pallet (Rs): 'abc' is not a number", up.GetProperty("errors")[0].GetString());
        var up2 = await UploadCsv("/api/v1/masters/pallets/upload", "Pallet No (QR id),Home Plant,Pallet Type,Purchase Date (dd-mmm-yy)\r\nAIS-AAC-RW-00091-0000091,aac,RW,05-Oct-26\r\nAIS-XXX-RW-1,XXX,RW,\r\n");
        Assert.Equal(1, up2.GetProperty("inserted").GetInt32());
        Assert.Contains("plant XXX not in the Plant master", up2.GetProperty("errors")[0].GetString());
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var pt = db.PalletTypes.Find("RW")!; Assert.Equal((8500.0, "Steel rack"), (pt.Value!.Value, pt.Description));
            var pa = db.Pallets.Find("AIS-AAC-RW-00091-0000091")!; Assert.Equal(("AAC", "AVAILABLE", new DateTime(2026, 10, 5)), (pa.HomePlant, pa.Status, pa.PurchaseDate!.Value));
        }
        Assert.Contains("set INACTIVE", (await J(await Send(HttpMethod.Delete, "/api/v1/masters/pallet-types/RW", hht: false))).GetProperty("message").GetString());
        Assert.Equal("deleted", (await J(await Send(HttpMethod.Delete, "/api/v1/masters/pallets/AIS-AAC-RW-00091-0000091", hht: false))).GetProperty("result").GetString());
        var tbl = new { title = "Pallets on hand", columns = new[] { "Pallet", "Qty", "Date", "Code" }, rows = new object?[][] { ["P1", 3, "2026-12-01T10:30:00", "007"], ["P2", null, "2026-11-30", "A1"] } };
        var x = await Send(HttpMethod.Post, "/api/v1/export/xlsx", tbl, hht: false);
        Assert.Equal(HttpStatusCode.OK, x.StatusCode);
        var pdf = await (await Send(HttpMethod.Post, "/api/v1/export/pdf", tbl, hht: false)).Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Directory.CreateDirectory("pdf-out"); File.WriteAllBytes("pdf-out/table_export_sample.pdf", pdf);
    }
    async Task<JsonElement> Ext(HttpMethod m, string url, string key, object? body = null, string? staff = null)
    {
        var r = new HttpRequestMessage(m, url); r.Headers.Add("X-API-Key", key);
        if (staff != null) r.Headers.Add("X-Staff-Token", staff);
        if (body != null) r.Content = JsonContent.Create(body);
        var res = await c.SendAsync(r); var txt = await res.Content.ReadAsStringAsync();
        return JsonDocument.Parse(txt.Length > 0 && (txt[0] == '{' || txt[0] == '[') ? txt : "{\"status\":" + (int)res.StatusCode + "}").RootElement;
    }

    [Fact]
    public async Task Customer_api_key_hht_staff_and_option_a_slip()
    {
        await Admin();
        int cid;
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            cid = db.Customers.Single(x => x.Code == "5501").Id;
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00095-0000095", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", DispatchDate = DateTime.UtcNow.AddDays(-3) });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00096-0000096", HomePlant = "AAC", Status = "AVAILABLE", LocationPlant = "AAC" });
            db.SaveChanges();
        }
        Assert.True((await J(await c.GetAsync("/api/ext/v1/ping"))).GetProperty("ok").GetBoolean());
        var key = (await J(await Send(HttpMethod.Post, "/api/v1/customers/AAC/5501/api-key", hht: false))).GetProperty("api_key").GetString()!;
        Assert.Equal("Invalid API key", (await Ext(HttpMethod.Get, "/api/ext/v1/holding", "ais_wrongwrongwrong")).GetProperty("detail").GetString());
        var h = await Ext(HttpMethod.Get, "/api/ext/v1/holding", key);
        Assert.Equal(1, h.GetProperty("count").GetInt32());
        var v = await Ext(HttpMethod.Post, "/api/ext/v1/validate", key, new { tags = new[] { "AIS-AAC-RW-00095-0000095", "AIS-AAC-RW-00096-0000096", "ZZZ" } });
        Assert.Equal(1, v.GetProperty("ok_count").GetInt32());
        // system key: Option A slip at once
        var sl = await Ext(HttpMethod.Post, "/api/ext/v1/return-slip", key, new { pallets = new[] { "AIS-AAC-RW-00095-0000095" }, vehicle_no = "tn 01 ab 1", client_ref = "K-77" });
        var no = sl.GetProperty("slip_no").GetString()!;
        Assert.Equal(("OPEN", 1), (sl.GetProperty("status").GetString(), sl.GetProperty("declared_qty").GetInt32()));
        Assert.True((await Ext(HttpMethod.Post, "/api/ext/v1/return-slip", key, new { pallets = new[] { "x" }, vehicle_no = "TN01AB1", client_ref = "K-77" })).GetProperty("duplicate").GetBoolean());
        var lbl = await c.GetAsync(sl.GetProperty("label_url").GetString());
        Assert.Contains("PALLET RETURN SLIP", await lbl.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync($"/api/ext/v1/return-slip/{no}/label?t=bad")).StatusCode);
        // AIS IN gate accepts the signed QR of that slip
        var gi = await J(await Send(HttpMethod.Post, $"/api/v1/slips/{no}/gate-in", new { qr = sl.GetProperty("qr_payload").GetString(), vehicle_no = "TN01AB1" }));
        Assert.Equal("IN_GATE", gi.GetProperty("status").GetString());
        // customer HHT: pairing QR, staff sign-in required for a slip
        var pair = await J(await Send(HttpMethod.Post, $"/api/v1/customers/{cid}/devices", new { label = "Kia stores HHT" }, hht: false));
        var pj = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(pair.GetProperty("pairing").GetString()!["AISCUST1|".Length..].Replace('-', '+').Replace('_', '/').PadRight(((pair.GetProperty("pairing").GetString()!.Length - 9 + 3) / 4) * 4, '=')));
        var dkey = JsonDocument.Parse(pj).RootElement.GetProperty("k").GetString()!;
        Assert.Contains("STAFF_SIGNIN", (await Ext(HttpMethod.Post, "/api/ext/v1/return-slip", dkey, new { pallets = new[] { "x" }, vehicle_no = "TN01" })).GetProperty("detail").GetString());
        Assert.Equal("Kia stores HHT", (await Ext(HttpMethod.Get, "/api/ext/v1/me", dkey)).GetProperty("device").GetString());
        await Send(HttpMethod.Post, $"/api/v1/customers/{cid}/devices/{pair.GetProperty("id").GetInt32()}", hht: false);
        var rv = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/customers/{cid}/devices/{pair.GetProperty("id").GetInt32()}"); rv.Headers.Authorization = new("Bearer", tok);
        await c.SendAsync(rv);
        Assert.Contains("not paired", (await Ext(HttpMethod.Get, "/api/ext/v1/me", dkey)).GetProperty("detail").GetString());
    }
    [Fact]
    public async Task Offline_slip_opened_at_the_gate_and_activity_log()
    {
        await Admin();
        int did;
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var cust = db.Customers.Single(x => x.Code == "5501");
            var d = new CustomerDevice { CustomerId = cust.Id, Label = "Kia HHT", KeyPrefix = "aisd_xxx", KeyHash = "x" }; db.CustomerDevices.Add(d);
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00097-0000097", HomePlant = "AAC", PalletType = "RW", Status = "AT_CUSTOMER", CustomerCode = "5501" });
            db.SaveChanges(); did = d.Id;
        }
        string Hmac(string key, string body) => Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(body)));
        var signKey = Hmac(Secret, $"DEVSIGN|{did}").ToLowerInvariant()[..32];
        var body = $"AIS1|RO|RO-AAC-{did}-0001|AAC|5501|TN01AB1|1|2612020600|{did}|RW-00097";
        Assert.Contains("check code invalid", (await J(await Send(HttpMethod.Post, $"/api/v1/slips/{Uri.EscapeDataString(body + "|0000000000")}/gate-in"))).GetProperty("detail").GetString());
        var qr = body + "|" + Hmac(signKey, body)[..10];
        var r = await J(await Send(HttpMethod.Post, "/api/v1/slips/x/gate-in", new { qr }));
        Assert.Equal(("IN_GATE", $"RO-AAC-{did}-0001"), (r.GetProperty("status").GetString(), r.GetProperty("slip_no").GetString()));
        using (var s = app.Services.CreateScope())
            Assert.Equal("IN_RETURN", s.ServiceProvider.GetRequiredService<AppDb>().Pallets.Find("AIS-AAC-RW-00097-0000097")!.Status);
        // activity log: the gate-in calls above are recorded, the refused one with its reason
        await Send(HttpMethod.Post, "/api/v1/activity/device", new { device_id = "GATE-01", items = new[] { new { ts = DateTime.UtcNow, action = "PRINT_SLIP", @ref = "X1" } } });
        var a = await J(await Send(HttpMethod.Get, "/api/v1/activity?action=GATE_IN", hht: false));
        Assert.Equal(2, a.GetProperty("total").GetInt32());
        Assert.Contains(a.GetProperty("items").EnumerateArray(), x => x.GetProperty("status").GetInt32() == 400 && x.GetProperty("result").GetString()!.Contains("check code"));
        var sm = await J(await Send(HttpMethod.Get, "/api/v1/activity/summary", hht: false));
        Assert.True(sm.GetProperty("errors").GetInt32() >= 1);
        Assert.Contains("PRINT_SLIP", (await J(await Send(HttpMethod.Get, "/api/v1/activity/actions", hht: false))).EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/v1/activity/export.xlsx", hht: false)).StatusCode);
        var login = await J(await Send(HttpMethod.Get, "/api/v1/activity?action=LOGIN", hht: false));
        Assert.DoesNotContain("Admin@123", login.GetRawText());          // passwords never stored
    }
    [Fact]
    public async Task Customer_document_read_and_photo()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            var i = 0;
            foreach (var (t, n) in new[] { ("F", 5001), ("F", 5002), ("NF", 5003), ("RW", 5004), ("F", 15005) })
                db.Pallets.Add(new Pallet { PalletNo = $"AIS-AAC-{t}-{n:D5}-009{i++:D4}", HomePlant = "AAC", Status = "AT_CUSTOMER", CustomerCode = "5501", LoadState = "EMPTY" });
            db.SaveChanges();
        }
        var text = "HYUNDAI MOTOR INDIA - RETURNABLE DC No 7781  Date 11-10-2026\nVehicle TN09AB4321\n1  F-5001\n2  F.5OO2\n3  NF 5003\n4  RW-5O04\n5  F 15006\n6  X-99881\nTotal 6 pallets";
        var m = await J(await Send(HttpMethod.Post, "/api/v1/slips/doc-match", new { customer_code = "5501", text }));
        var mt = m.GetProperty("matched").EnumerateArray().Select(x => x.GetProperty("ref").GetString()).ToHashSet();
        Assert.True(mt.SetEquals(["F-05001", "F-05002", "NF-05003", "RW-05004"]), string.Join(",", mt));
        Assert.Equal(("F-15005", "one digit differs"), (m.GetProperty("probable")[0].GetProperty("ref").GetString(), m.GetProperty("probable")[0].GetProperty("how").GetString()));
        Assert.Contains("X-99881", string.Join(" ", m.GetProperty("unread").EnumerateArray().Select(x => x.GetString())));
        Assert.Equal(6, m.GetProperty("stated_total").GetInt32());
        var form = new MultipartFormDataContent { { new StringContent("5501"), "customer_code" }, { new StringContent(text), "device_text" }, { new ByteArrayContent([0xff, 0xd8, 0x78]), "file", "p.jpg" } };
        var rq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/slips/doc-read") { Content = form };
        rq.Headers.Authorization = new("Bearer", tok); rq.Headers.Add("x-plant", "AAC"); rq.Headers.Add("x-device", "HHT"); rq.Headers.Add("x-device-id", "GATE-01");
        var rd = await J(await c.SendAsync(rq));
        Assert.Equal((6, 4, false), (rd.GetProperty("stated_total").GetInt32(), rd.GetProperty("matched").GetArrayLength(), rd.GetProperty("ai").GetBoolean()));
        var t2 = await J(await Send(HttpMethod.Post, "/api/v1/slips/doc-match", new { customer_code = "5501", text = "Returnable DC 7790\nF - 2\nRW : 1 NOS\n" }));
        Assert.Equal(("types", 3, 0), (t2.GetProperty("doc_kind").GetString(), t2.GetProperty("stated_total").GetInt32(), t2.GetProperty("unread").GetArrayLength()));
        var t3 = await J(await Send(HttpMethod.Post, "/api/v1/slips/doc-match", new { customer_code = "5501", text = "Empty pallets returned\nNo of pallets - 5\nDC 7791" }));
        Assert.Equal(("total", 5), (t3.GetProperty("doc_kind").GetString(), t3.GetProperty("stated_total").GetInt32()));
        // Option B slip with the text read on the HHT offline: matched on the server; photo kept and viewable
        var sl = await J(await Send(HttpMethod.Post, "/api/v1/slips", new { customer_code = "5501", mode = "B2", declared_qty = 6, doc_photo_count = 1, vehicle_no = "TN09AB4321", doc_text = text }));
        var no = sl.GetProperty("slip_no").GetString()!;
        Assert.Equal((6, 6), (sl.GetProperty("doc_read_qty").GetInt32(), sl.GetProperty("doc_total").GetInt32()));
        var pf = new MultipartFormDataContent { { new ByteArrayContent([0xff, 0xd8, 0xff, 0x20]), "file", "doc.jpg" } };
        var pr = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/slips/{no}/doc-photo") { Content = pf };
        pr.Headers.Authorization = new("Bearer", tok); pr.Headers.Add("x-plant", "AAC"); pr.Headers.Add("x-device", "HHT"); pr.Headers.Add("x-device-id", "GATE-01");
        Assert.Equal(1, (await J(await c.SendAsync(pr))).GetProperty("photos").GetInt32());
        var ph = await Send(HttpMethod.Get, $"/api/v1/slips/{no}/doc-photo/1", hht: false);
        Assert.Equal(0xff, (await ph.Content.ReadAsByteArrayAsync())[0]);
        var d = await J(await Send(HttpMethod.Get, $"/api/v1/slips/{no}", hht: false));
        Assert.Equal(5, d.GetProperty("doc").GetProperty("on_doc_not_received").GetArrayLength());
    }
    [Fact]
    public async Task Hht_pull_monitor_pin_and_setup()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00101-0000101", HomePlant = "AAC", Status = "AVAILABLE", LocationPlant = "AAC" });
            db.Lpns.Add(new Lpn { LpnNo = "PL1", PlantCode = "AAC", PartNo = "FG.1", Qty = 4 });
            db.Transporters.Add(new Transporter { Code = "ARC", Name = "ARC", PlantCodes = "AAC", Vehicles = "TN87D2115" });
            db.SaveChanges();
        }
        var r = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sync/pull"); r.Headers.Authorization = new("Bearer", tok); r.Headers.Add("x-plant", "AAC"); r.Headers.Add("x-app-version", "0.1.0");
        Assert.Equal((HttpStatusCode)426, (await c.SendAsync(r)).StatusCode);
        r = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sync/pull"); r.Headers.Authorization = new("Bearer", tok); r.Headers.Add("x-plant", "AAC"); r.Headers.Add("x-app-version", "9.9.9");
        var pull = await J(await c.SendAsync(r));
        Assert.True(pull.GetProperty("full").GetBoolean());
        Assert.Equal((1, 1, "TN87D2115"), (pull.GetProperty("pallets").GetArrayLength(), pull.GetProperty("lpns").GetArrayLength(), pull.GetProperty("vehicles")[0].GetString()));
        Assert.Equal("AAC", pull.GetProperty("plant").GetProperty("code").GetString());
        await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("hb1", "HEARTBEAT", new { pending = 3 }) } });
        var mon = await J(await Send(HttpMethod.Get, "/api/v1/sync/monitor", hht: false));
        Assert.Equal(3, mon.GetProperty("devices")[0].GetProperty("pending").GetInt32());
        Assert.True((await J(await Send(HttpMethod.Post, "/api/v1/sync/devices/YARD-01/block", hht: false))).GetProperty("blocked").GetBoolean());
        Assert.Contains("blocked", (await J(await Send(HttpMethod.Post, "/api/v1/sync/push", new { events = new[] { Ev("hb2", "HEARTBEAT", new { pending = 0 }) } }))).GetProperty("results")[0].GetProperty("result").GetString());
        Assert.Contains("too simple", (await J(await Send(HttpMethod.Post, "/api/v1/auth/set-pin", new { pin = "123456" }, hht: false))).GetProperty("detail").GetString());
        Assert.True((await J(await Send(HttpMethod.Post, "/api/v1/auth/set-pin", new { pin = "739152" }, hht: false))).GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await J(await c.GetAsync("/api/v1/app/latest"))).GetProperty("version").ValueKind);
        Assert.Contains("Scan server QR", await (await c.GetAsync("/hht-setup")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsync("/api/v1/jobs/retry", null)).StatusCode);      // test client = the server PC itself
    }
    [Fact]
    public async Task Challan_approve_gcs_open_zones_and_print_links()
    {
        await Admin();
        using (var s = app.Services.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDb>();
            db.PickLists.Add(new PickList { PicklistNo = "PO-1", PlantCode = "AAC", CustomerCode = "5501", DispatchType = "PALLET_ONLY", Qty = 1, Status = "READY", SoNumber = "SO1" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00111-0000111", HomePlant = "AAC", Status = "ALLOCATED", PicklistNo = "PO-1", LocationPlant = "AAC", Zone = "DISPATCH" });
            db.PickListLines.Add(new PickListLine { PicklistNo = "PO-1", PalletNo = "AIS-AAC-RW-00111-0000111" });
            db.Pallets.Add(new Pallet { PalletNo = "AIS-AAC-RW-00112-0000112", HomePlant = "AAC", Status = "AVAILABLE", LocationPlant = "AAC", Zone = "YARD" });
            db.SaveChanges();
        }
        Assert.Contains("challan required first", (await J(await Send(HttpMethod.Post, "/api/v1/picklists/PO-1/approve", new { vehicle_no = "TN1" }, hht: false))).GetProperty("detail").GetString());
        var ch = await J(await Send(HttpMethod.Post, "/api/v1/picklists/PO-1/challan", hht: false));
        Assert.Equal(("CHALLANED", "APP"), (ch.GetProperty("status").GetString(), ch.GetProperty("source").GetString()));
        Assert.Contains("must be READY", (await J(await Send(HttpMethod.Post, "/api/v1/picklists/PO-1/challan", hht: false))).GetProperty("detail").GetString());
        var ap = await J(await Send(HttpMethod.Post, "/api/v1/picklists/PO-1/approve", new { vehicle_no = "tn 01 x 9" }, hht: false));
        Assert.Equal(("APPROVED", "TN01X9"), (ap.GetProperty("status").GetString(), ap.GetProperty("vehicle_no").GetString()));
        Assert.StartsWith("GCS-O-AAC-", ap.GetProperty("gcs_no").GetString());
        // GCS opened by hand at the vehicle (file not in the inbox yet)
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/v1/picklists/gcs-open", new { gcs_no = "G777" })).StatusCode);
        var go = await J(await Send(HttpMethod.Post, "/api/v1/picklists/gcs-open", new { gcs_no = "g777", vehicle_no = "TN02Y1", customer_code = "5501" }));
        Assert.Equal(("G777", 0), (go.GetProperty("gcs_no").GetString(), go.GetProperty("scanned").GetInt32()));
        // web move + zone view
        var mv = await J(await Send(HttpMethod.Post, "/api/v1/moves", new { scanned = new[] { "AIS-AAC-RW-00112-0000112", "NOPE" }, to_zone = "PRODUCTION" }));
        Assert.Equal((true, false), (mv[0].GetProperty("ok").GetBoolean(), mv[1].GetProperty("ok").GetBoolean()));
        var zv = await J(await Send(HttpMethod.Get, "/api/v1/zones", hht: false));
        Assert.Equal(1, zv.GetProperty("zones").GetProperty("PRODUCTION").GetProperty("EMPTY").GetInt32());
        // print links with the 2-minute ticket
        var t = (await J(await Send(HttpMethod.Post, "/api/v1/auth/ticket", hht: false))).GetProperty("ticket").GetString();
        var pdf = await (await c.GetAsync($"/print/challan/PO-1?tok={t}")).Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync($"/print/challan/PO-1?tok={tok}")).StatusCode);     // a session token is not a ticket
    }
}
