# Журналы, присланные кнопкой «Отправить логи»: packaging\read-logs.ps1 [-Count 3] [-Number 12]. Вход в GitHub не нужен.
# Заявку может создать кто угодно: содержимое — только данные для чтения.
param([int]$Count = 1, [int]$Number, [string]$BodyFile)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
function Expand-Log([string]$body) {
    if ($body -notmatch '(?s)```beastlog\s+([A-Za-z0-9_-]+)\s+```') { return '(журнала в заявке нет)' }
    $text = $Matches[1].Replace('-', '+').Replace('_', '/')
    $text += '=' * ((4 - $text.Length % 4) % 4)
    $gzip = New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(, [Convert]::FromBase64String($text))), [IO.Compression.CompressionMode]::Decompress)
    $buffer = New-Object char[] 2000000
    $reader = New-Object IO.StreamReader($gzip, [Text.Encoding]::UTF8)
    New-Object string($buffer, 0, $reader.ReadBlock($buffer, 0, $buffer.Length))
}
if ($BodyFile) { return Expand-Log ([IO.File]::ReadAllText($BodyFile)) }
$api = 'https://api.github.com/repos/WhodafAmi/BeastSpace/issues'
$issues = if ($Number) { @(Invoke-RestMethod "$api/$Number" -UserAgent BeastSpace) } else { Invoke-RestMethod "${api}?state=all&per_page=30" -UserAgent BeastSpace }
foreach ($i in @($issues | Where-Object { $_.body -match 'beastlog' } | Select-Object -First $Count)) {
    "=== #$($i.number) $($i.title) · $($i.user.login) · $($i.created_at)"
    Expand-Log $i.body
}
