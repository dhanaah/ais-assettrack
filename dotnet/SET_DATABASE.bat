@echo off
REM AIS AssetTrack .NET - point the server at its SQL Server database. Developed by RYZ Systems
REM Asks 4 questions, writes site\appsettings.json (a copy of the old one is kept), restarts only the AssetTrackNet site.
setlocal
set "SITE=%~dp0site"
set "POOL=AssetTrackNet"
net session >nul 2>&1 || (echo. & echo Please right-click SET_DATABASE.bat and choose "Run as administrator". & pause & exit /b 1)
if not exist "%SITE%\appsettings.json" (echo Run SETUP_ASSETTRACK_NET.bat first. & pause & exit /b 1)

echo.
echo  AIS AssetTrack - database settings
echo  ----------------------------------
echo  Use a NEW, EMPTY database (e.g. AssetTrackDB). AssetTrack makes its tables there by itself.
echo  It never changes a database that already has tables of another program.
echo.
set /p "SQLSRV=SQL Server name            [AISCHNAWIP2]: "
if "%SQLSRV%"=="" set "SQLSRV=AISCHNAWIP2"
set /p "SQLDB=Database name               [AssetTrackDB]: "
if "%SQLDB%"=="" set "SQLDB=AssetTrackDB"
set /p "SQLUSER=SQL login (user)           : "
set /p "SQLPASS=SQL password               : "
if "%SQLUSER%"=="" (echo SQL login is needed. & pause & exit /b 1)

copy /y "%SITE%\appsettings.json" "%SITE%\appsettings.before_sql.json" >nul
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$f='%SITE%\appsettings.json'; $j=Get-Content $f -Raw | ConvertFrom-Json;" ^
 "$cs='Server=' + $env:SQLSRV + ';Database=' + $env:SQLDB + ';User Id=' + $env:SQLUSER + ';Password=' + $env:SQLPASS + ';Encrypt=False;TrustServerCertificate=True';" ^
 "$j.ConnectionStrings.AssetTrack=$cs; $j.Database.Provider='SqlServer';" ^
 "$j | ConvertTo-Json -Depth 10 | Set-Content $f -Encoding UTF8" || (echo Could not write appsettings.json & pause & exit /b 1)

echo.
echo  Testing the connection ...
powershell -NoProfile -Command ^
 "$c=New-Object System.Data.SqlClient.SqlConnection('Server=' + $env:SQLSRV + ';Database=master;User Id=' + $env:SQLUSER + ';Password=' + $env:SQLPASS + ';Connect Timeout=10');" ^
 "try { $c.Open(); $k=$c.CreateCommand(); $k.CommandText=\"SELECT CASE WHEN DB_ID('\" + $env:SQLDB + \"') IS NULL THEN 'NEW' ELSE 'EXISTS' END\"; $r=$k.ExecuteScalar(); $c.Close();" ^
 "  if ($r -eq 'NEW') { Write-Host '  connected - database' $env:SQLDB 'does not exist yet: AssetTrack will create it (the login needs the dbcreator right; otherwise create an empty database in SSMS first)' }" ^
 "  else { Write-Host '  connected - database' $env:SQLDB 'found' } } catch { Write-Host '  CANNOT CONNECT:' $_.Exception.Message; exit 1 }" || (echo. & echo Check server name, login and password, then run SET_DATABASE.bat again. & pause & exit /b 1)

echo.
echo  Restarting the AssetTrackNet site (other IIS sites are not touched) ...
"%windir%\system32\inetsrv\appcmd.exe" recycle apppool /apppool.name:%POOL% >nul 2>&1
timeout /t 8 /nobreak >nul
powershell -NoProfile -Command "try { $h=Invoke-RestMethod http://localhost:8101/api/v1/health -TimeoutSec 60; Write-Host '  health:' $h.db '- version' $h.version } catch { Write-Host '  server not answering yet - open http://localhost:8101/api/v1/health in a minute' }"
echo.
echo  DONE. First sign-in: admin / Admin@123 (you set a new password at once).
echo  The old settings are kept in site\appsettings.before_sql.json
pause
