AIS AssetTrack - .NET 10 edition - app server setup                         Developed by RYZ Systems
=====================================================================================================
Version 2.0.0-alpha.41 (HHT 2.25.0 included; moving to QR slowly - pallets known by their pallet card)

FRESH INSTALL (nothing else needed - no Python)
1. Unzip this package on the app server, e.g.  D:\AssetTrack_NET
2. Right-click  SETUP_ASSETTRACK_NET.bat  > "Run as administrator". It does everything:
   [1] installs Microsoft .NET 10 SDK + Hosting Bundle (first time only, needs internet, ~300 MB)
       - first time only, IIS restarts once: every IIS site pauses for a few seconds. Run it outside shift hours.
   [2] runs the checks  (first time downloads libraries from nuget.org)
   [3] builds the app   (only .dll files - no EXE)
   [4] makes / updates IIS site "AssetTrackNet" on port 8101 in the folder  site\  (firewall opened)
       - adds only its own site and app pool; other IIS sites, pools and SQL databases are never touched
   [5] checks  http://localhost:8101/api/v1/health  and opens it
   After this it runs on a small test database file (site\pallet.db) - fine for a first look.
3. Live database: right-click  SET_DATABASE.bat  > "Run as administrator" and answer 4 questions:
   SQL Server (AISCHNAWIP2), database name (a NEW empty one, e.g. AssetTrackDB), SQL login, password.
   It tests the connection, saves the settings and restarts only the AssetTrackNet site.
   AssetTrack makes all its tables in that database by itself (tested on SQL Server 2008 R2 level).
   If the login may not create databases, first create the empty database in SSMS.
4. Open  http://<server>:8101  - first sign-in  admin / Admin@123  (you set a new password at once).
   Then: Admin > Masters (plants, customers, transporters, pallet types), Admin > Users,
   Admin > Dispatch Bench link, Admin > GCS inbox settings. HHT: sign-in page > "HHT setup QR".

NEW VERSION
   Unzip the new package over the same folder and run SETUP_ASSETTRACK_NET.bat again.
   site\appsettings.json (database settings), site\secret.key and the database are always kept.

If a step stops, send a screenshot of the window to RYZ Systems.
If the .NET 10 Hosting Bundle will not download on the server: on any PC with internet open
https://dotnet.microsoft.com/download/dotnet/10.0 > ASP.NET Core Runtime > Windows > Hosting Bundle, save it as
dotnet-hosting-win.exe in this folder and run SETUP_ASSETTRACK_NET.bat again (it uses the file, no download).
If downloads are blocked, ask IT to allow aka.ms, download.visualstudio.microsoft.com and api.nuget.org for this server.

What's new in 2.0.0-alpha.29
- The web console (same pages as today) now opens from the .NET server:  http://<server>:8101/
- Fixed: web console sign-in was refused on .NET ("app too old") - now same as the Python server
- Header shows the integration mode (STUB / OFF / LIVE); footer credit "Developed by RYZ Systems"

What's new in 2.0.0-alpha.30
- New web console (Phase 4, approved design) at  http://<server>:8101/app/  - same sign-in as the classic console
  Pages so far: Dashboard (tiles, dispatch vs return chart, live activity, customer holding, plant position),
  Pallets (filter / search / Excel), Pallet timeline (every movement + holding days). Ctrl K finds any pallet. Light / dark switch.
- The classic console stays at  http://<server>:8101/  until every page has moved (user menu > "Open classic console")
- The new console is already built inside the package (wwwroot\app) - the server does not need Node.js

What's new in 2.0.0-alpha.31
- New console (/app): GCS inbox · PDI match - open GCS with Bench trip, PDI result, loading bar, card list, PDI sheet / GCS PDF
- New console: Plant control tower - every plant on one screen with return rate (last 4 weeks)
- New console: Users - find, add / edit (roles, plant, extra plants, reset password), unlock. Tabs show only what the user may open
- Fixed: on .NET the PDI match always showed cards as "not loaded" - now marks loaded cards (same as the Python server)

What's new in 2.0.0-alpha.32
- New console (/app): Pick lists - Bench / GCS / yard-load tags, challan, approve, cancel, challan / GCS PDF, print again, LPN detail;
  release form when pick lists are made in AssetTrack (not Bench mode)
- New console: PDI status - LPN results per pick list, EBS transfers (accepted + on-hand verified), retry now
- New console: WMS stock & LPN - stock age, upload / pull from EBS / template, reserved LPN control, LPN search + release (PIN), upload history
- New console: Return slips - list, lines with exceptions (resolve), customer document photos and the read-out, slip print
- Fixed: "Resolve" on a return slip exception line was missing on the .NET server (now same as Python, plus plant check)

What's new in 2.0.0-alpha.33
- New console (/app): menus grouped - Dashboard | Dispatch | Pallets | Stock | Returns | Monitor | Admin (same as the classic console)
- New console: Zones (in plant) - tiles per zone with loaded / empty bar, LOADED-in-yard warning
- New console: Plant position - own pallets at home / other plants / in transit / at customers / away list
- New console: Missed scans - open count per scan point (click to filter), search, resolve
- New console: Live transactions - every HHT scan within 10 s, pause / resume
- New console: Gate inward register - today / 7 / 30 / 90 days, GCS-IN queued flag
- New console: Blanket orders & sub-inventory rules - search, add / edit blanket, add rule

