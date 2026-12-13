param(
    [string] $ApplicationDirectory = 'C:\Users\WDAGUtilityAccount\Desktop\NPP-dist\1.1.14+20\NPP',
    [string] $FixtureDirectory = 'C:\NPP-Audit\UiFixture',
    [string] $ResultsDirectory = 'C:\NPP-Audit\NppFlow'
)
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'This test must run inside Windows Sandbox.' }
$applicationPath = Join-Path $ApplicationDirectory 'NPP.exe'
if (-not (Test-Path -LiteralPath $applicationPath)) { throw 'The specified NPP build is missing.' }
$workerDirectory = 'C:\NPP-Audit\Workers'
$selectedProbe = Join-Path $workerDirectory 'SelectedProbe.exe'
$unselectedProbe = Join-Path $workerDirectory 'UnselectedProbe.exe'
$settingsPath = Join-Path $env:LOCALAPPDATA 'NPP\data\settings.json'
$settingsBackupPath = $settingsPath + '.bak'
New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
$originalSettings = [IO.File]::ReadAllText($settingsPath)
$originalSettingsBytes = [IO.File]::ReadAllBytes($settingsPath)
$originalBackup = if (Test-Path -LiteralPath $settingsBackupPath) { [IO.File]::ReadAllText($settingsBackupPath) } else { $null }
$originalBackupBytes = if (Test-Path -LiteralPath $settingsBackupPath) { [IO.File]::ReadAllBytes($settingsBackupPath) } else { $null }
[IO.File]::WriteAllBytes((Join-Path $ResultsDirectory 'settings-before.json'), $originalSettingsBytes)
$checks = [Collections.Generic.List[object]]::new()
$ownedNpp = $null

function Check([string] $Name, [bool] $Passed, $Evidence = $null) {
    $checks.Add([pscustomobject]@{ Name = $Name; Passed = $Passed; Evidence = $Evidence })
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'npp-flow-checks.json'), (ConvertTo-Json -InputObject @($checks.ToArray()) -Depth 8))
}
function Stop-OwnedNpp {
    if ($null -ne $script:ownedNpp) {
        $script:ownedNpp.Refresh()
        if (-not $script:ownedNpp.HasExited) {
            Stop-Process -Id $script:ownedNpp.Id -Force
            $script:ownedNpp.WaitForExit(10000) | Out-Null
        }
        $script:ownedNpp.Dispose()
        $script:ownedNpp = $null
    }
}
function Launch-Npp {
    $script:ownedNpp = Start-Process -FilePath $applicationPath -WorkingDirectory $ApplicationDirectory -WindowStyle Hidden -PassThru
}
function Probe([string] $Executable, [string] $Protocol, [string] $Address, [int] $Port) {
    $response = & $Executable probe $Protocol $Address $Port 64 normal
    if ($LASTEXITCODE -ne 0) { throw 'A fixture worker failed to execute.' }
    return ($response | ConvertFrom-Json)
}
function Read-Observations {
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try { return @(Get-Content -LiteralPath (Join-Path $FixtureDirectory 'observations.json') -Raw | ConvertFrom-Json) }
        catch { Start-Sleep -Milliseconds 50 }
    }
    throw 'Cannot read the fixture observation log.'
}
function Snapshot([string] $Name) {
    $path = Join-Path $ResultsDirectory ($Name + '.json')
    & 'C:\NPP-Checks\CollectEnvironment.ps1' -OutputPath $path
    $state = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    return ($state | Select-Object ProxyEnable, ProxyServer, AutoConfigURL, WinHttp, Routes, Dns | ConvertTo-Json -Depth 8 -Compress)
}

