// Tables and columns are the SAME as the Python server (snake_case), so both servers can share one database
// during the parallel run. Developed by RYZ Systems
namespace AssetTrack.Api.Data;

/// <summary>Never sent to the browser / HHT (as SECRET_COLS in the Python server).</summary>
[AttributeUsage(AttributeTargets.Property)] public sealed class SecretAttribute : Attribute;

public class Plant
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Gstin { get; set; }
    public string? Address { get; set; }
    public string? PalletPrefix { get; set; }
    public int? TagFrom { get; set; }
    public int? TagTo { get; set; }
    public string ChallanSource { get; set; } = "APP";
    public string? AppChallanSeries { get; set; }
    public bool AcceptOtherPlantDefault { get; set; } = true;
    public string? EbsOrgId { get; set; }
    public string? GcsPlantName { get; set; }
    public string? GcsEndpoint { get; set; }
    public int HoldingDaysDefault { get; set; } = 30;
    public int? WmsStaleHours { get; set; } = 4;
    public string? PdiSubinv { get; set; }
    public string? RejectSubinv { get; set; }
    public string? GcsPrinter { get; set; }
    public string? GcsPrintMode { get; set; } = "OFF";
    public int? GcsCopies { get; set; } = 1;
    public int? GcsFontPct { get; set; }
    public string? PalletHsn { get; set; }
    public int? ChallanCopies { get; set; }
    public bool? GcsEnabled { get; set; }
    public string? GcsFolder { get; set; }
    public string? GcsDoneFolder { get; set; }
    public string? GcsHost { get; set; }
    public int? GcsPort { get; set; }
    public string? GcsUser { get; set; }
    [Secret] public string? GcsPassword { get; set; }
    public bool Active { get; set; } = true;
    public string? Notes { get; set; }
    public bool? FromBench { get; set; }
}

public class Role
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Scope { get; set; } = "PLANT";            // PLANT | ALL
    public List<RolePermission> Permissions { get; set; } = new();
}

public class RolePermission
{
    public string RoleCode { get; set; } = "";
    public string Perm { get; set; } = "";
}

public class User
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? PlantCode { get; set; }                  // null = all plants (central)
    public string? CustomerCode { get; set; }
    public string? ExtraPlants { get; set; }
    [Secret] public string PasswordHash { get; set; } = "";
    public string? Email { get; set; }
    public string? Mobile { get; set; }
    [Secret] public string? SupervisorPinHash { get; set; }
    public bool SupervisorAllowed { get; set; }
    public string? PermsOverride { get; set; }
    public string? DeviceId { get; set; }
    public bool Active { get; set; } = true;
    public bool MustChangePw { get; set; } = true;
    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime? LastLogin { get; set; }
    public string? Notes { get; set; }
    public List<UserRole> Roles { get; set; } = new();
    public IEnumerable<string> RoleCodes => Roles.Select(r => r.RoleCode);
}

public class UserRole
{
    public int UserPk { get; set; }
    public string RoleCode { get; set; } = "";
}

public class Customer
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Ctype { get; set; }
    public string? ShipTo { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Gstin { get; set; }
    public string PlantCode { get; set; } = "";
    public string? EmailTo { get; set; }
    public string? EmailCc { get; set; }
    public string? ContactName { get; set; }
    public string? ContactMobile { get; set; }
    public int? HoldingLimitDays { get; set; }
    public int? ReminderEveryDays { get; set; }
    public int? EscalationDays { get; set; }
    public bool Chargeable { get; set; } = true;
    public string ReturnMode { get; set; } = "B";
    public string? ChallanSourceOverride { get; set; }
    [Secret] public string? ApiKeyHash { get; set; }
    public string? ApiKeyPrefix { get; set; }
    public string? Address { get; set; }
    public string? BenchCode { get; set; }
    public bool? FromBench { get; set; }
    public bool Active { get; set; } = true;
    public string? Notes { get; set; }
}

public class Device
{
    public string DeviceId { get; set; } = "";
    public string? PlantCode { get; set; }
    public string? Model { get; set; }
    public string? AppVersion { get; set; }
    public DateTime? LastSeen { get; set; }
    public string? LastUser { get; set; }
    public int PendingReported { get; set; }
    public bool Blocked { get; set; }
}

