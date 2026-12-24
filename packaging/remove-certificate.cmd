@echo off
chcp 65001 >nul
set "SELF=%~f0"
fltmc >nul 2>&1 || (powershell -NoProfile -Command "Start-Process -Verb RunAs -FilePath $env:SELF" & exit /b)
certutil -delstore Root {THUMBPRINT} >nul && (echo Сертификат BeastSpace удалён из доверенных.) || (echo Сертификат не найден или не удалён.)
if not "%~1"=="/quiet" pause