What's new in 2.0.0-alpha.34
- New console (/app): Sync monitor - devices online / offline / UPDATE needed, block / unblock, rejected events, EBS integration queue + retry
- New console: Reports - 9 Excel exports, daily exception report, overdue pallets (click opens the timeline), tag stock, tag history
- New console: Activity log - 7-day tiles, 10 filters, Excel export, by action / user / device
- New console: Audit log - with search
- New console: Customer reminders - email status, due / escalations, send now / force all, preview, email log
- Menus show only what the user's permissions allow (Monitor / Audit need report or audit rights)

What's new in 2.0.0-alpha.35
- The new console now opens at  http://<server>:8101/  (also /app/). The classic console stays at  http://<server>:8101/classic
  during the trial (user menu > "Open classic console"). To put the classic one back at /, add to site\appsettings.json:
  "AssetTrack": { "Console": "classic" }
- New console: Admin > Masters - plants, customers, transporters, pallet types, tag rolls; Excel template / current data / upload
  per master; delete (used masters become inactive); 🔒 Bench fields read-only; customer HHT pairing (QR) and API key
- New console: Admin > Dispatch Bench link - status, shared masters, settings (advanced folded away), pull now, test SQL, Bench trips
- New console: Admin > GCS inbox settings - shared FTP server, folder per plant, read now, drop a GCS file by hand
- New console: GCS · PDI match now complete - card list with match counts (live every 15 s), refresh match, request link
  (admin approves), unlink, reopen, remove from queue, link-request approvals
- Not moved: the old one-workbook "Import all masters" - use the Excel upload per master on the Masters page
- New: SET_DATABASE.bat - 4 questions (SQL Server, database, login, password), tests the connection, saves the settings,
  restarts only the AssetTrackNet site. Fresh install on a new empty SQL Server database is tested at SQL Server 2008 R2 level.
- Fixed: setup now installs the .NET 10 Hosting Bundle even when an older .NET hosting module is already on the server

What's new in 2.0.0-alpha.36
- Setup: Hosting Bundle download waits up to 30 minutes, uses the server's proxy, then retries with Windows BITS and curl
- Setup: a dotnet-hosting-win.exe placed in the setup folder is installed without any download
- Setup: if the download still fails but IIS already has a .NET module and the .NET 10 runtime is on the server, setup carries on

What's new in 2.0.0-alpha.37
- Fixed: setup tried to download the .NET Hosting Bundle again although it was already installed.
  Now: IIS .NET module + .NET 10 on the server = "already installed", nothing is downloaded.

What's new in 2.0.0-alpha.38
- Fixed: when the AssetTrackNet IIS site was made by an older setup folder (e.g. alpha.1), the site kept pointing at that
  old folder (HTTP Error 500.19, 0x80070003 "Cannot read configuration file"). Setup now always points the site at the
  folder it runs from.

What's new in 2.0.0-alpha.39
- Fixed: first admin sign-in message pointed to http://localhost:8001 (old port) - now shows this server's own port (8101)
- Fixed: on the server PC, opening the server by its own name / IP (e.g. http://aischnawip2:8101) now counts as "on the server"

What's new in 2.0.0-alpha.40
- HHT app APK included (folder apk). Setup puts it in site\apk - each HHT: Settings > Update app installs it from this server
- Fixed: the HHT setup QR (sign-in page > HHT setup QR) listed ports 80 / 8001-8003, not 8101 where this server runs.
  It now lists the port the server really answers on (also in the customer HHT pairing QR)
- HHT 2.24.0: also tries port 8101 when only the server name is typed

What's new in 2.0.0-alpha.41  -  moving to the pallet QR slowly
- Pallets without a QR label are tracked by the PALLET NO on their pallet card (e.g. RW2336). Any of the 3 card codes works.
  Numbers repeat across plants, so a card pallet is "plant + number" (AAC-RW2336). Format: 1-4 letters + 1-6 digits.
- Card scans accepted at FGWH receipt (Production -> FGWH and FGWH moves) and at dock loading. A new number creates the pallet
  as "waiting" - console: Masters > New pallets. Plant and type are filled in automatically (type = letters of the number,
  e.g. RW, when that type exists; otherwise the central default type) and can be changed before Confirm. Typing slips
  (RW23360 next to RW2336) are flagged; Reject (with a reason) closes them.
- The first scan of a pallet's QR label anywhere (AIS-AAC-RW-02336-...) binds it to card pallet RW2336 - automatic, no extra step.
  From then on it is LOCKED: at the dock, a pallet card and a QR of different pallets is refused as MISMATCH.
  Only an admin can unbind (Pallets > Unbind, reason logged).
- HHT "Tag a pallet" (Yard): scan the QR, then the pallet card - for pallets whose label number does not match the card.
- Pallet types: tick "Default type" on one type (Masters > Pallet types) - the central default for new card pallets.
- Report "QR migration": per plant, QR tracked / card only / waiting, and the % QR tracked - the weekly progress number.
- Database: 4 columns added to pallets and 1 to pallet_types automatically at start (nothing removed or changed).
