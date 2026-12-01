namespace AssetTrack.Api.Security;

/// <summary>Permissions and default roles - identical to the Python server (security.py). Developed by RYZ Systems</summary>
public static class Perms
{
    public static readonly string[] All =
    [
        "PICKLIST_CREATE", "DOCK_SCAN", "CHALLAN_REQUEST", "LOGISTICS_APPROVE", "OUT_GATE_SCAN",
        "RETURN_SLIP_B", "IN_GATE_SCAN", "YARD_SCAN", "RECONCILE_CLOSE", "DAMAGE_MARK", "PDI_CHECK",
        "TAG_REPLACE_REQUEST", "PLANT_USERS_ADMIN", "GLOBAL_MASTERS", "TAG_SERIES", "DISCONTINUE_PALLET",
        "INTEGRATION_CONFIG", "REPORTS_PLANT", "REPORTS_ALL", "AUDIT_LOG",
        "WMS_UPLOAD", "BLANKET_MASTER", "EMPTY_RETURN", "INTERNAL_MOVE", "PLANT_RECEIPT",
        "MOVE_TO_PRODUCTION", "MOVE_TO_FGWH", "MOVE_TO_PACKING", "MOVE_TO_YARD", "USER_ADMIN",
        "CUST_RECEIVE", "CUST_RETURN", "TRANSPORTER_MASTER",
        "YARD_IN_PLANT", "YARD_TO_PACKING", "PACK_RECEIPT", "PACK_DISPATCH", "PACK_PDI", "VEHICLE_LOAD",
        "MOVE_TO_DISPATCH", "MOVE_FG_TO_PRODUCTION", "GCS_LINK_REQUEST", "GCS_LINK_APPROVE",
    ];

    public static readonly Dictionary<string, (string Name, string Scope, string[] Perms)> RoleSeed = new()
    {
        ["SEC_IN"] = ("Security - IN Gate", "PLANT", ["RETURN_SLIP_B", "IN_GATE_SCAN", "REPORTS_PLANT"]),
        ["CUST_STAFF"] = ("Customer Staff (customer HHT: receive loaded pallets, return empty pallets)", "PLANT", ["CUST_RECEIVE", "CUST_RETURN"]),
        ["SEC_OUT"] = ("Security - Logistics / OUT Gate", "PLANT", ["VEHICLE_LOAD", "OUT_GATE_SCAN", "REPORTS_PLANT"]),
        ["YARD"] = ("Pallet Yard In-charge", "PLANT", ["YARD_SCAN", "YARD_IN_PLANT", "MOVE_TO_YARD", "MOVE_TO_PRODUCTION", "YARD_TO_PACKING", "RECONCILE_CLOSE", "DAMAGE_MARK", "TAG_REPLACE_REQUEST", "EMPTY_RETURN", "INTERNAL_MOVE", "REPORTS_PLANT"]),
        ["FGWH"] = ("FG Warehouse", "PLANT", ["PICKLIST_CREATE", "DOCK_SCAN", "CHALLAN_REQUEST", "WMS_UPLOAD", "EMPTY_RETURN", "INTERNAL_MOVE", "PLANT_RECEIPT", "MOVE_TO_FGWH", "MOVE_TO_DISPATCH", "MOVE_TO_PACKING", "MOVE_FG_TO_PRODUCTION", "REPORTS_PLANT"]),
        ["PROD"] = ("Production", "PLANT", ["MOVE_TO_FGWH", "REPORTS_PLANT"]),
        ["PACK"] = ("Packing Section", "PLANT", ["MOVE_TO_YARD", "PLANT_RECEIPT", "PACK_RECEIPT", "PACK_DISPATCH", "REPORTS_PLANT"]),
        ["QA"] = ("QA / PDI", "PLANT", ["PDI_CHECK", "PACK_PDI", "DAMAGE_MARK", "REPORTS_PLANT"]),
        ["LOG"] = ("Logistics", "PLANT", ["LOGISTICS_APPROVE", "CHALLAN_REQUEST", "EMPTY_RETURN", "TRANSPORTER_MASTER", "GCS_LINK_REQUEST", "REPORTS_PLANT"]),
        ["PADMIN"] = ("Plant Admin", "PLANT", ["PLANT_USERS_ADMIN", "TRANSPORTER_MASTER", "GCS_LINK_APPROVE", "REPORTS_PLANT", "AUDIT_LOG"]),
        ["MASTER"] = ("Master Maintenance (central)", "ALL", ["GLOBAL_MASTERS", "TRANSPORTER_MASTER", "BLANKET_MASTER", "TAG_SERIES", "DISCONTINUE_PALLET", "REPORTS_ALL"]),
        ["CADMIN"] = ("Central Admin", "ALL", All),
        ["MGMT"] = ("Management (view only)", "ALL", ["REPORTS_ALL"]),
    };
}
