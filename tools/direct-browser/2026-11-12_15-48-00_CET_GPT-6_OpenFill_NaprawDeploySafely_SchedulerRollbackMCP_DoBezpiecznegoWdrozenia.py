# 2026-11-12 15:48 CET | GPT-6 | OpenFill: fix deployment procedure, preserve target version and rollback.
from pathlib import Path
import re
root=Path(r"C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110")
path=root/"tools/deploy_safely__v0.1__2026-10-14_2235.ps1"
s=path.read_text(encoding="utf-8-sig")
def replace_exact(old,new):
    global s
    if s.count(old)!=1: raise ValueError(f"MATCH_COUNT {s.count(old)}: {old[:70]}")
    s=s.replace(old,new)
replace_exact("$app = Join-Path $root 'app'", "$app = Join-Path $root 'app'\n$taskName = 'OpenFill'")
s,count=re.subn(r"(?m)^\$backupVersion = .+$", "$backupVersion = $diskVersion.Split('+')[0]",s)
if count!=1:raise ValueError("VERSION_SPLIT_MATCH "+str(count))
replace_exact("$old = Join-Path $root ('app__rollback__v' + $backupVersion + '__' + $timestamp)",
"""$old = Join-Path $root ('app__rollback__' + (Get-Date -Format 'yyyy-MM-dd_HH-mm-ss') + '_CET_GPT-6_OpenFill_v' + $backupVersion + '_BinariaPrzedAktualizacja_DlaAutomatycznegoCofniecia')""")
replace_exact("""Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
try {""",
"""Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
if (Get-Process -Name OpenFill -ErrorAction SilentlyContinue) {
    throw 'LIVE_PROCESS_STILL_RUNNING_AFTER_SCHEDULER_STOP'
}
try {""")
replace_exact("""    $new = Start-Process -FilePath (Join-Path $app 'OpenFill.exe') -WorkingDirectory $app -PassThru
    if ((Get-Process -Id $new.Id).SessionId -ne $session) { throw 'OpenFill started in the wrong Windows session.' }""",
"""    Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
    $new = $null
    for ($i=0; $i -lt 15; $i++) {
        Start-Sleep -Seconds 1
        $new = Get-Process -Name OpenFill -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq (Join-Path $app 'OpenFill.exe') } | Select-Object -First 1
        if ($new) { break }
    }
    if (-not $new) { throw 'OPENFILL_AUTOSTART_DID_NOT_LAUNCH' }
    if ((Get-Process -Id $new.Id).SessionId -ne $session) { throw 'OpenFill started in the wrong Windows session.' }""")
replace_exact("""    if (-not $healthy) { throw 'MCP health check failed: expected version did not answer.' }
    Write-Output ('DEPLOY_OK""",
"""    if (-not $healthy) { throw 'MCP health check failed: expected version did not answer.' }
    $direct = Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:17873/health' -TimeoutSec 6
    if ($direct.StatusCode -ne 200) { throw 'DIRECT_HTTP_API_FAILED' }
    Write-Output ('DEPLOY_OK""")
replace_exact("""    Write-Output ('DEPLOY_FAILED ' + $_.Exception.Message)
    Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue""",
"""    Write-Output ('DEPLOY_FAILED ' + $_.Exception.Message)
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Get-Process -Name OpenFill -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue""")
replace_exact("""        Start-Process -FilePath (Join-Path $app 'OpenFill.exe') -WorkingDirectory $app
        Write-Output 'ROLLBACK_STARTED'""",
"""        Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
        Write-Output 'ROLLBACK_STARTED'""")
path.write_text(s,encoding="utf-8")
print("SAFE_DEPLOY_SCRIPT_PATCHED")

