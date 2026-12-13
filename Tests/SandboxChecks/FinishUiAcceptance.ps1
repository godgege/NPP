param(
    [string] $AuditDirectory = 'C:\NPP-Audit\UiAcceptance',
    [string] $ApplicationDirectory = 'C:\Users\WDAGUtilityAccount\Desktop\NPP-dist\1.1.14+21\NPP'
)
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Sandbox only.' }
$original = Join-Path $AuditDirectory 'settings-before.json'
if (-not (Test-Path -LiteralPath $original)) { throw 'The UI audit settings backup is missing.' }
$deadline = [Diagnostics.Stopwatch]::StartNew()
while (@(Get-Process NPP,v2rayN -ErrorAction SilentlyContinue).Count -ne 0 -and $deadline.Elapsed.TotalSeconds -lt 15) {
    Start-Sleep -Milliseconds 100
}
if (@(Get-Process NPP,v2rayN -ErrorAction SilentlyContinue).Count -ne 0) {
    throw 'Normal shutdown has not completed; refusing to overwrite running application settings.'
}
$settingsPath = Join-Path $env:LOCALAPPDATA 'NPP\data\settings.json'
Copy-Item -LiteralPath $settingsPath -Destination (Join-Path $AuditDirectory 'settings-after-gui.json') -Force
$logDirectory = Join-Path $env:LOCALAPPDATA 'NPP\logging'
if (Test-Path -LiteralPath $logDirectory -PathType Container) {
    $log = Get-ChildItem -LiteralPath $logDirectory -Filter 'application*.log' -File |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) {
        Get-Content -LiteralPath $log.FullName -Encoding UTF8 -Tail 140 |
            Set-Content (Join-Path $AuditDirectory 'lifecycle-log-tail-final.txt') -Encoding UTF8
    }
}
Copy-Item -LiteralPath $original -Destination $settingsPath -Force
if (Test-Path (Join-Path $AuditDirectory 'settings-before.bak')) {
    Copy-Item -LiteralPath (Join-Path $AuditDirectory 'settings-before.bak') -Destination ($settingsPath + '.bak') -Force
}
elseif (Test-Path ($settingsPath + '.bak')) { Remove-Item -LiteralPath ($settingsPath + '.bak') }
[IO.File]::WriteAllText((Join-Path $AuditDirectory 'stop'), 'UI acceptance complete')
$applicationPath = Join-Path $ApplicationDirectory 'NPP.exe'
Start-Process -FilePath $applicationPath -WorkingDirectory $ApplicationDirectory -WindowStyle Hidden
Start-Sleep -Seconds 3
& (Join-Path $PSScriptRoot 'CollectEnvironment.ps1') -OutputPath (Join-Path $AuditDirectory 'environment-after.json')
$restored = Get-Content $settingsPath -Raw | ConvertFrom-Json
$before = Get-Content $original -Raw | ConvertFrom-Json
$checks = [pscustomobject]@{
    NormalShutdownClosedBothProcesses = $true
    SavedSettingsRestoredExactly = [Convert]::ToBase64String([IO.File]::ReadAllBytes($settingsPath)) -eq [Convert]::ToBase64String([IO.File]::ReadAllBytes($original))
    OriginalProxyPortRestored = $restored.routing.proxyPort -eq $before.routing.proxyPort
    OriginalRuleSetRestored = @($restored.routing.applicationRules.PSObject.Properties).Count -eq @($before.routing.applicationRules.PSObject.Properties).Count -and
        @($restored.routing.processGroups.PSObject.Properties).Count -eq @($before.routing.processGroups.PSObject.Properties).Count
    OriginalNodeAutoStartRestored = $restored.nodes.startWithNpp -eq $before.nodes.startWithNpp
    NoClientLeftRunning = @(Get-Process v2rayN -ErrorAction SilentlyContinue).Count -eq 0
    ClientCacheRetained = Test-Path (Join-Path $env:LOCALAPPDATA 'NPP\clients\v2rayN\v2rayN.exe')
    LatestNppRunning = @(Get-Process NPP -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $applicationPath }).Count -eq 1
}
$checks | ConvertTo-Json | Set-Content (Join-Path $AuditDirectory 'cleanup-checks.json') -Encoding UTF8
if ($checks.PSObject.Properties.Value -contains $false) { exit 1 }
