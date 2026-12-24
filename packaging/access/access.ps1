# Временный доступ к ноуту с одного компьютера. -On включает, -Off убирает всё, что добавил -On.
param([switch]$On, [switch]$Off, [int]$Hours = 8, [int]$Port = 2222, [string]$Listen = '0.0.0.0')
$ErrorActionPreference = 'Stop'
$name = 'BeastAccess'
$home_ = Join-Path $env:ProgramData $name
$bin = Join-Path $home_ 'bin'
$data = Join-Path $home_ 'data'

function Remove-Access {
    Stop-ScheduledTask $name -ErrorAction SilentlyContinue
    # Открытые сеансы живут в отдельных процессах и без этого пережили бы сервер.
    Get-Process sshd, sshd-session, sshd-auth, sftp-server -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$bin\*" } | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    for ($i = 0; (Test-Path $home_) -and $i -lt 20; $i++) {
        Remove-Item $home_ -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $home_) { Start-Sleep -Milliseconds 250 }
    }
    if (Test-Path $home_) { throw "Не удалось удалить $home_" }
    # Автоотключение удаляет само себя последним.
    Get-ScheduledTask $name, "$name-Off" -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false
}

function Add-Access {
    $peer = (Get-Content (Join-Path $PSScriptRoot 'allowed-ip.txt') -Raw).Trim()
    $key = (Get-Content (Join-Path $PSScriptRoot 'allowed-key.pub') -Raw).Trim()
    $route = @(Find-NetRoute -RemoteIPAddress $peer)
    if ($Listen -ne '127.0.0.1' -and $route[1].NextHop -ne '0.0.0.0') { throw "Ноут не в одной сети с компьютером ${peer}: подключите его к тому же роутеру." }
    $address = $route[0].IPAddress
    $user = if ($env:USERDOMAIN -eq $env:COMPUTERNAME) { $env:USERNAME.ToLower() } else { "$env:USERDOMAIN\$env:USERNAME".ToLower() }

    Remove-Access
    New-Item -ItemType Directory $home_ | Out-Null
    # Файлы сервера не должны меняться обычными программами, а ключи — даже читаться.
    icacls $home_ /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /Q | Out-Null
    New-Item -ItemType Directory $data | Out-Null
    icacls $data /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /Q | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'bin') $bin -Recurse
    Copy-Item $PSCommandPath $home_
    Get-ChildItem $home_ -Recurse -File | Unblock-File
    foreach ($file in Get-ChildItem $bin -Filter *.exe) {
        $s = Get-AuthenticodeSignature $file.FullName
        if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw "Файл $($file.Name) не подписан Microsoft." }
    }

    $hostKey = Join-Path $data 'host_ed25519'
    cmd /c "`"$bin\ssh-keygen.exe`" -q -t ed25519 -N `"`" -C $name -f `"$hostKey`""
    if ($LASTEXITCODE) { throw 'Не удалось создать ключ сервера.' }
    [IO.File]::WriteAllText("$data\authorized_keys", "restrict,pty,from=`"$peer`" $key`n")
    $root = $home_.Replace('\', '/')
    [IO.File]::WriteAllText("$data\sshd_config", @"
Port $Port
ListenAddress $Listen
HostKey $root/data/host_ed25519
PidFile none
AuthorizedKeysFile $root/data/authorized_keys
AuthenticationMethods publickey
PasswordAuthentication no
KbdInteractiveAuthentication no
AllowUsers "$user"
AllowTcpForwarding no
AllowAgentForwarding no
X11Forwarding no
PermitTunnel no
MaxAuthTries 3
Subsystem sftp $root/bin/sftp-server.exe
"@)
    # ssh-keygen даёт права на ключ ещё и текущему пользователю, а sshd такой ключ не принимает.
    icacls "$data\*" /reset /Q | Out-Null
    icacls $home_ /setowner '*S-1-5-32-544' /T /Q | Out-Null
    & "$bin\sshd.exe" -t -f "$data\sshd_config"
    if ($LASTEXITCODE) { throw 'Настройки сервера не прошли проверку.' }

    # Сначала автоотключение, потом сам доступ. У задачи сервера нет расписания: после перезагрузки доступ закрыт.
    # Задача, а не служба: службой sshd заводит свои ключи и настройки в ProgramData\ssh.
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$home_\access.ps1`" -Off" -WorkingDirectory $env:SystemRoot
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask "$name-Off" -Action $action -Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddHours($Hours)) -Settings $settings -User 'SYSTEM' -RunLevel Highest | Out-Null
    New-NetFirewallRule -Name $name -DisplayName 'BeastSpace: временный доступ' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -RemoteAddress $peer -Program "$bin\sshd.exe" | Out-Null
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours $Hours)
    Register-ScheduledTask $name -Action (New-ScheduledTaskAction -Execute "$bin\sshd.exe" -Argument "-D -f `"$data\sshd_config`"") -Settings $settings -User 'SYSTEM' -RunLevel Highest | Out-Null
    Start-ScheduledTask $name
    for ($i = 0; -not (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue); $i++) {
        if ($i -ge 40) { throw 'Сервер доступа не запустился.' }
        Start-Sleep -Milliseconds 250
    }

    $fingerprint = (& "$bin\ssh-keygen.exe" -lf "$hostKey.pub").Split(' ')[1]
    $line = "BEAST $user@$address $Port $fingerprint"
    try { Set-Clipboard $line } catch { }
    Write-Host "`nДоступ включён только для $peer, до $((Get-Date).AddHours($Hours).ToString('dd.MM HH:mm')) или до перезагрузки." -ForegroundColor Green
    Write-Host "Отправьте в чат эту строку (она уже в буфере обмена):`n"
    Write-Host "  $line`n" -ForegroundColor Cyan
    Write-Host 'Закрыть доступ раньше: access-off.cmd'
}

try {
    if ($On) { try { Add-Access } catch { $e = $_; try { Remove-Access } catch { }; throw $e } }
    elseif ($Off) { Remove-Access; Write-Host 'Доступ закрыт, всё добавленное удалено.' -ForegroundColor Green }
}
catch { Write-Host "ОШИБКА: $($_.Exception.Message)" -ForegroundColor Red; exit 1 }
