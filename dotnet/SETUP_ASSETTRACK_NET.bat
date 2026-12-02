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
REM Hosting Bundle: already there when IIS has the .NET hosting module and .NET 10 is on the server - then nothing is downloaded
set "HAVEHB="
if exist "%ProgramData%\AIS_AssetTrack\hosting10.done" set "HAVEHB=1"
reg query "HKLM\SOFTWARE\Microsoft\IIS Extensions\IIS AspNetCore Module V2" >nul 2>&1 && dotnet --list-runtimes 2>nul | findstr /c:"Microsoft.AspNetCore.App 10." >nul && set "HAVEHB=1"
ver >nul
if defined HAVEHB (echo       Hosting Bundle already installed) else (call :hosting)
if errorlevel 1 exit /b 1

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
REM HHT app: the APK in this package goes to site\apk - the HHT "Update app" downloads it from here (older APKs kept)
if exist "%SRC%apk\*.apk" robocopy "%SRC%apk" "%SITE%\apk" *.apk /NFL /NDL /NJH /NJS /NP >nul
icacls "%SITE%" /grant "IIS AppPool\%POOL%":(OI)(CI)M /T /Q >nul
"%APPCMD%" list site /name:%POOL% >nul 2>&1 || "%APPCMD%" add site /name:%POOL% /physicalPath:"%SITE%" /bindings:http/*:%PORT%: >nul
REM the site always points at THIS folder (an older setup folder may have made the site, or been deleted)
"%APPCMD%" set vdir "%POOL%/" /physicalPath:"%SITE%" >nul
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

:hosting
set "HB=%T%\hosting.exe"
if exist "%SRC%dotnet-hosting-win.exe" (
  echo       using dotnet-hosting-win.exe from this folder - no download
  copy /y "%SRC%dotnet-hosting-win.exe" "%HB%" >nul
  goto :hb_install
)
echo       downloading .NET 10 Hosting Bundle - about 100 MB, can take several minutes on a slow line ...
del "%HB%" >nul 2>&1
powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol='Tls12'; [Net.WebRequest]::DefaultWebProxy.Credentials=[Net.CredentialCache]::DefaultCredentials; Invoke-WebRequest -UseBasicParsing -TimeoutSec 1800 'https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe' -OutFile '%HB%'" >nul 2>&1
if exist "%HB%" goto :hb_install
echo       first try failed - trying again with Windows BITS ...
powershell -NoProfile -Command "Start-BitsTransfer -Source 'https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe' -Destination '%HB%'" >nul 2>&1
if exist "%HB%" goto :hb_install
echo       trying again with curl ...
curl.exe -L --retry 3 --max-time 1800 -o "%HB%" "https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe" >nul 2>&1
if exist "%HB%" goto :hb_install
REM no download: carry on when IIS already has a .NET hosting module and the .NET 10 runtime is here (it came with the SDK)
reg query "HKLM\SOFTWARE\Microsoft\IIS Extensions\IIS AspNetCore Module V2" >nul 2>&1 || goto :hb_fail
dotnet --list-runtimes 2>nul | findstr /c:"Microsoft.AspNetCore.App 10." >nul || goto :hb_fail
echo.
echo       NOTE: the .NET 10 Hosting Bundle could not be downloaded, but this server already has an IIS .NET module
echo       and the .NET 10 runtime - setup carries on. Install the Hosting Bundle later when convenient:
echo       copy dotnet-hosting-win.exe into this folder and run this setup again.
echo.
exit /b 0
:hb_install
echo       installing .NET 10 Hosting Bundle - please wait ...
"%HB%" /install /quiet /norestart || (echo Hosting Bundle install failed & pause & exit /b 1)
echo       restarting IIS once so it loads the new module - every IIS site pauses for a few seconds
iisreset >nul
if not exist "%ProgramData%\AIS_AssetTrack" mkdir "%ProgramData%\AIS_AssetTrack"
echo done> "%ProgramData%\AIS_AssetTrack\hosting10.done"
exit /b 0
:hb_fail
echo.
echo  The .NET 10 Hosting Bundle could not be downloaded on this server.
echo  Easy way: on any PC with internet open  https://dotnet.microsoft.com/download/dotnet/10.0
echo  under "ASP.NET Core Runtime" - Windows, click "Hosting Bundle", save the file as  dotnet-hosting-win.exe
echo  copy it into this folder and run SETUP_ASSETTRACK_NET.bat again.
echo  Or ask IT to allow aka.ms and builds.dotnet.microsoft.com for this server.
pause
exit /b 1

:neterr
echo Download failed - this server cannot reach aka.ms / download.visualstudio.microsoft.com.
echo Ask IT to allow it, or install the .NET 10 SDK and Hosting Bundle from https://dotnet.microsoft.com/download/dotnet/10.0
pause
exit /b 1
