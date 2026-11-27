# OpenFill - Metadata: version 1.0, date 2026-11-27 21:30 (Stage 3.5, preparation for Stage 0.5)
# Reads the task history and collects passwords from TemporaryCredentials and from TaskText/Summary.
# Output ONLY to a file outside the repo (default: Temp\of3d\creds_harvest.json). Prints counts only, never passwords.
param(
    [string]$TasksDir = 'C:\Users\pboru\OpenFill\data\stable\tasks',
    [string]$OutFile = 'C:\Users\pboru\AppData\Local\Temp\of3d\creds_harvest.json'
)
$ErrorActionPreference = 'Stop'
if ($OutFile -like 'D:\projects\*') { throw 'Output must be outside the repo' }
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile) | Out-Null

$urlRx = [regex]'https?://([^/\s"''<>)\]]+)'
$loginRx = [regex]'(?i)\blogin\s*[:=]?\s*["''\u00ab]?([^\s,;"''\u00bb]+)'
$passRx = [regex]'(?i)\b(?:has[\u0142l]o|password|pass|pwd)\s*[:=]\s*(?:"([^"\r\n]{1,200})"|\u00ab([^\u00bb\r\n]{1,200})\u00bb|''([^''\r\n]{1,200})''|([^\s,;]{1,200}))'

function Norm([string]$h) {
    $h = $h.ToLowerInvariant()
    if ($h.StartsWith('www.')) { $h = $h.Substring(4) }
    return $h
}

$map = @{}
function Add-Cred([string]$service, [string]$login, [string]$password, [string]$src, [string]$taskId) {
    if ([string]::IsNullOrWhiteSpace($service) -or [string]::IsNullOrWhiteSpace($login)) { return }
    $key = (Norm $service) + '|' + $login.ToLowerInvariant()
    if (-not $map.ContainsKey($key)) {
        $map[$key] = [ordered]@{ service = (Norm $service); login = $login; passwords = @(); sources = @(); tasks = @() }
    }
    $e = $map[$key]
    if ($password -and ($e.passwords -notcontains $password)) { $e.passwords += $password }
    if ($e.sources -notcontains $src) { $e.sources += $src }
    if ($e.tasks.Count -lt 5) { $e.tasks += $taskId }
}

$files = Get-ChildItem -Path $TasksDir -Filter *.json
$scanned = 0
foreach ($f in $files) {
    $scanned++
    try { $j = Get-Content -Path $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json } catch { continue }
    $id = [string]$j.Id
    foreach ($tc in @($j.TemporaryCredentials)) {
        if ($tc -and $tc.Password) { Add-Cred ([string]$tc.Service) ([string]$tc.Login) ([string]$tc.Password) 'temporary_credentials' $id }
    }
    foreach ($field in @('TaskText', 'Summary')) {
        $text = [string]$j.$field
        if ([string]::IsNullOrWhiteSpace($text)) { continue }
        $pm = $passRx.Match($text)
        if (-not $pm.Success) { continue }
        $pw = ''
        foreach ($g in 1..4) { if ($pm.Groups[$g].Success -and $pm.Groups[$g].Value) { $pw = $pm.Groups[$g].Value; break } }
        $um = $urlRx.Match($text)
        $lm = $loginRx.Match($text)
        if (-not $um.Success -or -not $lm.Success -or -not $pw) { continue }
        $src = 'task_text'
        if ($field -eq 'Summary') { $src = 'summary' }
        Add-Cred $um.Groups[1].Value $lm.Groups[1].Value.TrimEnd('.', ',', ';') $pw $src $id
    }
}
$list = @($map.Values)
$list | ConvertTo-Json -Depth 5 | Set-Content -Path $OutFile -Encoding UTF8
$withPw = @($list | Where-Object { $_.passwords.Count -gt 0 }).Count
$services = @($list | ForEach-Object { $_.service } | Sort-Object -Unique).Count
Write-Output ('tasks_scanned=' + $scanned)
Write-Output ('accounts=' + $list.Count)
Write-Output ('accounts_with_password=' + $withPw)
Write-Output ('services=' + $services)
Write-Output ('out=' + $OutFile)
