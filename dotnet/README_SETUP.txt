AIS AssetTrack - .NET 10 edition - app server setup                         Developed by RYZ Systems
=====================================================================================================
Version 2.0.0-alpha.29 (current web console served by the .NET server)

1. Unzip this package on the app server, e.g.  D:\AssetTrack_NET
2. Right-click  SETUP_ASSETTRACK_NET.bat  > "Run as administrator". It does everything:
   [1] installs Microsoft .NET 10 SDK + Hosting Bundle (first time only, needs internet, ~300 MB)
   [2] runs the checks  (first time downloads libraries from nuget.org)
   [3] builds the app   (only .dll files - no EXE)
   [4] makes / updates IIS site "AssetTrackNet" on port 8101 in the folder  site\  (firewall opened)
   [5] checks  http://localhost:8101/api/v1/health  and opens it
3. New version: unzip the new package over the same folder and run SETUP_ASSETTRACK_NET.bat again.
   site\pallet.db, site\secret.key and site\appsettings.json are always kept.

If a step stops, send a screenshot of the window to RYZ Systems.
If downloads are blocked, ask IT to allow aka.ms, download.visualstudio.microsoft.com and api.nuget.org for this server.

What's new in 2.0.0-alpha.29
- The web console (same pages as today) now opens from the .NET server:  http://<server>:8101/
- Fixed: web console sign-in was refused on .NET ("app too old") - now same as the Python server
- Header shows the integration mode (STUB / OFF / LIVE); footer credit "Developed by RYZ Systems"
