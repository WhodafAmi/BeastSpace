# Сборка, подпись и архив для переноса: powershell -ExecutionPolicy Bypass -File packaging\release.ps1
# -TestVersion и -Dist нужны только для проверки обновления.
param([string]$TestVersion, [string]$Dist)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dist = if ($Dist) { $Dist } else { Join-Path $root 'dist' }
$version = ([xml](Get-Content (Join-Path $root 'src\BeastSpace\BeastSpace.csproj'))).SelectSingleNode('//Version').InnerText
if ($TestVersion) { $version = $TestVersion }
# У каждой версии своя папка: прошлая может быть запущена.
$build = Join-Path $dist $version
$dotnet = Join-Path $env:USERPROFILE '.dotnet-sdk\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

& $dotnet publish (Join-Path $root 'src\BeastSpace') -c Release -o $build --nologo "-p:Version=$version"
if ($LASTEXITCODE) { throw 'Сборка не удалась.' }

# Ключ неэкспортируемый и живёт только в хранилище этого пользователя: в репозиторий и архив попадает лишь .cer.
$subject = 'CN=BeastSpace Self-Signed'
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } | Sort-Object NotAfter | Select-Object -Last 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\CurrentUser\My -KeyExportPolicy NonExportable `
        -KeyLength 3072 -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(5) -TextExtension '2.5.29.19={critical}{text}ca=false'
}

# По этому сертификату установленные копии проверяют обновления: с другим ключом они новую версию не примут.
$known = New-Object Security.Cryptography.X509Certificates.X509Certificate2 (Join-Path $PSScriptRoot 'update.cer')
if ($known.Thumbprint -ne $cert.Thumbprint) { throw 'Ключ подписи не совпадает с packaging\update.cer.' }

$exe = Join-Path $build 'BeastSpace.exe'
$signature = Set-AuthenticodeSignature -FilePath $exe -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
if ($signature.SignerCertificate.Thumbprint -ne $cert.Thumbprint -or -not $signature.TimeStamperCertificate) { throw "Подпись не поставлена: $($signature.StatusMessage)" }

$hash = (Get-FileHash $exe -Algorithm SHA256).Hash
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
$proof = $key.SignData([Text.Encoding]::ASCII.GetBytes("BeastSpace|$version|$hash"), [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
$manifest = @{ version = $version; sha256 = $hash; signature = [Convert]::ToBase64String($proof) } | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $build 'update.json'), $manifest)

$package = Join-Path $dist 'package'
if (Test-Path $package) { Remove-Item $package -Recurse -Force }
New-Item -ItemType Directory $package | Out-Null
Copy-Item $exe $package
[IO.File]::WriteAllBytes((Join-Path $package 'BeastSpace.cer'), $cert.Export('Cert'))
foreach ($file in 'setup.cmd', 'remove-certificate.cmd', 'README.txt') {
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $file)).Replace('{THUMBPRINT}', $cert.Thumbprint) -replace "`r?`n", "`r`n"
    # cmd не понимает BOM, а Блокноту он нужен.
    [IO.File]::WriteAllText((Join-Path $package $file), $text, (New-Object Text.UTF8Encoding($file -eq 'README.txt')))
}

$zip = Join-Path $dist "BeastSpace-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zip
Remove-Item $package -Recurse -Force
"Архив: $zip"
"Отпечаток: $($cert.Thumbprint)"
