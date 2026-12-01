AIS AssetTrack - .NET 10 edition - build and run on the app server          Developed by RYZ Systems
=====================================================================================================
Version 2.0.0-alpha.1 (Phase 1 start: sign-in, health, plants). NOT for live use yet - test only.
The Python AssetTrack server stays your live system.

1. ONE TIME - install on the app server (admin), from https://dotnet.microsoft.com/download/dotnet/10.0
   a) .NET 10 SDK (x64)        -> "SDK" column, "Windows x64 Installer"
   b) .NET 10 Hosting Bundle   -> "ASP.NET Core Runtime" column, "Hosting Bundle"
   Then restart IIS: Command Prompt as admin ->  iisreset
   Check: Command Prompt ->  dotnet --version   -> shows 10.0.x

2. Unzip this package to e.g.  D:\AssetTrack_NET\source

3. Double-click BUILD.bat
   - first build downloads libraries from nuget.org (internet needed once; about 2 minutes)
   - it runs the checks, then makes the folder  publish\  (no EXE inside - only .dll files)
   If nuget.org cannot be reached: ask IT to allow https://api.nuget.org for this server.

4. Test site in IIS (does not touch the live Python server):
   a) Copy the  publish  folder to  D:\AssetTrack_NET\site
   b) IIS Manager > Application Pools > Add: name AssetTrackNet, .NET CLR version "No Managed Code"
   c) Sites > Add Website: name AssetTrackNet, path D:\AssetTrack_NET\site, port 8101, pool AssetTrackNet
   d) Give the pool write access: site folder > Properties > Security > Edit > Add
      "IIS AppPool\AssetTrackNet" > tick Modify > OK
   e) Browse  http://localhost:8101/api/v1/health   -> {"app":"AIS AssetTrack", ... "db":"ok"}
   It starts with its own test database (pallet.db in the site folder); admin / Admin@123 (change on first sign-in).

5. Later phases: new source zip -> unzip over source -> BUILD.bat -> copy publish over site
   (keep site\pallet.db, site\secret.key and site\appsettings.json).
