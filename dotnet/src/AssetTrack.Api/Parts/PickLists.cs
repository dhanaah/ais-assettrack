using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using AssetTrack.Api.Integration;
using AssetTrack.Api.Pallets;
using AssetTrack.Api.Returns;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Parts;

public record PickListIn(int qty, string? customer_code = null, string dispatch_type = "CUSTOMER", int? blanket_id = null, int? part_qty = null,
    string? to_plant = null, string? pallet_type = null, string? transporter_code = null, string? picklist_no = null, string? remarks = null);
public record QtyIn(int qty, string reason, string supervisor_pin);
public record YardReturnIn(string to_plant, string? vehicle_no = null, string? transporter_code = null, string? remarks = null);

/// <summary>Pick list release, cancel, quantity cut, empty return at the Pallet Yard and Pick List Control (confirm) for
/// non-GCS lists - same rules as documents.py. Part dispatch: WMS stock fresh, blanket order controls PO + schedule, LPNs
/// reserved first-in first-out; the SO goes to EBS only after PDI. Developed by RYZ Systems</summary>
public class PickLists(AppDb db, AuthService auth, ServerOptions opt, Wms wms, Ebs ebs, Slips slips, GateOut gate,
    AssetTrack.Api.Documents.PlantPrinter printer)
{
    static readonly string[] PartTypes = ["CUSTOMER", "STOCK_TRANSFER"];

    public async Task<List<string>> Reserve(PickList k)
    {
        var need = k.PartQty ?? 0; var got = new List<Lpn>();
        foreach (var l in await db.Lpns.Where(l => l.PlantCode == k.PlantCode && l.PartNo == k.PartNo && l.Status == "AVAILABLE" && l.Qty > 0)
                     .OrderBy(l => l.WmsSeenAt).ThenBy(l => l.LpnNo).ToListAsync())
        {
            if (need <= 0) break;
            (l.Status, l.ReservedFor, l.ReservedAt) = ("RESERVED", k.PicklistNo, DateTime.UtcNow); got.Add(l); need -= l.Qty;
        }
        if (need > 0)
        {
            var avail = got.Sum(l => l.Qty);
            throw new ApiError(400, $"Only {avail} of part {k.PartNo} free in WMS stock (needed {k.PartQty})");
        }
        return got.Select(l => l.LpnNo).ToList();
    }

    public async Task<int> ReleaseReservations(string no, bool onlyUnpicked = true)
    {
        await db.SaveChangesAsync(); var n = 0;
        foreach (var l in await db.Lpns.Where(l => l.ReservedFor == no).ToListAsync())
            if (l.Status == "RESERVED" || !onlyUnpicked)
            {
                if (l.Status is "RESERVED" or "PICKED") l.Status = "AVAILABLE";
                (l.ReservedFor, l.ReservedAt) = (null, null);
                if (!onlyUnpicked) l.PicklistNo = null;
                n++;
            }
        return n;
    }

    public async Task<Dictionary<string, object?>> Create(PickListIn body, Principal p, HttpContext ctx)
    {
        if (p.Plant is null) throw new ApiError(400, "Plant user required");
        var dt = (body.dispatch_type ?? "CUSTOMER").ToUpperInvariant();
        if (opt.PicklistSource == "BENCH" && dt != "EMPTY_RETURN")
            throw new ApiError(400, "Dispatch pick lists are planned in the Dispatch Planning Bench and pulled automatically - AssetTrack only creates Empty Pallet Returns (HHT > Empty Pallet Return at the Yard)");
        if (body.qty <= 0) throw new ApiError(400, "Pallet qty must be > 0");
        if (body.picklist_no != null && await db.PickLists.FindAsync(body.picklist_no) != null) throw new ApiError(400, "Pick list number exists");
        if (dt == "EMPTY_RETURN")
        {
            p.Require("EMPTY_RETURN");
            var to = (body.to_plant ?? "").ToUpperInvariant();
            if (await db.Plants.FindAsync(to) is null || to == p.Plant) throw new ApiError(400, "Select the origin (home) plant of the pallets");
            var n = await db.Pallets.CountAsync(x => x.HomePlant == to && x.LocationPlant == p.Plant && (x.Status == "HELD" || x.Status == "IN_WIP"));
            if (n < body.qty) throw new ApiError(400, $"Only {n} pallets of {to} held here");
            var k = new PickList { PicklistNo = body.picklist_no ?? await slips.DocNumber(p.Plant, "RT"), PlantCode = p.Plant, CustomerCode = to, ToPlant = to,
                DispatchType = dt, Qty = body.qty, TransporterCode = body.transporter_code, CreatedBy = p.User.UserId, Remarks = body.remarks, Status = "OPEN" };
            db.PickLists.Add(k);
            auth.Audit(p, "EMPTY_RETURN_CREATE", "picklist", k.PicklistNo, ctx, p.Plant, newValue: body);
            await db.SaveChangesAsync();
            return Row.Of(k);
        }
        p.Require("PICKLIST_CREATE");
        if (dt == "PALLET_ONLY")
        {
            var cust = await db.Customers.FirstOrDefaultAsync(x => x.Code == body.customer_code && x.PlantCode == p.Plant && x.Active) ?? throw new ApiError(400, "Customer not mapped to this plant");
            var avail = db.Pallets.Where(x => x.HomePlant == p.Plant && x.Status == "AVAILABLE");
            if (body.pallet_type != null) avail = avail.Where(x => x.PalletType == body.pallet_type);
            var n = await avail.CountAsync();
            if (n < body.qty) throw new ApiError(400, $"Only {n} pallets available");
            var k = new PickList { PicklistNo = body.picklist_no ?? await slips.DocNumber(p.Plant, "PL"), PlantCode = p.Plant, CustomerCode = cust.Code, TransporterCode = body.transporter_code,
                DispatchType = dt, PalletType = body.pallet_type, Qty = body.qty, CreatedBy = p.User.UserId, Remarks = body.remarks, Status = "SO_PENDING" };
            db.PickLists.Add(k);
            var (ok, so, msg) = await ebs.PostSaleOrder(k);
            if (ok) (k.SoNumber, k.Status) = (so, "OPEN"); else ebs.QueueRetry("EBS_SO", k.PicklistNo, msg);
            auth.Audit(p, "PICKLIST_CREATE", "picklist", k.PicklistNo, ctx, p.Plant, newValue: body);
            await db.SaveChangesAsync();
            var d = Row.Of(k); d["so_message"] = msg; return d;
        }
        if (!PartTypes.Contains(dt)) throw new ApiError(400, "dispatch_type must be CUSTOMER, STOCK_TRANSFER, EMPTY_RETURN or PALLET_ONLY");
        var st = await wms.Status(p.Plant);
        if ((bool)st["stale"]!)
            throw new ApiError(400, $"WMS stock is {(st["age_hours"] is null ? "never uploaded" : $"last uploaded {st["age_hours"]} h ago (limit {st["limit_hours"]} h)")}. Upload the latest WMS stock before releasing a pick list.");
        var bo = body.blanket_id is { } bid ? await db.BlanketOrders.FindAsync(bid) : null;
        if (bo is null) throw new ApiError(400, "Select the blanket order (part / PO)");
        if (body.part_qty is not > 0) throw new ApiError(400, "Part qty must be > 0");
        if (bo.DispatchType != dt) throw new ApiError(400, $"Blanket {bo.BlanketNo} is for {bo.DispatchType}");
        if (!bo.Active) throw new ApiError(400, "Blanket order not found / inactive");
        if (bo.PlantCode != p.Plant) throw new ApiError(400, "Blanket order is for another plant / customer");
        var now = DateTime.UtcNow;
        if (bo.ValidFrom is { } vf && now < vf || bo.ValidTo is { } vt && now > vt.AddDays(1)) throw new ApiError(400, $"Blanket {bo.BlanketNo} not valid today");
        var open = await wms.BlanketOpenQty(bo);
        if (body.part_qty > open) throw new ApiError(400, $"Blanket {bo.BlanketNo} / PO {bo.PoNumber}: only {open} open against schedule {bo.ScheduleQty}");
        if (dt == "CUSTOMER" && !await db.Customers.AnyAsync(x => x.Code == bo.CustomerCode && x.PlantCode == p.Plant && x.Active)) throw new ApiError(400, "Customer not mapped to this plant");
        var pa = await db.Pallets.CountAsync(x => x.HomePlant == p.Plant && x.Status == "AVAILABLE");
        if (pa < body.qty) throw new ApiError(400, $"Only {pa} pallets available");
        var kp = new PickList { PicklistNo = body.picklist_no ?? await slips.DocNumber(p.Plant, "PL"), PlantCode = p.Plant, CustomerCode = bo.CustomerCode, TransporterCode = body.transporter_code,
            DispatchType = dt, ToPlant = dt == "STOCK_TRANSFER" ? bo.ToPlant : null, BlanketId = bo.Id, PartNo = bo.PartNo, PartQty = body.part_qty, PoNumber = bo.PoNumber,
            PalletType = body.pallet_type, Qty = body.qty, CreatedBy = p.User.UserId, Remarks = body.remarks, Status = "OPEN" };
        db.PickLists.Add(kp);
        var reserved = await Reserve(kp);              // refused -> nothing saved (the request ends with an error)
        auth.Audit(p, "PICKLIST_CREATE", "picklist", kp.PicklistNo, ctx, p.Plant, newValue: new { body, reserved });
        await db.SaveChangesAsync();
        var dk = Row.Of(kp); dk["reserved_lpns"] = reserved; return dk;
    }

    public async Task<Dictionary<string, object?>> Cancel(PickList k, Principal p, HttpContext ctx)
    {
        p.RequireAny("PICKLIST_CREATE", "EMPTY_RETURN", "INTEGRATION_CONFIG");
        if (k.Status is not ("OPEN" or "SO_PENDING" or "PDI_PENDING"))
            throw new ApiError(400, $"Cannot cancel at {k.Status}" + (k.SoNumber != null ? " - SO already in EBS, cancel there first" : ""));
        foreach (var line in await db.PickListLines.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync())
            if (await db.Pallets.FindAsync(line.PalletNo) is { Status: "ALLOCATED" } pal && pal.PicklistNo == k.PicklistNo)
                PalletRules.Move(db, pal, pal.HomePlant != k.PlantCode ? "HELD" : "AVAILABLE", "PICKLIST_CANCEL", p.User.UserId, plant: k.PlantCode, reference: k.PicklistNo, force: true);
        db.PickListLpns.RemoveRange(await db.PickListLpns.Where(x => x.PicklistNo == k.PicklistNo).ToListAsync());
        if (k.Source == "GCS")         // part cards known only from this GCS file do not become free stock
            foreach (var l in await db.Lpns.Where(l => l.ReservedFor == k.PicklistNo && l.Status == "RESERVED" && l.WmsSeenAt == null).ToListAsync())
                (l.Status, l.ReservedFor) = ("MISSING", null);
        var n = await ReleaseReservations(k.PicklistNo, onlyUnpicked: false);
        k.Status = "CANCELLED";
        auth.Audit(p, "PICKLIST_CANCEL", "picklist", k.PicklistNo, ctx, k.PlantCode, newValue: new { released_lpns = n });
        await db.SaveChangesAsync();
        return Row.Of(k);
    }

    public async Task<Dictionary<string, object?>> ReduceQty(PickList k, QtyIn body, Principal p, HttpContext ctx)
    {
        p.Require("PICKLIST_CREATE");
        var sup = await gate.VerifyPin(k.PlantCode, body.supervisor_pin) ?? throw new ApiError(403, "Supervisor PIN invalid");
        var scanned = await db.PickListLines.CountAsync(x => x.PicklistNo == k.PicklistNo);
        if (body.qty < scanned || body.qty <= 0) throw new ApiError(400, $"Qty cannot be below scanned ({scanned})");
        var old = k.Qty; k.Qty = body.qty;
        ebs.QueueRetry("EBS_SO_UPDATE", k.PicklistNo, $"qty {old}->{body.qty}: {body.reason}");
        auth.Audit(p, "PICKLIST_REDUCE_QTY", "picklist", k.PicklistNo, ctx, k.PlantCode, new { qty = old }, new { body.qty, body.reason, supervisor = sup.UserId });
        await db.SaveChangesAsync();
        return Row.Of(k);
    }

    async Task<Dictionary<string, int>> YardStock(string plant) =>
        (await db.Pallets.Where(x => x.LocationPlant == plant && x.HomePlant != plant && (x.Status == "HELD" || x.Status == "IN_WIP")).Select(x => x.HomePlant).ToListAsync())
        .GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

    public async Task<object> YardReturnOptions(Principal p)
    {
        p.RequireHht(); p.Require("EMPTY_RETURN");
        if (p.Plant is null) throw new ApiError(400, "Plant user required");
        var names = await db.Plants.ToDictionaryAsync(x => x.Code, x => x.Name);
        return (await YardStock(p.Plant)).OrderBy(x => x.Key).Select(x => new { plant = x.Key, name = names.GetValueOrDefault(x.Key, x.Key), pallets = x.Value });
    }

    public async Task<Dictionary<string, object?>> YardReturnCreate(YardReturnIn body, Principal p, HttpContext ctx)
    {
        p.RequireHht(); p.Require("EMPTY_RETURN");
        if (p.Plant is null) throw new ApiError(400, "Plant user required");
        var to = (body.to_plant ?? "").ToUpperInvariant();
        if (await db.Plants.FindAsync(to) is null || to == p.Plant) throw new ApiError(400, "Select the owner plant of the pallets");
        if ((await YardStock(p.Plant)).GetValueOrDefault(to) == 0) throw new ApiError(400, $"No pallets of {to} held here");
        var veh = (body.vehicle_no ?? "").ToUpperInvariant().Replace(" ", "");
        var k = new PickList { PicklistNo = await slips.DocNumber(p.Plant, "RT"), PlantCode = p.Plant, CustomerCode = to, ToPlant = to, DispatchType = "EMPTY_RETURN", Qty = 0,
            LoadPoint = "YARD", VehicleNo = veh.Length > 0 ? veh : null, TransporterCode = body.transporter_code, CreatedBy = p.User.UserId, Remarks = body.remarks, Status = "OPEN" };
        db.PickLists.Add(k);
        auth.Audit(p, "YARD_RETURN_CREATE", "picklist", k.PicklistNo, ctx, p.Plant, newValue: body);
        await db.SaveChangesAsync();
        var d = Row.Of(k); d["scanned"] = 0; return d;
    }

    /// <summary>Pick List Control for lists that are not GCS loading sheets.</summary>
    public async Task<Dictionary<string, object?>> Confirm(PickList k, Principal p, HttpContext ctx)
    {
        var no = k.PicklistNo;
        if (k.LoadPoint == "YARD") p.RequireAny("EMPTY_RETURN", "DOCK_SCAN"); else p.Require("DOCK_SCAN");
        if (k.Status is not ("OPEN" or "SO_PENDING")) throw new ApiError(400, $"Pick list is {k.Status}");
        var scanned = await db.PickListLines.CountAsync(x => x.PicklistNo == no);
        if (k.LoadPoint == "YARD")
        {
            if (scanned < 1) throw new ApiError(400, "Scan at least one pallet");
            (k.Qty, k.Status) = (scanned, "READY");
            auth.Audit(p, "YARD_RETURN_LOADED", "picklist", no, ctx, k.PlantCode, newValue: new { pallets = scanned });
            var pallets = await db.PickListLines.Where(x => x.PicklistNo == no).Select(x => x.PalletNo).ToListAsync();
            var (ok, cno, ewb, msg) = await ebs.CreateReturnChallan(k, pallets);
            string? print = null;
            if (ok)
            {
                (k.ChallanNo, k.EwaybillNo, k.Status) = (cno, ewb, "CHALLANED");
                foreach (var pal in await db.Pallets.Where(x => pallets.Contains(x.PalletNo)).ToListAsync()) pal.ChallanRef = cno;
                auth.Audit(p, "RETURN_CHALLAN_CREATE", "picklist", no, ctx, k.PlantCode, newValue: new { challan_no = cno, ewaybill = ewb, pallets = pallets.Count });
            }
            await db.SaveChangesAsync();
            if (ok) print = printer.QueueChallan(no, p.User.Id, (await db.Plants.FindAsync(k.PlantCode))!);   // network printer of the plant
            var d = Row.Of(k);
            d["challan_message"] = ok ? null : $"Challan not made yet: {msg} - press Challan on the web Pick Lists page";
            d["challan_print"] = print; d["challan_pdf"] = ok ? Path.GetFileName(printer.ChallanPath(k)) : null;
            return d;
        }
        if (PartTypes.Contains(k.DispatchType))
        {
            var got = await db.PickListLpns.Where(x => x.PicklistNo == no && (x.PdiResult == null || x.PdiResult == "OK")).SumAsync(x => (int?)x.Qty) ?? 0;
            if (got != k.PartQty) throw new ApiError(400, $"Pick List Control failed: part {k.PartNo} picked {got} vs {k.PartQty}");
            var bench = k.Source is "DISPATCH_BENCH" or "HMIL_BENCH";
            if (scanned < 1 || !bench && scanned > k.Qty) throw new ApiError(400, $"Pick List Control failed: {scanned} pallets vs planned {k.Qty}");
            k.Qty = scanned;
            k.Status = bench ? "READY" : "PDI_PENDING";        // Bench trips: reservation, PDI and sub-inventory done in the Bench
            auth.Audit(p, "PICKLIST_CONFIRM", "picklist", no, ctx, k.PlantCode);
            await db.SaveChangesAsync();
            return Row.Of(k);
        }
        if (scanned != k.Qty) throw new ApiError(400, $"Pick List Control failed: scanned {scanned} vs qty {k.Qty}");
        if (k.Status == "SO_PENDING") throw new ApiError(400, "Sale order not yet confirmed by EBS (retry pending)");
        k.Status = "READY";
        auth.Audit(p, "PICKLIST_CONFIRM", "picklist", no, ctx, k.PlantCode);
        await db.SaveChangesAsync();
        return Row.Of(k);
    }
}
