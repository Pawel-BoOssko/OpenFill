# 2026-11-12 15:01 CET | GPT-6 | OpenFill | invoke bundled safe deploy from interactive Windows session.
$ErrorActionPreference='Stop'
$root='C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110'
$stage=Join-Path $root 'artifacts\release-1.62-from-HEAD'
$tool=Join-Path $stage 'source\tools\deploy_safely__v0.1__2026-10-14_2235.ps1'
$release=Join-Path $stage 'publish'
$log=Join-Path $stage '2026-11-12_15-01-00_CET_GPT-6_OpenFill_PBOX1_OficjalnyDeploySafely_WynikIWeryfikacja.log'
$env:OPENFILL_MAINTENANCE_OK='1'
try {
    ('START '+(Get-Date -Format o)+' SESSION='+[System.Diagnostics.Process]::GetCurrentProcess().SessionId) |
        Out-File -LiteralPath $log -Encoding UTF8
    & $tool -Version '1.62' -ReleaseDirectory $release *>&1 |
        Out-File -LiteralPath $log -Append -Encoding UTF8
    ('DEPLOY_WRAPPER_OK '+(Get-Date -Format o)) |
        Out-File -LiteralPath $log -Append -Encoding UTF8
} catch {
    ('DEPLOY_WRAPPER_FAILED '+$_.Exception.Message) |
        Out-File -LiteralPath $log -Append -Encoding UTF8
    exit 1
}

