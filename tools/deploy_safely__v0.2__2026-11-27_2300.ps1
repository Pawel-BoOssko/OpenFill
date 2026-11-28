# OpenFill - Metadata: wersja 0.2, data 2026-11-27 23:00
# OpenFill safe deployment (Etap 5.2). Replaces deploy_safely v0.1 and the old deploy v1.48/v1.49 scripts.
# Order: set maintenance (no NEW tasks) -> WAIT until running_tasks = 0 (limit -WaitMinutes) -> only then stop, swap app, restart, health check.
# No Stop-Process -Force while any task is running. On timeout the script ends the maintenance block and changes nothing.
# Run only from the interactive Windows user session of the OpenFill user. Parameters: version and release directory.
param(
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [int]$WaitMinutes = 30,
    [int]$PollSeconds = 15,
    [string]$Root = (Join-Path $env:USERPROFILE 'OpenFill'),
    [string]$TaskName = 'OpenFill',
    [int]$DirectHttpPort = 17873
)
$ErrorActionPreference = 'Stop'
$app = Join-Path $Root 'app'
$session = (Get-Process -Id $PID).SessionId
if ($session -le 0) { throw 'Do not deploy from Windows Session 0. Run only from an authorized interactive Windows user session.' }
if (-not (Test-Path (Join-Path $ReleaseDirectory 'OpenFill.exe'))) { throw 'Release executable missing.' }
if (-not (Test-Path (Join-Path $ReleaseDirectory 'cli'))) { throw 'Release CLI folder missing.' }
$config = Get-Content -LiteralPath (Join-Path $Root 'data\stable\config.json') -Raw | ConvertFrom-Json
$port = [int]$config.mcpPort
if ($port -le 0) { throw 'MCP port not configured.' }
$master = [uri]((Get-Content -LiteralPath (Join-Path $Root 'data\stable\runtime\mcp-url.txt') -Raw).Trim())
$localPath = [regex]::Match($master.AbsolutePath, '/mcp/[^/]+$').Value
if (-not $localPath) { throw 'MCP runtime address has no local MCP path.' }
$endpoint = 'http://127.0.0.1:' + $port + $localPath

function Invoke-OpenFill([string]$name, [hashtable]$arguments = @{}) {
    $q = @{jsonrpc='2.0';id=1;method='tools/call';params=@{name=$name;arguments=$arguments}} | ConvertTo-Json -Compress -Depth 7
    $res = Invoke-RestMethod -Uri $endpoint -Method Post -Body $q -ContentType 'application/json' -TimeoutSec 8
    if ($res.error) { throw 'MCP returned an RPC error.' }
    return ($res.result.content[0].text | ConvertFrom-Json)
}

$foreign = @(Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -ne $session })
if ($foreign.Count -gt 0) { throw 'Deployment refused: OpenFill is also running outside the interactive session.' }

# 1. Maintenance: no new tasks. Block length covers the wait plus a margin (API maximum 120).
$blockMinutes = [Math]::Min(120, $WaitMinutes + 10)
$m = Invoke-OpenFill 'openfill_maintenance' @{ minutes = $blockMinutes; reason = ('update to v' + $Version); requester = 'deploy_safely' }
if (-not $m.active) { throw 'Maintenance block could not be set; nothing was changed.' }
Write-Output ('MAINTENANCE_ON block_minutes=' + $blockMinutes + ' running_tasks=' + $m.running_tasks)

# 2. Wait for running tasks to finish. Never kill them.
$deadline = (Get-Date).AddMinutes($WaitMinutes)
$running = [int]$m.running_tasks
while ($running -ne 0) {
    if ((Get-Date) -gt $deadline) {
        try { Invoke-OpenFill 'openfill_maintenance' @{ minutes = 0; requester = 'deploy_safely' } | Out-Null } catch { }
        throw ('DEPLOY_ABORTED_TASKS_STILL_RUNNING running_tasks=' + $running + ' after ' + $WaitMinutes + ' min; maintenance ended, nothing was changed.')
    }
    Write-Output ('WAITING running_tasks=' + $running)
    Start-Sleep -Seconds $PollSeconds
    $m = Invoke-OpenFill 'openfill_maintenance'
    $running = [int]$m.running_tasks
}
# Final re-check right before stopping: the block is on, so nothing new can have started.
$m = Invoke-OpenFill 'openfill_maintenance'
if (-not $m.active -or [int]$m.running_tasks -ne 0) { throw 'Deployment refused: maintenance is off or tasks are active again.' }

