# AIS AssetTrack → .NET 10 migration plan
Developed by RYZ Systems · Phase 0 (contract freeze) · started 01-Dec-2026

## Decisions (DT, 01-Dec-2026)
| Topic | Decision |
|---|---|
| Runtime | .NET 10 LTS (supported to Nov 2028) |
| Hosting | IIS on the AIS app server (ASP.NET Core Module, in-process) - no self-built EXE for the antivirus |
| Database | Existing SQL Server **2008 R2** (AISCHNAWIP2); SQLite kept for test / portable |
| Web console | React + TypeScript (Vite), served by the same IIS site |
| HHT | **No change** - the .NET server keeps every `/api/v1` route, field name and token format; old and new servers can run side by side |
| Credit | "Developed by RYZ Systems" |

## What is migrated (inventory from server 1.37.5)
- **150 API routes** in 15 areas: documents 38 · parts 24 · masters 22 · reports 12 · integrations 12 · external 11 · reminders 5 · auth 5 · activity 5 · sync 4 · master import/export 4 · prints 3 · dashboard 3 · imports 2 · exports 2.
- **36 tables**: Plant, Role, RolePermission, User, UserRole, Customer, CustomerDevice, Transporter, TagBatch, Tag, PalletType, Pallet, PalletHistory, TagHistory, PickList, PickListLine, PickListItem, GcsLpn, ReturnSlip, ReturnSlipLine, BlanketOrder, SubInvRule, Lpn, PickListLpn, LpnTxn, BenchTripCard, GcsLinkRequest, ScanMiss, WmsUpload, Event, Device, GateEntry, AuditLog, Setting, Sequence, CustomerReceipt.
- **Background jobs**: GCS FTP pull per plant, Dispatch Bench reader (SQL tables / API), reminder + escalation mails, backups, auto-finish of loading.
- **Documents**: gate pass with signed QR, pallet challan (Oracle), PDI check sheet, return slip, labels, every Excel / PDF export.
- **Web console**: one page app, all screens and the glass colour theme.

## Target solution layout
```
dotnet/
  AssetTrack.sln
  src/AssetTrack.Domain        entities, rules (PDI match, card block, gate QR rule) - no database code
  src/AssetTrack.Data          EF Core DbContext, SQL Server 2008 R2 + SQLite, migrations, data mover
  src/AssetTrack.Api           ASP.NET Core: /api/v1 routes, JWT, SignalR hub, hosted services, health
  src/AssetTrack.Documents     QuestPDF (gate pass, challan, PDI sheet, slips), ClosedXML exports, QR signing
  web/                         React + TypeScript console (Vite) -> built into Api/wwwroot
  tests/AssetTrack.Contract    the same API checks run against the Python AND the .NET server
```

## SQL Server 2008 R2 - how the risks are handled
| Limit of 2008 R2 | Handling |
|---|---|
| No `OFFSET … FETCH` (EF Core paging) | Keyset paging (`WHERE id > @last ORDER BY id` + `TOP`) - no Skip() in queries; an analyzer test fails the build on Skip() |
| No JSON functions, no `STRING_AGG`, no `IIF`/`TRY_CONVERT`, no `CONCAT` | JSON columns stored as text and read in C#; string joins in C#; integration test runs every query on SQL Server with compatibility level 100 |
| `datetime2` exists, `datetimeoffset` ok, but no sequences | Numbers (GCS, slip, challan) from the existing Sequence table with row lock |
| TLS 1.2 / encryption with modern drivers | Connection with `Encrypt=False` (or `TrustServerCertificate=True` once IT patches TLS 1.2) - documented for IT |
| Out of Microsoft support | Code stays SQL Server 2019/2022-ready: switching later is a connection-string change |

## Phases
| Phase | Scope | Done when |
|---|---|---|
| 0 | This plan; contract test project that runs today's ~240 checks against any server URL | Contract tests pass on the Python server |
| 1 | Foundation: auth (same JWT), users/roles/rights, plants, customers, pallets/types, settings, audit; data mover SQLite / SQL → new tables | Contract tests for these areas pass on .NET; HHT signs in against .NET |
| 2 | Dispatch: GCS FTP inbox, Bench reader, PDI match, loading, challan, gate pass + QR, PDI sheet | Loading of a real GCS file end to end on .NET |
| 3 | Returns & yard: slips A/B, gates, yard, reconcile, discrepancies, reminders, reports | All 150 routes pass |
| 4 | New console (samples shown first): same colours, motion, live SignalR updates, Ctrl+K, dark mode, pallet timeline, plant control tower | DT approval of screens |
| 5 | IIS package + migration tool; one week parallel run with the Python server; switch | DT sign-off; Python server retired |

The Python server stays the live system until Phase 5 sign-off.
