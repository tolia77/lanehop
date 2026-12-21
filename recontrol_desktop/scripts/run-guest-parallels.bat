@echo off
rem scripts\run-guest-parallels.bat
rem Run the desktop client inside a Parallels Windows VM against the backend on the Mac host.
rem
rem 1. On the Mac, publish a self-contained win-x64 build (runs on Windows ARM via emulation
rem    and matches the x64 FFmpeg DLLs):
rem      dotnet publish ReControl.Desktop/ReControl.Desktop.csproj -c Release -r win-x64 --self-contained -o publish-win
rem 2. On the Mac, start the backend (port 3003) and frontend (port 5175), e.g. with
rem      docker compose -f docker-compose.local.yml up
rem    in recontrol_backend and recontrol_frontend - both already bind all interfaces.
rem 3. In the VM, run this file straight from the Parallels shared folder, e.g.
rem      \\Mac\Home\PROGRAMMING\ReControl\recontrol_desktop\scripts\run-guest-parallels.bat
rem
rem Defaults can be overridden by setting these before calling the script:
rem   HOST_IP=10.211.55.2  (the Mac on the Parallels shared network)
rem   HOST_PORT=3003  FRONTEND_PORT=5175  LOG_LEVEL=debug
setlocal

if not defined HOST_IP set "HOST_IP=10.211.55.2"
if not defined HOST_PORT set "HOST_PORT=3003"
if not defined FRONTEND_PORT set "FRONTEND_PORT=5175"
if not defined LOG_LEVEL set "LOG_LEVEL=debug"

set "APP_EXE=%~dp0..\publish-win\ReControl.Desktop.exe"
if not exist "%APP_EXE%" (
    echo ReControl.Desktop.exe not found at:
    echo   %APP_EXE%
    echo Publish it on the Mac first - see the comment at the top of this script.
    pause
    exit /b 1
)

set "API_BASE_URL=http://%HOST_IP%:%HOST_PORT%"
set "WS_URL=ws://%HOST_IP%:%HOST_PORT%/cable"
set "FRONTEND_URL=http://%HOST_IP%:%FRONTEND_PORT%"
set "ENABLE_FAKE_AUDIO=false"

echo Backend:  %API_BASE_URL%
echo Frontend: %FRONTEND_URL%
echo Fake audio: %ENABLE_FAKE_AUDIO%
echo Running:  %APP_EXE%
echo.

"%APP_EXE%"

echo.
echo Exit code: %ERRORLEVEL%
pause
