@echo off
rem Starts whatever is not running yet: Docker Desktop, StremHU Source and its subtitle helper, Tailscale, Jellyfin.
rem Safe to run any time; running services are left alone.
setlocal
title Jellyfin + StremHU
set "FAILED="
set "DOCKER=%ProgramFiles%\Docker\Docker\resources\bin\docker.exe"
set "TAILSCALE=%ProgramFiles%\Tailscale"
set "TRAY=%ProgramFiles%\Jellyfin\Server\jellyfin-windows-tray\Jellyfin.Windows.Tray.exe"

echo [1/4] Docker Desktop...
"%DOCKER%" info >nul 2>&1 && goto docker_ok
start "" "%ProgramFiles%\Docker\Docker\Docker Desktop.exe"
for /l %%i in (1,1,60) do (
    "%DOCKER%" info >nul 2>&1 && goto docker_ok
    ping -n 4 127.0.0.1 >nul
)
echo       ERROR: Docker did not start. Open Docker Desktop and check its message.
set "FAILED=1"
goto tailscale
:docker_ok
echo       OK

echo [2/4] StremHU Source and subtitles...
rem StremHU Source has to know this computer's current network address. Offline, the last one is kept.
set "IP="
for /f %%a in ('powershell -NoProfile -Command "(Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway } | Select-Object -First 1).IPv4Address[0].IPAddress" 2^>nul') do set "IP=%%a"
if not defined IP if not exist "%~dp0.env" set "IP=127.0.0.1"
if defined IP >"%~dp0.env" echo HOST_IP=%IP%
rem Docker restarts the containers by itself; starting them at the same moment collides on the port,
rem so give them a moment first. Compose then only touches what is missing, stopped or changed.
for /l %%i in (1,1,6) do (
    curl.exe -sk -m 5 -o nul https://127.0.0.1:7070/ && goto compose
    ping -n 3 127.0.0.1 >nul
)
:compose
"%DOCKER%" compose --progress quiet -f "%~dp0docker-compose.yaml" up -d
if errorlevel 1 set "FAILED=1"
for /l %%i in (1,1,30) do (
    curl.exe -sk -m 5 -o nul https://127.0.0.1:7070/ && goto source_ok
    ping -n 3 127.0.0.1 >nul
)
echo       ERROR: no answer on port 7070. See: docker logs stremhu-source
set "FAILED=1"
goto tailscale
:source_ok
for /l %%i in (1,1,10) do (
    curl.exe -sf -m 5 -o nul http://127.0.0.1:7071/health && goto subtitles_ok
    ping -n 3 127.0.0.1 >nul
)
echo       WARNING: no nCore subtitles, playback works without them. See: docker logs stremhu-subtitles
goto tailscale
:subtitles_ok
echo       OK

:tailscale
echo [3/4] Tailscale (remote access only)...
"%TAILSCALE%\tailscale.exe" status >nul 2>&1 && goto tailscale_ok
start "" "%TAILSCALE%\tailscale-ipn.exe"
for /l %%i in (1,1,10) do (
    "%TAILSCALE%\tailscale.exe" status >nul 2>&1 && goto tailscale_ok
    ping -n 3 127.0.0.1 >nul
)
echo       WARNING: not connected. Connect from its tray icon; local playback works without it.
goto jellyfin
:tailscale_ok
echo       OK

:jellyfin
echo [4/4] Jellyfin...
tasklist /fi "imagename eq jellyfin.exe" | "%SystemRoot%\System32\find.exe" /i "jellyfin.exe" >nul || start "" "%TRAY%"
for /l %%i in (1,1,60) do (
    curl.exe -sf -m 5 -o nul http://127.0.0.1:8096/System/Info/Public && goto jellyfin_ok
    ping -n 3 127.0.0.1 >nul
)
echo       ERROR: no answer on port 8096. Log: %ProgramData%\Jellyfin\Server\log
set "FAILED=1"
goto done
:jellyfin_ok
echo       OK

:done
echo.
if defined FAILED (
    echo Something did not start, see above.
    pause
    exit /b 1
)
echo Everything is running: http://localhost:8096
ping -n 6 127.0.0.1 >nul
