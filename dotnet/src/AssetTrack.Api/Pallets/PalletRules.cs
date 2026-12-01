using AssetTrack.Api.Data;
using AssetTrack.Api.Security;

namespace AssetTrack.Api.Pallets;

/// <summary>Pallet status machine and tag assignment - same rules as services.py (TRANSITIONS, move, assign_tag).
/// Developed by RYZ Systems</summary>
public static class PalletRules
{
    public static readonly Dictionary<string, string[]> Transitions = new()
    {
        ["AVAILABLE"] = ["ALLOCATED", "DAMAGED", "UNDER_REPAIR", "DISCONTINUED", "HELD"],
        ["ALLOCATED"] = ["AVAILABLE", "AT_CUSTOMER", "HELD", "IN_TRANSIT"],
        ["AT_CUSTOMER"] = ["IN_RETURN", "AVAILABLE", "HELD", "DAMAGED"],
        ["IN_RETURN"] = ["AVAILABLE", "HELD", "DAMAGED", "AT_CUSTOMER"],
        ["HELD"] = ["AVAILABLE", "DISCONTINUED", "IN_WIP", "ALLOCATED"],
        ["IN_WIP"] = ["HELD", "ALLOCATED"],
        ["IN_TRANSIT"] = ["AVAILABLE", "HELD", "DAMAGED"],
        ["DAMAGED"] = ["UNDER_REPAIR", "AVAILABLE", "DISCONTINUED"],
        ["UNDER_REPAIR"] = ["AVAILABLE", "DAMAGED", "DISCONTINUED"],
        ["DISCONTINUED"] = [],
    };

    public static void Move(AppDb db, Pallet pal, string to, string eventType, string? userId = null, string? deviceId = null, string? eventId = null,
        string? plant = null, string? customer = null, string? reference = null, string? remarks = null, bool force = false)
    {
        if (!force && to != pal.Status && !Transitions.GetValueOrDefault(pal.Status, []).Contains(to))
            throw new ApiError(400, $"{pal.PalletNo}: cannot go {pal.Status} -> {to}");
        var frm = pal.Status;
        pal.Status = to;
        if (plant != null) pal.LocationPlant = plant;
        if (to == "AT_CUSTOMER")
        {
            pal.CustomerCode = customer;
            if (frm == "ALLOCATED" || pal.DispatchDate is null) pal.DispatchDate = DateTime.UtcNow;     // a short-return keeps its aging
            pal.LocationPlant = null;
            if (reference != null) pal.ChallanRef = reference;
        }
        else if (to is "AVAILABLE" or "HELD" or "DAMAGED" or "UNDER_REPAIR")
        {
            if (frm is "AT_CUSTOMER" or "IN_RETURN") { pal.CustomerCode = null; pal.DispatchDate = null; }
            if (to == "AVAILABLE") pal.PicklistNo = null;
        }
        if (to == "DISCONTINUED") pal.DiscontinuedAt = DateTime.UtcNow;
        pal.UpdatedAt = DateTime.UtcNow;
        db.PalletHistory.Add(new PalletHistory
        {
            PalletNo = pal.PalletNo, EventType = eventType, FromStatus = frm, ToStatus = to, PlantCode = plant ?? pal.LocationPlant,
            CustomerCode = customer ?? pal.CustomerCode, RefDoc = reference, UserId = userId, DeviceId = deviceId, EventId = eventId, Remarks = remarks,
        });
    }

    public static async Task AssignTag(AppDb db, Pallet pal, string tagNo, string userId, string reason = "ASSIGN")
    {
        var tag = await db.Tags.FindAsync(tagNo) ?? throw new ApiError(400, $"Tag {tagNo} not in Tag Master");
        if (tag.Status != "IN_STOCK") throw new ApiError(400, $"Tag {tagNo} is {tag.Status}");
        if (tag.PlantCode != pal.HomePlant) throw new ApiError(400, $"Tag {tagNo} belongs to plant {tag.PlantCode}");
        if (pal.Status == "DISCONTINUED") throw new ApiError(400, "Pallet discontinued");
        var old = pal.CurrentTag;
        if (old != null && await db.Tags.FindAsync(old) is { } ot) { ot.Status = "RETIRED"; ot.RetiredAt = DateTime.UtcNow; }
        tag.Status = "ASSIGNED"; tag.PalletNo = pal.PalletNo; tag.AssignedAt = DateTime.UtcNow;
        pal.CurrentTag = tagNo; pal.UpdatedAt = DateTime.UtcNow;
        db.TagHistory.Add(new TagHistory { PalletNo = pal.PalletNo, OldTag = old, NewTag = tagNo, Reason = reason, UserId = userId });
    }
}