public class Setting
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AuditLog
{
    public int Id { get; set; }
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string? UserId { get; set; }
    public string? PlantCode { get; set; }
    public string Action { get; set; } = "";
    public string? Entity { get; set; }
    public string? EntityId { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Ip { get; set; }
}

public class Transporter
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Gstin { get; set; }
    public string? ContactName { get; set; }
    public string? ContactMobile { get; set; }
    public string? Email { get; set; }
    public string? PlantCodes { get; set; }
    public string? Vehicles { get; set; }
    public bool Active { get; set; } = true;
    public string? Notes { get; set; }
}

public class PalletType
{
    public string Code { get; set; } = "";
    public string? Description { get; set; }
    public string? Hsn { get; set; }
    public double? Value { get; set; }
    public int? LengthMm { get; set; }
    public int? WidthMm { get; set; }
    public int? HeightMm { get; set; }
    public double? WeightKg { get; set; }
    public string? Colour { get; set; }
    public string? Material { get; set; }
    public bool Active { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? Notes { get; set; }
    /// <summary>The central default type for pallets first seen on a pallet card whose letters are not a known type</summary>
    public bool? IsDefault { get; set; }
}

public class Pallet
{
    public string PalletNo { get; set; } = "";
    public string HomePlant { get; set; } = "";
    public string? PalletType { get; set; }
    public string? Size { get; set; }
    public decimal? TareKg { get; set; }
    public string? CurrentTag { get; set; }
    public string Status { get; set; } = "AVAILABLE";
    public string? LocationPlant { get; set; }
    public string? CustomerCode { get; set; }
    public DateTime? DispatchDate { get; set; }
    public string? ChallanRef { get; set; }
    public string? PicklistNo { get; set; }
    public string? LoadState { get; set; } = "EMPTY";
    public string? LoadRef { get; set; }
    public DateTime? LoadChangedAt { get; set; }
    public string? Zone { get; set; } = "YARD";
    public DateTime? ZoneAt { get; set; }
    public DateTime? PurchaseDate { get; set; }
    public DateTime? DiscontinuedAt { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? Notes { get; set; }
    /// <summary>Pallet number printed on the pallet card (RW2336) - set for pallets first seen by their card</summary>
    public string? CardNo { get; set; }
    /// <summary>null = registered the normal way; PENDING = seen on a pallet card, waiting for confirmation;
    /// CARD = confirmed, no QR yet; TAGGED = card pallet bound to its QR (locked)</summary>
    public string? RegState { get; set; }
    public int? SeenCount { get; set; }
    public DateTime? FirstSeenAt { get; set; }
}

public class PalletHistory
{
    public int Id { get; set; }
    public string PalletNo { get; set; } = "";
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string EventType { get; set; } = "";
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public string? PlantCode { get; set; }
    public string? CustomerCode { get; set; }
    public string? RefDoc { get; set; }
    public string? UserId { get; set; }
    public string? DeviceId { get; set; }
    public string? EventId { get; set; }
    public string? Remarks { get; set; }
}

public class Sequence
{
    public string Key { get; set; } = "";
    public int Value { get; set; }
}

/// <summary>Loading record: a GCS (source GCS), a Bench trip or an app pick list.</summary>
public class PickList
{
    public string PicklistNo { get; set; } = "";
    public string? LinkedPicklist { get; set; }
    public string? LinkMode { get; set; }
    public string PlantCode { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string? TransporterCode { get; set; }
    public string? PalletType { get; set; }
    public int Qty { get; set; }
    public string Status { get; set; } = "OPEN";
    public string? Source { get; set; }
    public string? LoadPoint { get; set; }
    public string? ExtRef { get; set; }
    public string DispatchType { get; set; } = "CUSTOMER";
    public string? ToPlant { get; set; }
    public int? BlanketId { get; set; }
    public string? PartNo { get; set; }
    public int? PartQty { get; set; }
    public string? PoNumber { get; set; }
    public string? InvoiceNo { get; set; }
    public DateTime? InvoiceDate { get; set; }
    public string? EwaybillNo { get; set; }
    public string? PdiBy { get; set; }
    public DateTime? PdiAt { get; set; }
    public string? PdiSign { get; set; }
    public string? SupervisorSign { get; set; }
    public string? SoNumber { get; set; }
    public string? ChallanNo { get; set; }
    public string? VehicleNo { get; set; }
    public string? GcsNo { get; set; }
    public string? CustomerLocation { get; set; }
    public string? CustomerName { get; set; }
    public string? DriverMobile { get; set; }
    public string? TransportMode { get; set; }
    public DateTime? GpDate { get; set; }
    public string? TransporterName { get; set; }
    public string? GcsRemarks { get; set; }
    public string? GrLrNo { get; set; }
    public string? VehicleType { get; set; }
    public string? SalesType { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? Remarks { get; set; }
}

public class PickListItem
{
    public int Id { get; set; }
    public string PicklistNo { get; set; } = "";
    public int LineNo { get; set; }
    public string? InvoiceNo { get; set; }
    public DateTime? InvoiceDate { get; set; }
    public string? SoNumber { get; set; }
    public string? PartNo { get; set; }
    public string? PartDesc { get; set; }
    public string? CustPart { get; set; }
    public int? Cases { get; set; }
    public int? QtyPerCase { get; set; }
    public int? Qty { get; set; }
    public double? Amount { get; set; }
    public string? PalletType { get; set; }
    public int? Pallets { get; set; }
}

public class GcsLpn
{
    public int Id { get; set; }
    public string PicklistNo { get; set; } = "";
    public string LpnNo { get; set; } = "";
    public string? LpnLabel { get; set; }
    public string? PalletRef { get; set; }
    public string? PalletNo { get; set; }
    public string? InvoiceNo { get; set; }
    public string? PartNo { get; set; }
    public int? Qty { get; set; }
    public string? Subinventory { get; set; }
}

/// <summary>PDI check sheet of a Bench trip: one row per part card, kept equal to the Bench.</summary>
public class BenchTripCard
{
    public int Id { get; set; }
    public string TripNo { get; set; } = "";
    public string LpnNo { get; set; } = "";
    public string? PartNo { get; set; }
    public int? Qty { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    public DateTime? RemovedAt { get; set; }
    public string? PdiStatus { get; set; }
    public string? PdiReason { get; set; }
    public string? PalletRef { get; set; }
    public string? Inspector { get; set; }
    public string? Checks { get; set; }
    public string? Segment { get; set; }
}

/// <summary>Supervisor asks to join a GCS (without part-card proof) with a Bench trip; an admin approves.</summary>
public class GcsLinkRequest
{
    public int Id { get; set; }
    public string GcsPicklist { get; set; } = "";
    public string TripNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string? Reason { get; set; }
    public string Status { get; set; } = "PENDING";
    public string? RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
}

/// <summary>A pallet on a load (scanned / loaded on the vehicle).</summary>
public class PickListLine
{
    public int Id { get; set; }
    public string PicklistNo { get; set; } = "";
    public string PalletNo { get; set; } = "";
    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
    public string? UserId { get; set; }
    public string? DeviceId { get; set; }
    public DateTime? LoadedAt { get; set; }
    public string? LoadedBy { get; set; }
}

/// <summary>A part card on a load (with its pallet).</summary>
public class PickListLpn
{
    public int Id { get; set; }
    public string PicklistNo { get; set; } = "";
    public string LpnNo { get; set; } = "";
    public string? PalletNo { get; set; }
    public string? PartNo { get; set; }
    public int Qty { get; set; }
    public string? PdiResult { get; set; }
    public string? PdiRemarks { get; set; }
    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
    public string? UserId { get; set; }
}

public class IntegrationLog
{
    public int Id { get; set; }
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string System { get; set; } = "";
    public string Op { get; set; } = "";
    public string Ref { get; set; } = "-";
    public int Ok { get; set; }
    public string? Message { get; set; }
    public string? Request { get; set; }
    public string? Response { get; set; }
}

public class TagBatch
{
    public string BatchNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public int TagFrom { get; set; }
    public int TagTo { get; set; }
    public string? Vendor { get; set; }
    public DateTime? ReceivedDate { get; set; }
    public string? ReceivedBy { get; set; }
    public string Status { get; set; } = "IN_STOCK";
    public string? Notes { get; set; }
}

/// <summary>One row per physical barcode tag; tag_no is the scanned value. IN_STOCK / ASSIGNED / RETIRED.</summary>
public class Tag
{
    public string TagNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string? BatchNo { get; set; }
    public string Status { get; set; } = "IN_STOCK";
    public string? PalletNo { get; set; }
    public DateTime? AssignedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
}

public class TagHistory
{
    public int Id { get; set; }
    public string PalletNo { get; set; } = "";
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string? OldTag { get; set; }
    public string? NewTag { get; set; }
    public string? Reason { get; set; }
    public string? UserId { get; set; }
}

/// <summary>Return slip: Option A (customer HHT, pallets listed) or B2 (count made at the IN gate, pallets scanned at the yard).
/// OPEN / PENDING_VERIFICATION / IN_GATE / RECEIVING / CLOSED.</summary>
public class ReturnSlip
{
    public string SlipNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string Mode { get; set; } = "B2";
    public string? VehicleNo { get; set; }
    public string? CustomerChallanNo { get; set; }
    public DateTime? CustomerChallanDate { get; set; }
    public string? DriverName { get; set; }
    public string? DriverMobile { get; set; }
    public string Source { get; set; } = "HHT";
    public int DeclaredQty { get; set; }
    public string Status { get; set; } = "OPEN";
    public string? GcsInNo { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ClosedAt { get; set; }
    public string? Remarks { get; set; }
    public string? DocPallets { get; set; }
    public string? DocUnread { get; set; }
    public string? DocText { get; set; }
    public int? DocReadQty { get; set; }
    public string? DocTypes { get; set; }
    public int? DocTotal { get; set; }
    public string? DocPhotos { get; set; }
}

public class ReturnSlipLine
{
    public int Id { get; set; }
    public string SlipNo { get; set; } = "";
    public string PalletNo { get; set; } = "";
    public bool Declared { get; set; } = true;
    public bool Received { get; set; }
    public string? Exception { get; set; }
    public bool Resolved { get; set; }
}

/// <summary>IN-gate inward register: one entry (and one GCS inward) per vehicle document - slip A / B or other plant's challan.</summary>
public class GateEntry
{
    public string EntryNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string Kind { get; set; } = "";
    public string RefNo { get; set; } = "";
    public string? FromParty { get; set; }
    public string? VehicleNo { get; set; }
    public int Qty { get; set; }
    public string? GcsInNo { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? YardClosedAt { get; set; }
}

/// <summary>A scan point was skipped; found at the next one. Alert + record (+ safe auto-correct).</summary>
public class ScanMiss
{
    public int Id { get; set; }
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string? PlantCode { get; set; }
    public string? PalletNo { get; set; }
    public string? LpnNo { get; set; }
    public string DetectedAt { get; set; } = "";
    public string MissedPoint { get; set; } = "";
    public string? FoundStatus { get; set; }
    public string? ExpectedStatus { get; set; }
    public string? LastRef { get; set; }
    public string? CurrentRef { get; set; }
    public string Action { get; set; } = "";
    public string? Message { get; set; }
    public string? UserId { get; set; }
    public string? DeviceId { get; set; }
    public string? ResponsibleRole { get; set; }
    public bool Resolved { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? Resolution { get; set; }
}

public class RetryQueue
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Ref { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public string Status { get; set; } = "PENDING";
}

/// <summary>Inbox of HHT events; event_id is the client UUID, so a resend is never applied twice.</summary>
public class Event
{
    public string EventId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string EventType { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public DateTime LocalTs { get; set; }
    public DateTime ReceivedTs { get; set; } = DateTime.UtcNow;
    public string? AppVersion { get; set; }
    public bool Offline { get; set; }
    public string Status { get; set; } = "APPLIED";
    public string? Result { get; set; }
}

/// <summary>FG LPN (part card) from WMS. Status owned by AssetTrack once picked: AVAILABLE RESERVED PICKED PDI_OK REJECTED DISPATCHED MISSING.</summary>
public class Lpn
{
    public string LpnNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string PartNo { get; set; } = "";
    public string? PartDesc { get; set; }
    public int Qty { get; set; }
    public string? Subinventory { get; set; }
    public string? Locator { get; set; }
    public string? PalletNo { get; set; }
    public string Status { get; set; } = "AVAILABLE";
    public string? ReservedFor { get; set; }
    public DateTime? ReservedAt { get; set; }
    public string? PicklistNo { get; set; }
    public string? TxnState { get; set; }
    public string? WmsBatch { get; set; }
    public DateTime? WmsSeenAt { get; set; }
    public bool WmsMissing { get; set; }
    public string? WmsSubinv { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>After PDI OK the LPN moves to the sub-inventory set for customer + part (blank = any).</summary>
public class SubInvRule
{
    public int Id { get; set; }
    public string PlantCode { get; set; } = "";
    public string? CustomerCode { get; set; }
    public string? PartNo { get; set; }
    public string OkSubinv { get; set; } = "";
    public string? OkLocator { get; set; }
    public string? RejectSubinv { get; set; }
    public bool Active { get; set; } = true;
}

/// <summary>Sub-inventory transfer sent to EBS. CONFIRMED only after (1) EBS accepted AND (2) EBS on-hand verified.</summary>
public class LpnTxn
{
    public int Id { get; set; }
    public string LpnNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string? PicklistNo { get; set; }
    public string Reason { get; set; } = "";
    public string? FromSubinv { get; set; }
    public string ToSubinv { get; set; } = "";
    public string? ToLocator { get; set; }
    public int Qty { get; set; }
    public string Status { get; set; } = "PENDING";
    public string? EbsTxnId { get; set; }
    public DateTime? AckAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public int Attempts { get; set; }
    public string? Message { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Customer blanket PO = master data for the SO: PO number and schedule qty per part.</summary>
public class BlanketOrder
{
    public int Id { get; set; }
    public string PlantCode { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string PartNo { get; set; } = "";
    public string? CustomerPartNo { get; set; }
    public string BlanketNo { get; set; } = "";
    public string PoNumber { get; set; } = "";
    public int ScheduleQty { get; set; }
    public int ReleasedQty { get; set; }
    public DateTime? ValidFrom { get; set; }
    public DateTime? ValidTo { get; set; }
    public string DispatchType { get; set; } = "CUSTOMER";
    public string? ToPlant { get; set; }
    public bool Active { get; set; } = true;
    public string? Notes { get; set; }
}

public class WmsUpload
{
    public string BatchId { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string Source { get; set; } = "EXCEL";
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public int Rows { get; set; }
    public int NewLpns { get; set; }
    public int Updated { get; set; }
    public int Missing { get; set; }
    public int Protected { get; set; }
    public string? UserId { get; set; }
    public string? Summary { get; set; }
}

public class EmailLog
{
    public int Id { get; set; }
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string? PlantCode { get; set; }
    public string? CustomerCode { get; set; }
    public string Kind { get; set; } = "REMINDER";
    public string? To { get; set; }
    public string? Cc { get; set; }
    public string? Subject { get; set; }
    public int Pallets { get; set; }
    public int Overdue { get; set; }
    public string Status { get; set; } = "DRY";
    public string? Error { get; set; }
    [Secret] public string? Body { get; set; }
}

/// <summary>HHT at a customer site, paired by QR: its own revocable key for the customer API.</summary>
public class CustomerDevice
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string Label { get; set; } = "";
    public string KeyPrefix { get; set; } = "";
    [Secret] public string KeyHash { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTime? LastSeen { get; set; }
    public string? LastRoute { get; set; }
    public string? AppVersion { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Customer staff scanned this pallet while unloading an AIS delivery at their site.</summary>
public class CustomerReceipt
{
    public int Id { get; set; }
    public string PicklistNo { get; set; } = "";
    public string PlantCode { get; set; } = "";
    public string CustomerCode { get; set; } = "";
    public string PalletNo { get; set; } = "";
    public bool OnLoad { get; set; } = true;
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
    public string? ReceivedBy { get; set; }
    public string? Device { get; set; }
}

/// <summary>Who did what, from where: every state-changing web / HHT / customer request, plus actions the HHT did on the device.</summary>
public class ActivityLog
{
    public int Id { get; set; }
    public DateTime Ts { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "WEB";
    public string? UserId { get; set; }
    public string? PlantCode { get; set; }
    public string? DeviceId { get; set; }
    public string Action { get; set; } = "";
    public string? Entity { get; set; }
    public string? Ref { get; set; }
    public string? Method { get; set; }
    public string? Path { get; set; }
    public int? Status { get; set; }
    public string? Result { get; set; }
    public string? Detail { get; set; }
    public int? DurationMs { get; set; }
    public string? Ip { get; set; }
    public string? AppVersion { get; set; }
}
