# Metadata
# Projekt: OpenFill | Cel: liczby "przed/po" z magazynu zadan (Etap 0.2 planu zmian) | Wersja: v1.0
# Data: 2026-11-27 19:00 | Autor: Claude Bishop | Tryb: tylko odczyt, bez okien
# Uzycie: powershell -NoProfile -File openfill_metrics__v1.0__2026-11-27_1900_ClaudeBishop.ps1 [-TasksDir <dir>] [-OutDir <dir>] [-Label przed]
param(
    [string]$TasksDir = 'C:\Users\pboru\OpenFill\data\stable\tasks',
    [string]$OutDir = $PSScriptRoot,
    [string]$Label = 'przed'
)
$ErrorActionPreference = 'Stop'

function Get-Pct([double[]]$sorted, [double]$p) {
    if ($sorted.Count -eq 0) { return $null }
    $idx = [math]::Ceiling($p / 100.0 * $sorted.Count) - 1
    if ($idx -lt 0) { $idx = 0 }
    return $sorted[$idx]
}
function Get-Stats($values) {
    $arr = @($values | Where-Object { $_ -ne $null } | ForEach-Object { [double]$_ } | Sort-Object)
    if ($arr.Count -eq 0) { return [ordered]@{ n = 0 } }
    $mean = ($arr | Measure-Object -Average).Average
    [ordered]@{
        n = $arr.Count; mean = [math]::Round($mean, 2); median = (Get-Pct $arr 50)
        p50 = (Get-Pct $arr 50); p90 = (Get-Pct $arr 90); p99 = (Get-Pct $arr 99); max = $arr[-1]
    }
}
function Count-By($items, [string]$prop) {
    $h = [ordered]@{}
    $items | Group-Object { $v = $_.$prop; if ($null -eq $v -or "$v" -eq '') { '(brak)' } else { "$v" } } |
        Sort-Object Count -Descending | ForEach-Object { $h[$_.Name] = $_.Count }
    $h
}

$files = Get-ChildItem -Path $TasksDir -Filter *.json -File
$tasks = New-Object System.Collections.Generic.List[object]
$parseErrors = 0
foreach ($f in $files) {
    try { $tasks.Add((Get-Content -LiteralPath $f.FullName -Encoding UTF8 -Raw | ConvertFrom-Json)) }
    catch { $parseErrors++ }
}

$total = $tasks.Count
$partial = @($tasks | Where-Object { $_.Outcome -eq 'partial' })
$durations = foreach ($t in $tasks) {
    if ($t.CreatedUtc -and $t.UpdatedUtc) {
        $d = ([datetime]$t.UpdatedUtc - [datetime]$t.CreatedUtc).TotalSeconds
        if ($d -ge 0) { [math]::Round($d, 1) }
    }
}

# Heurystyka: partial bez wykonanego skutku = Summary bez slow o wykonanej czynnosci, a VerifiedActions puste/0
$effectRx = '(?i)(wys.an|wys.a.|zapisan|zapisa.|utworzon|dodan|opublikowan|zaakceptowan|zmienion|ustawion|sent\b|saved|created|added|published|submitted|posted|updated|zrobion|wykonan)'
$partialNoEffect = 0
foreach ($t in $partial) {
    $va = 0
    if ($t.VerifiedActions -ne $null) { try { $va = [int]$t.VerifiedActions } catch { $va = 0 } }
    $sum = "$($t.Summary)"
    if ($va -le 0 -and ($sum -notmatch $effectRx)) { $partialNoEffect++ }
}

# Obszary ScriptDocka w ostatnich 14 dniach
$cut = (Get-Date).ToUniversalTime().AddDays(-14)
$areas = [ordered]@{ linkedin = 0; whatsapp = 0; airbnb = 0; chatgpt_send = 0; any_area = 0 }
foreach ($t in $tasks) {
    if (-not $t.CreatedUtc) { continue }
    if ([datetime]$t.CreatedUtc -lt $cut) { continue }
    $txt = "$($t.BusinessGoalText) $($t.TaskText) $($t.StartUrl)"
    $hit = $false
    if ($txt -match '(?i)linkedin') { $areas.linkedin++; $hit = $true }
    if ($txt -match '(?i)whatsapp|web\.whatsapp') { $areas.whatsapp++; $hit = $true }
    if ($txt -match '(?i)airbnb') { $areas.airbnb++; $hit = $true }
    if ($txt -match '(?i)chatgpt\.com|chat\s*gpt|czat\w*\s+chatgpt') { $areas.chatgpt_send++; $hit = $true }
    if ($hit) { $areas.any_area++ }
}