$timestamp = Get-Date -Format 'yyyy-MM-dd_HHmmss'
$diskVersion = (Get-Item (Join-Path $app 'OpenFill.exe')).VersionInfo.ProductVersion
$backupVersion = $diskVersion.Split('+')[0]
$old = Join-Path $Root ('app__rollback__' + (Get-Date -Format 'yyyy-MM-dd_HH-mm-ss') + '_v' + $backupVersion + '_BeforeUpdate')
$failed = Join-Path $Root ('app__failed__v' + $Version + '__' + $timestamp)
if (Test-Path $old) { throw 'Rollback destination already exists.' }

# 3. Stop (no tasks are running), swap, restart, verify.
Write-Output ('DEPLOY_BEGIN v' + $Version)
Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3
$left = @(Get-Process -Name OpenFill -ErrorAction SilentlyContinue)
if ($left.Count -gt 0) {
    # Idle process that did not exit with the scheduler task; allowed only because running_tasks was 0 a moment ago.
    $left | Stop-Process -Force
    Start-Sleep -Seconds 2
}
if (Get-Process -Name OpenFill -ErrorAction SilentlyContinue) { throw 'LIVE_PROCESS_STILL_RUNNING_AFTER_SCHEDULER_STOP' }
try {
    Move-Item -LiteralPath $app -Destination $old
    Move-Item -LiteralPath $ReleaseDirectory -Destination $app
    Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
    $new = $null
    for ($i = 0; $i -lt 15; $i++) {
        Start-Sleep -Seconds 1
        $new = Get-Process -Name OpenFill -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq (Join-Path $app 'OpenFill.exe') } | Select-Object -First 1
        if ($new) { break }
    }
    if (-not $new) { throw 'OPENFILL_AUTOSTART_DID_NOT_LAUNCH' }
    if ((Get-Process -Id $new.Id).SessionId -ne $session) { throw 'OpenFill started in the wrong Windows session.' }
    $healthy = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 1
        try {
            $health = Invoke-OpenFill 'openfill_info'
            $liveVersion = (Get-Item (Join-Path $app 'OpenFill.exe')).VersionInfo.ProductVersion
            $matching = $liveVersion -eq $Version -or $liveVersion.StartsWith($Version + '+')
            if ($null -ne $health -and $matching) { $healthy = $true; break }
        } catch { }
    }
    if (-not $healthy) { throw 'MCP health check failed: expected version did not answer.' }
    $direct = Invoke-WebRequest -UseBasicParsing -Uri ('http://127.0.0.1:' + $DirectHttpPort + '/health') -TimeoutSec 6
    if ($direct.StatusCode -ne 200) { throw 'DIRECT_HTTP_API_FAILED' }
    try { Invoke-OpenFill 'openfill_maintenance' @{ minutes = 0; requester = 'deploy_safely' } | Out-Null } catch { }
    Write-Output ('DEPLOY_OK version=' + $Version + ' session=' + $session + ' mcp=ok maintenance=off')
} catch {
    Write-Output ('DEPLOY_FAILED ' + $_.Exception.Message)
    # The new app never accepted tasks (maintenance was on), so stopping it loses no work.
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (Test-Path $app) {
        $parked = $false
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            try {
                Move-Item -LiteralPath $app -Destination $failed -ErrorAction Stop
                $parked = $true
                break
            } catch {
                Start-Sleep -Seconds 1
            }
        }
        if (-not $parked -or (Test-Path $app)) {
            throw 'ROLLBACK_BLOCKED: failed app is still in place; original is preserved in rollback directory.'
        }
    }
    if (Test-Path $old) {
        if (Test-Path $app) { throw 'ROLLBACK_REFUSED_NESTED_TARGET' }
        Move-Item -LiteralPath $old -Destination $app -ErrorAction Stop
        Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        Write-Output 'ROLLBACK_STARTED'
    }
    throw
}
