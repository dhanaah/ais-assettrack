@echo off
rem AIS AssetTrack (.NET 10) - one-time setup of the app server. Developed by RYZ Systems
rem Installs Microsoft's official, signed .NET 10 SDK (build tool) and .NET 10 Hosting Bundle (lets IIS run the app),
rem then restarts IIS. Right-click > "Run as administrator". Needs internet (about 300 MB).
net session >nul 2>&1 || (echo Please right-click INSTALL_DOTNET.bat and choose "Run as administrator". & pause & exit /b 1)
set "T=%TEMP%\ais_dotnet"
if not exist "%T%" mkdir "%T%"

where dotnet >nul 2>&1 && dotnet --list-sdks | findstr /b "10." >nul && (echo .NET 10 SDK already installed.) || (
  echo === Downloading .NET 10 SDK ===
  powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -UseBasicParsing 'https://aka.ms/dotnet/10.0/dotnet-sdk-win-x64.exe' -OutFile '%T%\sdk.exe'" || goto :neterr
  echo === Installing .NET 10 SDK - please wait ===
  "%T%\sdk.exe" /install /quiet /norestart || (echo SDK install failed & pause & exit /b 1)
)

echo === Downloading .NET 10 Hosting Bundle (for IIS) ===
powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -UseBasicParsing 'https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe' -OutFile '%T%\hosting.exe'" || goto :neterr
echo === Installing .NET 10 Hosting Bundle - please wait ===
"%T%\hosting.exe" /install /quiet /norestart || (echo Hosting Bundle install failed & pause & exit /b 1)

echo === Restarting IIS ===
iisreset
set "PATH=%PATH%;C:\Program Files\dotnet"
echo.
dotnet --version
echo DONE - .NET 10 is ready. Next: double-click BUILD.bat
pause
exit /b 0

:neterr
echo Download failed - this server cannot reach aka.ms / download.visualstudio.microsoft.com.
echo Ask IT to allow it, or download the two installers on another PC from
echo https://dotnet.microsoft.com/download/dotnet/10.0 and run them here.
pause
exit /b 1
