# Архив временного доступа к тестовому ноуту: powershell -ExecutionPolicy Bypass -File packaging\access\build.ps1 -Ip <адрес этого ПК>
param([Parameter(Mandatory)][string]$Ip)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$dist = Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'dist'
$url = 'https://github.com/PowerShell/Win32-OpenSSH/releases/download/10.4.0.0p1-Preview/OpenSSH-Win64.zip'
$hash = 'B67FF8BECD203502190EC42AC7787C24C2CD3325ED7700485FE7A1C83D2A7957'
$key = Join-Path $env:USERPROFILE '.ssh\beast_laptop_ed25519'

New-Item -ItemType Directory $dist -Force | Out-Null
$work = Join-Path $dist 'access'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory "$work\package\bin" | Out-Null
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
Invoke-WebRequest $url -OutFile "$work\ssh.zip" -UseBasicParsing
if ((Get-FileHash "$work\ssh.zip").Hash -ne $hash) { throw 'Контрольная сумма OpenSSH не совпала.' }
Expand-Archive "$work\ssh.zip" "$work\ssh"
Get-ChildItem "$work\ssh" -Recurse -File | Where-Object { $_.Name -match '^(sshd.*|sftp-server|ssh-keygen|ssh-shellhost)\.exe$|\.dll$|^LICENSE' } | Copy-Item -Destination "$work\package\bin"

if (-not (Test-Path $key)) { cmd /c "ssh-keygen -q -t ed25519 -N `"`" -C beast-test -f `"$key`"" }
Copy-Item "$key.pub" "$work\package\allowed-key.pub"
[IO.File]::WriteAllText("$work\package\allowed-ip.txt", $Ip)
Copy-Item "$PSScriptRoot\access.ps1", "$PSScriptRoot\access-on.cmd", "$PSScriptRoot\access-off.cmd" "$work\package"
$readme = [IO.File]::ReadAllText("$PSScriptRoot\README.txt").Replace('{IP}', $Ip) -replace "`r?`n", "`r`n"
[IO.File]::WriteAllText("$work\package\README.txt", $readme, (New-Object Text.UTF8Encoding($true)))

$zip = Join-Path $dist 'BeastAccess.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$work\package\*" -DestinationPath $zip
Remove-Item $work -Recurse -Force
$zip
