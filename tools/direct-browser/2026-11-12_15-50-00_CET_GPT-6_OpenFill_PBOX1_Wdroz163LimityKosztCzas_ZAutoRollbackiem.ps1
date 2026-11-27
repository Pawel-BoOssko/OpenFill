# 2026-11-12 15:50 CET | GPT-6 | OpenFill 1.63 PBOX1 | interactive deployment and rollback.
$ErrorActionPreference='Stop'
$root='C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110'
$tool=Join-Path $root 'tools\deploy_safely__v0.1__2026-10-14_2235.ps1'
$release=Join-Path $root 'artifacts\2026-11-12_15-45-00_CET_GPT-6_OpenFill_v1-63_PBOX1_KompilacjaDoWdrozeniaWatchdog\publish'
$log=Join-Path $root 'artifacts\2026-11-12_15-50-00_CET_GPT-6_OpenFill_PBOX1_InstalacjaWatchdog163_WynikZdrowieIRollback.log'
$env:OPENFILL_MAINTENANCE_OK='1'
try {
    ('DEPLOY_WRAPPER_BEGIN '+(Get-Date -Format o)+' SESSION='+[System.Diagnostics.Process]::GetCurrentProcess().SessionId) |
        Out-File -LiteralPath $log -Encoding UTF8
    & $tool -Version '1.63' -ReleaseDirectory $release *>&1 |
        Out-File -LiteralPath $log -Append -Encoding UTF8
    ('DEPLOY_WRAPPER_SUCCESS '+(Get-Date -Format o)) |
        Out-File -LiteralPath $log -Append -Encoding UTF8
} catch {
    ('DEPLOY_WRAPPER_ERROR '+$_.Exception.ToString()) |
        Out-File -LiteralPath $log -Append -Encoding UTF8
    exit 1
}

