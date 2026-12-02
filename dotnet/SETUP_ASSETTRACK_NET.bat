@echo off
setlocal EnableExtensions
rem =====================================================================================================
rem  AIS AssetTrack (.NET 10) - ONE click: install .NET 10 (first time) > check > build > IIS site > open
rem  Right-click > "Run as administrator" on the app server. Run it again for every new version.
rem  Developed by RYZ Systems
rem =====================================================================================================
title AIS AssetTrack .NET setup - RYZ Systems
set "SRC=%~dp0"
set "SITE=%~dp0site"
set "POOL=AssetTrackNet"
set "PORT=8101"
set "APPCMD=%windir%\system32\inetsrv\appcmd.exe"
set "T=%TEMP%\ais_dotnet"
set "PATH=%PATH%;C:\Program Files\dotnet"

net session >nul 2>&1 || (echo. & echo Please right-click SETUP_ASSETTRACK_NET.bat and choose "Run as administrator". & pause & exit /b 1)
if not exist "%APPCMD%" (echo IIS is not installed on this server - ask IT to enable IIS first. & pause & exit /b 1)
if not exist "%T%" mkdir "%T%"

echo.
echo [1/5] .NET 10 SDK and Hosting Bundle
dotnet --list-sdks 2>nul | findstr /b "10." >nul
if errorlevel 1 (
  echo       downloading .NET 10 SDK ...
  powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -UseBasicParsing 'https://aka.ms/dotnet/10.0/dotnet-sdk-win-x64.exe' -OutFile '%T%\sdk.exe'" || goto :neterr
  echo       installing .NET 10 SDK - please wait ...
  "%T%\sdk.exe" /install /quiet /norestart || (echo SDK install failed & pause & exit /b 1)
) else (echo       SDK already installed)
REM install the .NET 10 Hosting Bundle once, even when an older .NET hosting module is already on the server (other IIS apps keep theirs)
if not exist "%ProgramData%\AIS_AssetTrack\hosting10.done" (
  echo       downloading .NET 10 Hosting Bundle ...
  powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -UseBasicParsing 'https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe' -OutFile '%T%\hosting.exe'" || goto :neterr
  echo       installing .NET 10 Hosting Bundle - please wait ...
  "%T%\hosting.exe" /install /quiet /norestart || (echo Hosting Bundle install failed & pause & exit /b 1)
  echo       restarting IIS once so it loads the new module - every IIS site pauses for a few seconds
  iisreset >nul
  if not exist "%ProgramData%\AIS_AssetTrack" mkdir "%ProgramData%\AIS_AssetTrack"
  echo done> "%ProgramData%\AIS_AssetTrack\hosting10.done"
) else (echo       Hosting Bundle already installed)

echo.
echo [2/5] Checks (tests) - first time downloads libraries from nuget.org
cd /d "%SRC%"
dotnet test tests\AssetTrack.Tests -c Release --nologo -v q || (echo. & echo CHECKS FAILED - send this screen to RYZ Systems & pause & exit /b 1)

echo.
echo [3/5] Build
if exist "%T%\publish" rmdir /s /q "%T%\publish"
dotnet publish src\AssetTrack.Api -c Release -o "%T%\publish" --nologo -v q || (echo BUILD FAILED & pause & exit /b 1)

echo.
echo [4/5] IIS site %POOL% on port %PORT% (your data files are kept)
"%APPCMD%" list apppool /name:%POOL% >nul 2>&1 || "%APPCMD%" add apppool /name:%POOL% /managedRuntimeVersion:"" >nul
"%APPCMD%" stop apppool /apppool.name:%POOL% >nul 2>&1
timeout /t 3 /nobreak >nul
if not exist "%SITE%" mkdir "%SITE%"
robocopy "%T%\publish" "%SITE%" /E /NFL /NDL /NJH /NJS /NP /XF pallet.db pallet.db-* secret.key appsettings.json >nul
if not exist "%SITE%\appsettings.json" copy /y "%T%\publish\appsettings.json" "%SITE%\appsettings.json" >nul
icacls "%SITE%" /grant "IIS AppPool\%POOL%":(OI)(CI)M /T /Q >nul
"%APPCMD%" list site /name:%POOL% >nul 2>&1 || "%APPCMD%" add site /name:%POOL% /physicalPath:"%SITE%" /bindings:http/*:%PORT%: >nul
"%APPCMD%" set app "%POOL%/" /applicationPool:%POOL% >nul
"%APPCMD%" start apppool /apppool.name:%POOL% >nul 2>&1
"%APPCMD%" start site /site.name:%POOL% >nul 2>&1
netsh advfirewall firewall show rule name="AIS AssetTrack NET %PORT%" >nul 2>&1 || netsh advfirewall firewall add rule name="AIS AssetTrack NET %PORT%" dir=in action=allow protocol=TCP localport=%PORT% >nul

echo.
echo [5/5] Health check
timeout /t 5 /nobreak >nul
powershell -NoProfile -Command "try { (Invoke-WebRequest -UseBasicParsing http://localhost:%PORT%/api/v1/health).Content } catch { 'NOT RESPONDING: ' + $_.Exception.Message }"
echo.
echo DONE.  Site folder: %SITE%
echo        Open  http://localhost:%PORT%/api/v1/health   (first sign-in admin / Admin@123 on this server)
start "" http://localhost:%PORT%/api/v1/health
pause
exit /b 0

:neterr
echo Download failed - this server cannot reach aka.ms / download.visualstudio.microsoft.com.
echo Ask IT to allow it, or install the .NET 10 SDK and Hosting Bundle from https://dotnet.microsoft.com/download/dotnet/10.0
pause
exit /b 1
