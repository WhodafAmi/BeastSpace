# Публикует готовую сборку: создаёт публичный репозиторий при первом запуске, отправляет код и выпуск.
# Сначала packaging\release.ps1, packaging\android.ps1 и коммит. При первом запуске попросит войти в GitHub в браузере.
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$repo = 'WhodafAmi/BeastSpace'
$root = Split-Path $PSScriptRoot
Set-Location $root
$gh = Join-Path $env:USERPROFILE '.gh-cli\bin\gh.exe'
if (-not (Test-Path $gh)) { $gh = 'gh' }
function Test-Gh { $ErrorActionPreference = 'Continue'; & $gh @args *> $null; $LASTEXITCODE -eq 0 }
function Invoke-Checked([string]$what, [scriptblock]$action) { & $action; if ($LASTEXITCODE) { throw "$what`: код $LASTEXITCODE" } }

$version = ([xml](Get-Content 'src\BeastSpace\BeastSpace.csproj')).SelectSingleNode('//Version').InnerText
$build = "dist\$version"
$files = "$build\BeastSpace.exe", "$build\update.json", "dist\BeastSpace-$version-win-x64.zip", "dist\BeastSpace-$version-android.apk"
foreach ($f in $files) { if (-not (Test-Path $f)) { throw "Нет $f. Сначала соберите: packaging\release.ps1 и packaging\android.ps1" } }
if ((Get-Content "$build\update.json" -Raw | ConvertFrom-Json).sha256 -ne (Get-FileHash "$build\BeastSpace.exe").Hash) { throw 'update.json не от этого exe.' }
if (git status --porcelain) { throw 'Есть незакоммиченные изменения.' }

if (-not (Test-Gh auth status)) {
    Write-Host 'Войдите в GitHub: скопируйте код ниже, нажмите Enter и вставьте его в браузере.' -ForegroundColor Cyan
    Invoke-Checked 'Вход' { & $gh auth login --hostname github.com --git-protocol https --web --skip-ssh-key }
}
$login = & $gh api user --jq .login
if ($login -ne $repo.Split('/')[0]) { throw "Вход выполнен как $login, а репозиторий принадлежит $($repo.Split('/')[0])." }

if (-not (Test-Gh repo view $repo)) {
    Invoke-Checked 'Создание репозитория' { & $gh repo create $repo --public --description 'Виртуальные мониторы для очков VITURE Beast' }
}
if ((git remote) -notcontains 'origin') { git remote add origin "https://github.com/$repo.git" }
Invoke-Checked 'Отправка кода' { git push -u origin main }

if (Test-Gh release view "v$version" --repo $repo) { "Выпуск v$version уже есть." }
else { Invoke-Checked 'Выпуск' { & $gh release create "v$version" @files --repo $repo --target main --title "BeastSpace $version" --notes (git log -1 --format=%b | Where-Object { $_ -notmatch '^Co-Authored-By' } | Out-String) } }
"Готово: https://github.com/$repo/releases/latest"
