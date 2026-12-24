@echo off
chcp 65001 >nul
set "SELF=%~f0"
fltmc >nul 2>&1 || (powershell -NoProfile -Command "Start-Process -Verb RunAs -FilePath $env:SELF" & exit /b)
cd /d "%~dp0"
certutil -addstore -f Root "%~dp0BeastSpace.cer" >nul || (echo Не удалось добавить сертификат. & goto end)
powershell -NoProfile -Command "Get-ChildItem -LiteralPath $PWD.Path -File | Unblock-File; $s = Get-AuthenticodeSignature -LiteralPath (Join-Path $PWD.Path 'BeastSpace.exe'); if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Thumbprint -ne '{THUMBPRINT}') { exit 1 }"
if errorlevel 1 (echo Подпись BeastSpace.exe не прошла проверку: файл повреждён или изменён. Не запускайте его. & goto end)
echo Готово: подпись BeastSpace.exe доверенная. Можно запускать BeastSpace.exe.
for /f "tokens=3" %%v in ('reg query HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy /v VerifiedAndReputablePolicyState 2^>nul ^| %SystemRoot%\System32\find.exe "REG_DWORD"') do if "%%v"=="0x1" (
  echo.
  echo ВНИМАНИЕ: на этом ноутбуке включён Smart App Control. Свой сертификат он не признаёт и может заблокировать запуск.
)
:end
if not "%~1"=="/quiet" pause
