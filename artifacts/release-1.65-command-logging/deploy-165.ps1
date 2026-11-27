$ErrorActionPreference='Stop'
$env:OPENFILL_MAINTENANCE_OK='1'
$root='C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110'
$stage="$root\artifacts\release-1.65-command-logging"
$log="$stage\deploy-result.log"
try {
 "START session=$([Diagnostics.Process]::GetCurrentProcess().SessionId) $(Get-Date -Format o)" | Out-File $log -Encoding utf8
 & "$root\tools\deploy_safely__v0.1__2026-10-14_2235.ps1" -Version '1.65' -ReleaseDirectory "$stage\publish" *>&1 | Out-File $log -Append -Encoding utf8
 "DONE $(Get-Date -Format o)" | Out-File $log -Append -Encoding utf8
} catch {
 "FAILED $($_.Exception.Message)" | Out-File $log -Append -Encoding utf8
}