$top = @($tasks | Where-Object { $_.Steps -ne $null } | Sort-Object { [double]$_.Steps } -Descending | Select-Object -First 15 | ForEach-Object {
    $g = "$($_.BusinessGoalText)"; if ($g.Length -gt 90) { $g = $g.Substring(0, 90) }
    [ordered]@{ id = $_.Id; steps = $_.Steps; status = $_.Status; outcome = $_.Outcome; stop = $_.StopReason; cost = $_.CostUsd; goal = $g }
})

$dates = @($tasks | Where-Object { $_.CreatedUtc } | ForEach-Object { [datetime]$_.CreatedUtc } | Sort-Object)
$result = [ordered]@{
    meta = [ordered]@{
        script = 'openfill_metrics v1.0'; author = 'Claude Bishop'; label = $Label
        generatedUtc = (Get-Date).ToUniversalTime().ToString('o'); tasksDir = $TasksDir
        files = $files.Count; parseErrors = $parseErrors
        firstCreatedUtc = $(if ($dates.Count) { $dates[0].ToString('o') } else { $null })
        lastCreatedUtc = $(if ($dates.Count) { $dates[-1].ToString('o') } else { $null })
    }
    totalTasks = $total
    status = (Count-By $tasks 'Status')
    outcome = (Count-By $tasks 'Outcome')
    partialCount = $partial.Count
    partialShare = $(if ($total) { [math]::Round($partial.Count / $total, 4) } else { 0 })
    partialWithoutEffectHeuristic = $partialNoEffect
    steps = (Get-Stats ($tasks | ForEach-Object { $_.Steps }))
    durationSeconds = (Get-Stats $durations)
    costUsd = (Get-Stats ($tasks | ForEach-Object { $_.CostUsd }))
    stopReason = (Count-By $tasks 'StopReason')
    top15BySteps = $top
    scriptDockAreasLast14d = $areas
}
$json = $result | ConvertTo-Json -Depth 6
$stamp = (Get-Date).ToString('yyyy-MM-dd_HHmm')
$out = Join-Path $OutDir ("openfill_metrics_result__{0}__{1}.json" -f $Label, $stamp)
[System.IO.File]::WriteAllText($out, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Output ("Zadan: {0} (bledy parsowania: {1}); zakres {2} .. {3}" -f $total, $parseErrors, $result.meta.firstCreatedUtc, $result.meta.lastCreatedUtc)
Write-Output ("Status: " + (($result.status.Keys | ForEach-Object { "$_=$($result.status[$_])" }) -join ', '))
Write-Output ("Outcome: " + (($result.outcome.Keys | ForEach-Object { "$_=$($result.outcome[$_])" }) -join ', '))
Write-Output ("partial: {0} ({1:P1}); bez skutku (heurystyka): {2}" -f $partial.Count, $result.partialShare, $partialNoEffect)
Write-Output ("Steps: " + (($result.steps.Keys | ForEach-Object { "$_=$($result.steps[$_])" }) -join ', '))
Write-Output ("Czas s: " + (($result.durationSeconds.Keys | ForEach-Object { "$_=$($result.durationSeconds[$_])" }) -join ', '))
Write-Output ("StopReason: " + (($result.stopReason.Keys | ForEach-Object { "$_=$($result.stopReason[$_])" }) -join ', '))
Write-Output ("ScriptDock 14d: " + (($areas.Keys | ForEach-Object { "$_=$($areas[$_])" }) -join ', '))
Write-Output "Top15 Steps:"
$top | ForEach-Object { Write-Output ("  {0} steps={1} {2}/{3}/{4} {5}" -f $_.id, $_.steps, $_.status, $_.outcome, $_.stop, $_.goal) }
Write-Output "JSON: $out"
