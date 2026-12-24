@echo off
set "SELF=%~f0"
fltmc >nul 2>&1 || (powershell -NoProfile -Command "Start-Process -Verb RunAs -FilePath $env:SELF" & exit /b)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0access.ps1" -Off
pause
