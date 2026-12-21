@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "BACKEND_DIR=%SCRIPT_DIR%backend"
set "FRONTEND_DIR=%SCRIPT_DIR%frontend"

start "Backend" /D "%BACKEND_DIR%" cmd /k docker compose -f docker-compose.local.yml up
start "Frontend" /D "%FRONTEND_DIR%" cmd /k docker compose -f docker-compose.local.yml up

endlocal
