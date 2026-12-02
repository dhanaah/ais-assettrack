namespace AssetTrack.Api.Data;

/// <summary>Sample pallets for the CI screenshots only (setting AssetTrack:DemoData=1 on an empty database). Never set on a real server.
/// Developed by RYZ Systems</summary>
public static class DemoData
{
    public static async Task Run(AppDb db)
    {
        if (db.Plants.Any()) return;
        db.Plants.Add(new Plant { Code = "AAC", Name = "AAC Chennai", Active = true, HoldingDaysDefault = 30 });
        db.Customers.Add(new Customer { Code = "RNAIPL", Name = "Renault Nissan Oragadam", PlantCode = "AAC", HoldingLimitDays = 15 });
        db.Customers.Add(new Customer { Code = "HMIL", Name = "Hyundai Sriperumbudur", PlantCode = "AAC", HoldingLimitDays = 20 });
        var now = DateTime.UtcNow; var r = new Random(7);
        for (var i = 1; i <= 60; i++)
        {
            var no = i == 1 ? "SCREEN-DEMO-1" : $"AIS-AAC-RW-{4200 + i:D7}";
            var st = i % 5 == 0 ? "AVAILABLE" : i % 7 == 0 ? "DAMAGED" : i % 3 == 0 ? "IN_TRANSIT" : "AT_CUSTOMER";
            if (i == 1) st = "AT_CUSTOMER";
            var cust = st == "AT_CUSTOMER" ? (i % 2 == 0 ? "HMIL" : "RNAIPL") : null;
            var disp = cust != null ? now.AddDays(-(i == 1 ? 12 : r.Next(1, 40))) : (DateTime?)null;
            db.Pallets.Add(new Pallet { PalletNo = no, HomePlant = "AAC", PalletType = "RW", Status = st, LocationPlant = cust == null ? "AAC" : null, CustomerCode = cust,
                DispatchDate = disp, ChallanRef = cust != null ? $"CH-AAC-2627-0{8800 + i}" : null, CurrentTag = $"T{100400 + i}", LoadState = cust != null ? "LOADED" : "EMPTY", Zone = "YARD" });
        }
        void H(int daysAgo, int hour, string ev, string? from, string? to, string? cust, string? refDoc, string user) =>
            db.PalletHistory.Add(new PalletHistory { PalletNo = "SCREEN-DEMO-1", Ts = now.Date.AddDays(-daysAgo).AddHours(hour), EventType = ev, FromStatus = from, ToStatus = to,
                PlantCode = "AAC", CustomerCode = cust, RefDoc = refDoc, UserId = user, DeviceId = "HHT-07" });
        H(15, 8, "ZONE_MOVE", "AVAILABLE", "AVAILABLE", null, "Yard → Production", "yard.aac");
        H(13, 22, "ZONE_MOVE", "AVAILABLE", "AVAILABLE", null, "FGWH → Main Dispatch", "fgwh.night");
        H(12, 6, "LOADED", "AVAILABLE", "ALLOCATED", null, "GCS FGCHN2627/12720", "load.aac");
        H(12, 7, "GATE_OUT", "ALLOCATED", "AT_CUSTOMER", "RNAIPL", "CH-AAC-2627-08801", "sec.out1");
        H(12, 10, "CUST_RECEIVED", "AT_CUSTOMER", "AT_CUSTOMER", "RNAIPL", "RS-AAC-000419", "rnaipl.staff");
        for (var d = 0; d < 56; d++)
            for (var k = 0; k < r.Next(2, 9); k++)
                db.PalletHistory.Add(new PalletHistory { PalletNo = $"AIS-AAC-RW-{4202 + r.Next(58):D7}", Ts = now.AddDays(-d).AddMinutes(-r.Next(600)), EventType = k % 2 == 0 ? "GATE_OUT" : "RETURN_RECEIVED",
                    FromStatus = k % 2 == 0 ? "ALLOCATED" : "IN_RETURN", ToStatus = k % 2 == 0 ? "AT_CUSTOMER" : "AVAILABLE", PlantCode = "AAC", CustomerCode = k % 3 == 0 ? "HMIL" : "RNAIPL", UserId = "sec.out1" });
        db.Plants.Add(new Plant { Code = "ASP", Name = "ASP Pune", Active = true, HoldingDaysDefault = 30 });
        string[] veh = ["TN87E3739", "TN09BK4410", "TN87F1098", "TN18AX2203"];
        for (var i = 0; i < 4; i++)
        {
            var no = $"PL-AAC-{12905 - i}";
            db.PickLists.Add(new PickList { PicklistNo = no, PlantCode = "AAC", CustomerCode = i == 1 ? "RNAIPL" : "HMIL", CustomerName = i == 1 ? "Renault Nissan Oragadam" : "Hyundai Sriperumbudur",
                GcsNo = $"FGCHN2627/{12905 - i}", VehicleNo = veh[i], Qty = 18 + 2 * i, Status = i == 1 ? "READY" : "GCS_INBOX", Source = "GCS", CreatedAt = now.AddMinutes(-40 * (i + 1)) });
            for (var c = 0; c < 6; c++)
                db.GcsLpns.Add(new GcsLpn { PicklistNo = no, LpnNo = $"P1026{6600000 + 100 * i + c}", PalletRef = $"RW-{810 + c}", InvoiceNo = $"INV{2600 + i}" });
        }
        // parts dispatch waiting for PDI, LPN stock, a return slip with exceptions
        db.PickLists.Add(new PickList { PicklistNo = "PL-AAC-30017", PlantCode = "AAC", CustomerCode = "HMIL", PartNo = "FG.4410-W", PartQty = 240, Qty = 4, Status = "PDI_PENDING", DispatchType = "CUSTOMER", PoNumber = "PO-77120", Source = "BENCH", ExtRef = "D-8812", CreatedAt = now.AddHours(-3) });
        for (var i = 0; i < 12; i++)
        {
            var st = i < 4 ? "PICKED" : i < 6 ? "RESERVED" : "AVAILABLE";
            db.Lpns.Add(new Lpn { LpnNo = $"L26{70100 + i}", PlantCode = "AAC", PartNo = i % 3 == 0 ? "FG.4410-W" : "FG.5120-B", Qty = 60, Subinventory = "FG WH OE", Locator = $"R{i % 4 + 1}.{i % 3 + 1}", PalletNo = $"AIS-AAC-RW-{4210 + i:D7}",
                Status = st, ReservedFor = st != "AVAILABLE" ? "PL-AAC-30017" : null, ReservedAt = st != "AVAILABLE" ? now.AddHours(-3) : null, PicklistNo = st == "PICKED" ? "PL-AAC-30017" : null, WmsSeenAt = now.AddHours(-2), WmsMissing = i == 5 });
            if (i < 4) db.PickListLpns.Add(new PickListLpn { PicklistNo = "PL-AAC-30017", LpnNo = $"L26{70100 + i}", PalletNo = $"AIS-AAC-RW-{4210 + i:D7}", PartNo = "FG.4410-W", Qty = 60, PdiResult = i < 2 ? "OK" : i == 2 ? "REJECT" : null, PdiRemarks = i == 2 ? "edge chip" : null, UserId = "fgwh.night" });
        }
        db.ReturnSlips.Add(new ReturnSlip { SlipNo = "RS-AAC-000431", PlantCode = "AAC", CustomerCode = "RNAIPL", Mode = "B1", VehicleNo = "TN09BK4410", DeclaredQty = 6, Status = "RECEIVING", CreatedAt = now.AddHours(-5) });
        db.ReturnSlips.Add(new ReturnSlip { SlipNo = "RO-AAC-000107", PlantCode = "AAC", CustomerCode = "HMIL", Mode = "B2", VehicleNo = "TN87F1098", DeclaredQty = 12, Status = "CLOSED", CreatedAt = now.AddDays(-2), ClosedAt = now.AddDays(-2).AddHours(3) });
        for (var i = 0; i < 6; i++)
            db.ReturnSlipLines.Add(new ReturnSlipLine { SlipNo = "RS-AAC-000431", PalletNo = $"AIS-AAC-RW-{4230 + i:D7}", Declared = i != 5, Received = i != 4, Exception = i == 4 ? "SHORT" : i == 5 ? "NOT_DECLARED" : null });
        // zones, missed scans, gate register, blankets
        string[] zones = ["YARD", "PRODUCTION", "FGWH", "PACKING", "MAIN_DISPATCH"];
        foreach (var x in db.Pallets.Local.Where(x => x.Status == "AVAILABLE" || x.Status == "DAMAGED")) x.Zone = zones[Math.Abs(x.PalletNo.GetHashCode()) % zones.Length];
        db.ScanMisses.Add(new ScanMiss { Ts = now.AddHours(-2), PlantCode = "AAC", PalletNo = "AIS-AAC-RW-0004207", DetectedAt = "OUT_GATE", MissedPoint = "DOCK_SCAN", FoundStatus = "ALLOCATED", Action = "AUTO_CORRECTED", Message = "Pallet reached the OUT gate without the dock scan - dock scan recorded now", UserId = "sec.out1", ResponsibleRole = "FGWH" });
        db.ScanMisses.Add(new ScanMiss { Ts = now.AddHours(-6), PlantCode = "AAC", PalletNo = "AIS-AAC-RW-0004214", DetectedAt = "PRODUCTION", MissedPoint = "YARD_ISSUE", FoundStatus = "AVAILABLE", Action = "BLOCKED", Message = "Pallet not issued from the Pallet Yard", UserId = "prod.l2", ResponsibleRole = "YARD" });
        db.GateEntries.Add(new GateEntry { EntryNo = "GE-AAC-00512", PlantCode = "AAC", Kind = "SLIP_A", RefNo = "RS-AAC-000431", FromParty = "RNAIPL", VehicleNo = "TN09BK4410", Qty = 6, CreatedBy = "sec.in1", CreatedAt = now.AddHours(-5) });
        db.GateEntries.Add(new GateEntry { EntryNo = "GE-AAC-00511", PlantCode = "AAC", Kind = "CHALLAN", RefNo = "CH-ASP-2627-01120", FromParty = "ASP", VehicleNo = "MH12QT0981", Qty = 30, GcsInNo = "GIN2627/0883", CreatedBy = "sec.in1", CreatedAt = now.AddDays(-1) });
        db.BlanketOrders.Add(new BlanketOrder { PlantCode = "AAC", CustomerCode = "HMIL", PartNo = "FG.4410-W", CustomerPartNo = "86110-K2000", BlanketNo = "BL-26-0091", PoNumber = "PO-77120", ScheduleQty = 4800, ReleasedQty = 3120, ValidFrom = now.Date.AddMonths(-2), ValidTo = now.Date.AddMonths(4) });
        db.BlanketOrders.Add(new BlanketOrder { PlantCode = "AAC", CustomerCode = "RNAIPL", PartNo = "FG.5120-B", CustomerPartNo = "727000-5RA", BlanketNo = "BL-26-0102", PoNumber = "4500912", ScheduleQty = 2400, ReleasedQty = 2400, ValidFrom = now.Date.AddMonths(-1), ValidTo = now.Date.AddMonths(5) });
        void U(string id, string name, string? plant, string role, bool locked = false, string? cust = null) =>
            db.Users.Add(new User { UserId = id, FullName = name, PlantCode = plant, CustomerCode = cust, PasswordHash = AuthHash, MustChangePw = false, LastLogin = now.AddHours(-new Random(id.Length).Next(2, 60)),
                LockedUntil = locked ? now.AddMinutes(30) : null, Roles = [new UserRole { RoleCode = role }] });
        U("sec.out1", "Gate 2 Security", "AAC", "SEC_OUT");
        U("yard.aac", "Yard In-charge", "AAC", "YARD", locked: true);
        U("qa.aac", "QA / PDI Chennai", "AAC", "QA");
        U("log.asp", "Logistics Pune", "ASP", "LOG");
        await db.SaveChangesAsync();
    }

    static readonly string AuthHash = AssetTrack.Api.Security.AuthService.HashPw("Demo@2026x");
}