try {
    $existing = @(Get-Process NPP -ErrorAction SilentlyContinue)
    foreach ($process in $existing) {
        if (-not $process.Path.Equals($applicationPath, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'A different NPP instance is running; refusing to interrupt it.'
        }
        # This is the audit-owned instance launched from this exact build.
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(10000) | Out-Null
    }
    $beforeNetwork = Snapshot 'network-before'
    $fixture = Get-Content -LiteralPath (Join-Path $FixtureDirectory 'ready.json') -Raw | ConvertFrom-Json
    $settings = $originalSettings | ConvertFrom-Json
    $settings.routing.proxyHost = '127.0.0.1'
    $settings.routing.proxyPort = $fixture.SocksPort.ToString()
    $settings.routing.autoStart = $true
    $settings.routing.advanced.bypassLan = $false
    $settings.routing.advanced.enableUdp = $true
    $settings.routing.applicationDirectories = @()
    $groups = @{}
    $groups['directory|' + $workerDirectory] = @($selectedProbe)
    $settings.routing.PSObject.Properties.Remove('applicationRules')
    $settings.routing | Add-Member -NotePropertyName processGroups -NotePropertyValue ([pscustomobject]$groups) -Force
    $settings.nodes.startWithNpp = $false
    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 12))
    Launch-Npp
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 300
        $selectedTcp = Probe $selectedProbe tcp $fixture.Address $fixture.TcpPort
    } while (-not ($selectedTcp.Success -and $selectedTcp.Prefix -eq 'PROXIED') -and $deadline.Elapsed.TotalSeconds -lt 25)
    Check 'actual NPP auto-start loads saved process rules and proxies selected TCP' ($selectedTcp.Success -and $selectedTcp.Prefix -eq 'PROXIED') $selectedTcp
    $selectedUdp = Probe $selectedProbe udp $fixture.Address $fixture.UdpPort
    Check 'actual NPP proxies selected UDP' ($selectedUdp.Success -and $selectedUdp.Prefix -eq 'PROXIED') $selectedUdp
    $selectedDns = Probe $selectedProbe dns $fixture.Address 53
    Check 'actual NPP proxies process-owned DNS' ($selectedDns.Success -and $selectedDns.Prefix -eq '192.0.2.20') $selectedDns
    Start-Sleep -Milliseconds 500
    $beforeUnselected = @(Read-Observations).Count
    $unselectedTcp = Probe $unselectedProbe tcp $fixture.Address $fixture.TcpPort
    $unselectedUdp = Probe $unselectedProbe udp $fixture.Address $fixture.UdpPort
    $unselectedDns = Probe $unselectedProbe dns $fixture.Address 53
    Start-Sleep -Milliseconds 500
    Check 'actual NPP leaves unselected TCP, UDP and DNS direct' ($unselectedTcp.Prefix -eq 'DIRECT' -and $unselectedUdp.Prefix -eq 'DIRECT' -and $unselectedDns.Prefix -eq '192.0.2.10') @($unselectedTcp, $unselectedUdp, $unselectedDns)
    Check 'unselected application traffic produces no SOCKS5 requests' (@(Read-Observations).Count -eq $beforeUnselected)
    Check 'actual NPP start leaves system proxy, adapter DNS and routes unchanged' ((Snapshot 'network-running') -eq $beforeNetwork)
    Stop-OwnedNpp
    $afterCrash = Probe $selectedProbe tcp $fixture.Address $fixture.TcpPort
    Check 'an unexpected NPP exit releases interception so new selected connections return to direct' ($afterCrash.Success -and $afterCrash.Prefix -eq 'DIRECT') $afterCrash
    Check 'an unexpected NPP exit leaves system proxy, adapter DNS and routes unchanged' ((Snapshot 'network-after-crash') -eq $beforeNetwork)

    $settings.routing.autoStart = $false
    $settings.routing.processGroups = [pscustomobject]@{}
    $settings.nodes.startWithNpp = $true
    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 12))
    $clientRoot = Join-Path $env:LOCALAPPDATA 'NPP\clients\v2rayN'
    $clientExecutable = Join-Path $clientRoot 'v2rayN.exe'
    $clientHash = (Get-FileHash -LiteralPath $clientExecutable).Hash
    Launch-Npp
    $deadline.Restart()
    $client = $null
    do {
        Start-Sleep -Milliseconds 250
        $client = Get-Process v2rayN -ErrorAction SilentlyContinue | Where-Object { $_.Path.StartsWith($clientRoot, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
    } while ($null -eq $client -and $deadline.Elapsed.TotalSeconds -lt 30)
    Check 'an opted-in downloaded node client starts with the actual NPP application' ($null -ne $client) $(if ($client) { $client.Id } else { 'client did not start' })
    if ($client) {
        Start-Sleep -Seconds 3
        Check 'starting the embedded client leaves system proxy, adapter DNS and routes unchanged' ((Snapshot 'network-node-running') -eq $beforeNetwork)
        Stop-OwnedNpp
        $deadline.Restart()
        do { $client.Refresh(); if ($client.HasExited) { break }; Start-Sleep -Milliseconds 100 } while ($deadline.Elapsed.TotalSeconds -lt 8)
        Check 'the companion job closes the node client after an unexpected NPP exit' $client.HasExited
        Check 'node client shutdown preserves downloaded binaries and client data' ((Get-FileHash -LiteralPath $clientExecutable).Hash -eq $clientHash -and (Test-Path -LiteralPath (Join-Path $clientRoot 'guiConfigs')))
    }
} catch { Check 'actual application flow completed without an unexpected exception' $false $_.Exception.ToString() }
finally {
    Stop-OwnedNpp
    [IO.File]::WriteAllBytes($settingsPath, $originalSettingsBytes)
    if ($null -ne $originalBackupBytes) { [IO.File]::WriteAllBytes($settingsBackupPath, $originalBackupBytes) }
    elseif (Test-Path -LiteralPath $settingsBackupPath) { Remove-Item -LiteralPath $settingsBackupPath }
    Check 'sandbox application settings are restored byte-for-byte after the test' ([Convert]::ToBase64String([IO.File]::ReadAllBytes($settingsPath)) -eq [Convert]::ToBase64String($originalSettingsBytes))
}
if (@($checks | Where-Object { -not $_.Passed }).Count -gt 0) { exit 1 }
exit 0
