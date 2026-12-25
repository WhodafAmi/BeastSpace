# Сборка и подпись приложения для Android: powershell -ExecutionPolicy Bypass -File packaging\android.ps1
# Нужны: workload android для .NET, Android SDK и JDK 17.
param([string]$Sdk = $(if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:USERPROFILE 'android-sdk' }), [string]$Jdk = $env:JAVA_HOME)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $root 'src\BeastSpace\BeastSpace.csproj'))).SelectSingleNode('//Version').InnerText
$dotnet = Join-Path $env:USERPROFILE '.dotnet-sdk\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }
if (-not $Jdk) { $Jdk = Get-ChildItem "$env:ProgramFiles\Microsoft\jdk-17*" -Directory | Sort-Object Name | Select-Object -Last 1 -ExpandProperty FullName }
foreach ($need in $Sdk, $Jdk) { if (-not $need -or -not (Test-Path $need)) { throw 'Не найден Android SDK или JDK 17: укажите -Sdk и -Jdk.' } }

# Ключ живёт вне репозитория. Без него нельзя выпустить обновление, которое встанет поверх старой версии: храните копию папки.
$keys = Join-Path $env:USERPROFILE '.beastspace'
$store = Join-Path $keys 'android.keystore'
$secret = Join-Path $keys 'android.pass'
if (-not (Test-Path $store)) {
    New-Item -ItemType Directory -Force $keys | Out-Null
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    # Две одинаковые строки: apksigner берёт пароль хранилища из первой, а пароль ключа — из второй.
    $word = [Convert]::ToBase64String($bytes) -replace '[+/=]', 'x'
    [IO.File]::WriteAllText($secret, "$word`n$word`n")
    # Папку с ключом читает только её владелец.
    & icacls $keys /inheritance:r /grant:r "$($env:USERNAME):(OI)(CI)F" | Out-Null
    $ErrorActionPreference = 'Continue'
    & "$Jdk\bin\keytool.exe" -genkeypair -keystore $store -storetype PKCS12 -alias beastspace -keyalg RSA -keysize 3072 -validity 12000 -dname 'CN=BeastSpace' -storepass:file $secret 2>$null
    $ErrorActionPreference = 'Stop'
    if ($LASTEXITCODE) { throw 'Ключ не создан.' }
}

$built = Join-Path $root 'src\BeastSpace.Android\bin\Release\net10.0-android\android-arm64\io.github.whodafami.beastspace-Signed.apk'
# Иначе после сорванной подписи сборка сочла бы готовым недоделанный файл.
if (Test-Path $built) { Remove-Item $built }
& $dotnet build (Join-Path $root 'src\BeastSpace.Android') -c Release --nologo -v q '-p:RuntimeIdentifier=android-arm64' "-p:AndroidSdkDirectory=$Sdk" "-p:JavaSdkDirectory=$Jdk" `
    '-p:AndroidKeyStore=true' "-p:AndroidSigningKeyStore=$store" '-p:AndroidSigningKeyAlias=beastspace' "-p:AndroidSigningStorePass=file:$secret" "-p:AndroidSigningKeyPass=file:$secret"
if ($LASTEXITCODE) { throw 'Сборка не удалась.' }

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$apk = Join-Path $dist "BeastSpace-$version-android.apk"
Copy-Item $built $apk -Force
$tools = Get-ChildItem (Join-Path $Sdk 'build-tools') -Directory | Sort-Object { [version]($_.Name -replace '[^0-9.]', '') } | Select-Object -Last 1 -ExpandProperty FullName
$env:JAVA_HOME = $Jdk
$signer = & "$tools\apksigner.bat" verify --print-certs $apk
if ($LASTEXITCODE -or ($signer -join "`n") -notmatch 'CN=BeastSpace') { throw 'Подпись не та.' }
"Приложение: $apk"
$signer | Select-String 'SHA-256' | Select-Object -First 1
