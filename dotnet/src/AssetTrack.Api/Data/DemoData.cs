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
        await db.SaveChangesAsync();
    }
}
