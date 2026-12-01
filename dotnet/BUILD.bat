@echo off
rem AIS AssetTrack (.NET 10) - build on the app server. Developed by RYZ Systems
rem Needs: .NET 10 SDK installed, and internet access to nuget.org (first build only).
cd /d "%~dp0"
where dotnet >nul 2>&1 || (echo .NET SDK not found - install the .NET 10 SDK first, see README_BUILD.txt & pause & exit /b 1)
echo === Checking (tests) ===
dotnet test tests\AssetTrack.Tests -c Release || (echo TESTS FAILED - send the screen to RYZ Systems & pause & exit /b 1)
echo === Building the IIS package ===
dotnet publish src\AssetTrack.Api -c Release -o publish || (echo BUILD FAILED & pause & exit /b 1)
echo.
echo DONE - IIS package is in: %~dp0publish
echo Next: README_BUILD.txt step 4 (IIS site)
pause
