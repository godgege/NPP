param([Parameter(Mandatory)][string] $SharedDirectory)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Sandbox only.' }
if (Get-Process NPP -ErrorAction SilentlyContinue) { throw 'A different NPP instance is running in this sandbox.' }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = Join-Path $env:TEMP ('NppLiveRules-' + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'NPP'
$fixture = Join-Path $root 'Fixture'
$originalDirectory = Join-Path $root 'Original Probe'
$newDirectory = Join-Path $root 'New Probe'
$original = Join-Path $originalDirectory 'OriginalProbe.exe'
$added = Join-Path $newDirectory 'NewProbe.exe'
$settingsPath = Join-Path $root 'data\settings.json'
$results = Join-Path $SharedDirectory 'live-ui'
$name = 'NPP Live Rule New App'
$registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\' + (Split-Path $root -Leaf)
$originalRegistry = $registry + '-original'
$checks = [ordered]@{}
$npp = $null
$server = $null
$surface = $null
$stopLabel = -join ([char]0x505c, [char]0x6b62, [char]0x5206, [char]0x6d41)
$startLabel = -join ([char]0x542f, [char]0x52a8, [char]0x5206, [char]0x6d41)

function Wait-For($Operation, [int] $Seconds = 15) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $value = & $Operation; if ($value) { return $value } }
        catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
}

function Find-Control([string] $Id) {
    $property = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $Id)
    $surface.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-RoutingButton([string] $Label, [int] $Seconds = 15) {
    Wait-For {
        $button = Find-Control 'ToggleRouting'
        if ($button -and $button.Current.IsEnabled -and $button.Current.Name -eq $Label) { $button }
    } $Seconds
}

function Find-NewApp {
    $element = [System.Windows.Automation.AutomationElement]
    $condition = [System.Windows.Automation.AndCondition]::new([System.Windows.Automation.Condition[]]@(
        [System.Windows.Automation.PropertyCondition]::new($element::NameProperty, $name),
        [System.Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox)))
    $surface.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Assert-Check([string] $Key, [bool] $Passed) {
    $checks[$Key] = $Passed
    if (-not $Passed) { throw "Failed check $Key" }
}

function Read-TcpPath([string] $Executable) {
    $probe = & $Executable probe tcp $proxy.Address $proxy.TcpPort 8192 normal | ConvertFrom-Json
    if (-not $probe.Success) { throw "TCP probe failed: $($probe.Error)" }
    $probe.Prefix
}

function Read-FixtureSettings {
    # Polling must allow the application's atomic file replacement to complete.
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    try { $stream = [IO.File]::Open($settingsPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share) }
    catch [IO.IOException] { return }
    try {
        $reader = [IO.StreamReader]::new($stream)
        try { $reader.ReadToEnd() | ConvertFrom-Json }
        finally { $reader.Dispose() }
    }
    finally { $stream.Dispose() }
}

try {
    New-Item -ItemType Directory -Path $results, $fixture, $originalDirectory, $newDirectory, (Split-Path $settingsPath) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $SharedDirectory 'NPP') -Destination $app -Recurse
    $fixtureExe = Join-Path $fixture 'NPP.Sandbox.Checks.exe'
    Copy-Item -LiteralPath (Join-Path $SharedDirectory 'Fixture\NPP.Sandbox.Checks.exe') -Destination $fixtureExe
    Copy-Item -LiteralPath $fixtureExe -Destination $original
    Copy-Item -LiteralPath $fixtureExe -Destination $added
    New-Item -ItemType File -Path (Join-Path $root '.portable') | Out-Null

    $server = Start-Process -FilePath $fixtureExe -ArgumentList ('serve "{0}"' -f $fixture) -WindowStyle Hidden -PassThru
    $ready = Wait-For { Get-Item -LiteralPath (Join-Path $fixture 'ready.json') -ErrorAction SilentlyContinue | Where-Object Length -gt 0 }
    if (-not $ready) { throw 'The SOCKS5 fixture did not start.' }
    $proxy = Get-Content -LiteralPath $ready.FullName -Raw | ConvertFrom-Json
    # A fresh guest may not yet have a per-user Uninstall branch.
    New-Item -Path $originalRegistry -Force | Out-Null
    Set-ItemProperty -LiteralPath $originalRegistry -Name DisplayName -Value 'NPP Prior Installation'
    Set-ItemProperty -LiteralPath $originalRegistry -Name InstallLocation -Value $originalDirectory
    Set-ItemProperty -LiteralPath $originalRegistry -Name DisplayIcon -Value $original
    $identity = 'registry-key:'
    foreach ($part in @('HKEY_CURRENT_USER', 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', (Split-Path $originalRegistry -Leaf))) {
        $identity += $part.Length.ToString() + ':' + $part
    }
    $settings = @{
        schemaVersion = 1; runAtStartup = $false; checkUpdateWhenOpened = $false
        routing = @{
            autoStart = $true; proxyHost = '127.0.0.1'; proxyPort = [string]$proxy.SocksPort
            applicationDirectories = @($originalDirectory)
            selectedApplicationIdentities = @{ $originalDirectory = @($identity) }
            selectedApplicationExecutableNames = @{ $originalDirectory = 'OriginalProbe.exe' }
            processGroups = @{ "app|$originalDirectory" = @((Join-Path $originalDirectory 'obsolete-build\Helper.exe')) }
            advanced = @{ enableUdp = $true; bypassLan = $false; includeChildProcesses = $false }
        }
        nodes = @{ startWithNpp = $false }
    }
    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 8))

    $npp = Start-Process -FilePath (Join-Path $app 'NPP.exe') -WorkingDirectory $app -PassThru
    $window = Wait-For { $npp.Refresh(); if ($npp.MainWindowHandle -ne 0) { $npp.MainWindowHandle } } 30
    if (-not $window) { throw 'NPP did not create a window.' }
    $surface = [System.Windows.Automation.AutomationElement]::FromHandle($window)
    Assert-Check RoutingStarted ([bool](Wait-RoutingButton $stopLabel 30))
    $converted = Wait-For { Read-FixtureSettings }
    Assert-Check ConvertedBeforeAutoStart ($converted.dataVersion -eq 1 -and
        $converted.routing.applicationRules.PSObject.Properties["app|$originalDirectory"].Value.directories -contains $originalDirectory)
    Assert-Check BeforeSelection ((Read-TcpPath $original) -eq 'PROXIED' -and (Read-TcpPath $added) -eq 'DIRECT')

    $search = Find-Control 'ApplicationSearch'
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($name)
    New-Item -Path $registry | Out-Null
    Set-ItemProperty -LiteralPath $registry -Name DisplayName -Value $name
    Set-ItemProperty -LiteralPath $registry -Name InstallLocation -Value $newDirectory
    Set-ItemProperty -LiteralPath $registry -Name DisplayIcon -Value $added
    Assert-Check AbsentBeforeRefresh (-not (Find-NewApp))
    (Find-Control 'RefreshApplications').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $box = Wait-For { $checkbox = Find-NewApp; if ($checkbox -and $checkbox.Current.IsEnabled) { $checkbox } }
    Assert-Check RefreshExposesEnabledCheckbox ([bool]$box)
    $box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()

    $saved = Wait-For {
        $persisted = Read-FixtureSettings
        if (-not $persisted) { return }
        $persisted.routing.applicationRules.PSObject.Properties["app|$newDirectory"].Value.directories -contains $newDirectory
    }
    Assert-Check PersistedAfterClick ([bool]$saved)
    $box = Find-NewApp
    Assert-Check CheckedWhileRunning ($box.Current.IsEnabled -and
        $box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On' -and
        (Find-Control 'ToggleRouting').Current.Name -eq $stopLabel)
    Assert-Check AfterSelection ((Read-TcpPath $original) -eq 'PROXIED' -and (Read-TcpPath $added) -eq 'PROXIED')
    $updatedDirectory = Join-Path $newDirectory 'new-build'
    New-Item -ItemType Directory -Path $updatedDirectory | Out-Null
    $updated = Join-Path $updatedDirectory 'Helper.exe'
    Copy-Item -LiteralPath $added -Destination $updated
    Assert-Check FirstConnectionAfterUpgrade ((Read-TcpPath $updated) -eq 'PROXIED')

    (Find-Control 'ToggleRouting').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $startButton = Wait-RoutingButton $startLabel
    Assert-Check RoutingStopped ([bool]$startButton)
    Assert-Check AfterStop ((Read-TcpPath $added) -eq 'DIRECT')
    $startButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Assert-Check ReappliedOnRestart ([bool](Wait-RoutingButton $stopLabel) -and
        (Read-TcpPath $added) -eq 'PROXIED')

    $relocated = Join-Path $root 'Relocated Probe'
    $relocatedFile = Join-Path $relocated 'NewProbe.exe'
    if ((Resolve-Path -LiteralPath $newDirectory).Path -ne (Join-Path $root 'New Probe')) { throw 'Unexpected fixture path.' }
    [IO.Directory]::Move($newDirectory, $relocated)
    Set-ItemProperty -LiteralPath $registry -Name InstallLocation -Value $relocated
    Set-ItemProperty -LiteralPath $registry -Name DisplayIcon -Value $relocatedFile
    $moved = Wait-For {
        $persisted = Read-FixtureSettings
        if (-not $persisted) { return }
        $persisted.routing.applicationRules.PSObject.Properties["app|$relocated"].Value.directories -contains $relocated
    } 40
    Assert-Check LiveRootRelocation ([bool]$moved -and (Read-TcpPath $relocatedFile) -eq 'PROXIED')

    (Find-Control 'ToggleRouting').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Assert-Check StoppedForRelaunch ([bool](Wait-RoutingButton $startLabel))
    $null = $npp.CloseMainWindow()
    if (-not $npp.WaitForExit(12000)) { throw 'First NPP process did not exit.' }
    $npp = Start-Process -FilePath (Join-Path $app 'NPP.exe') -WorkingDirectory $app -PassThru
    $window = Wait-For { $npp.Refresh(); if ($npp.MainWindowHandle -ne 0) { $npp.MainWindowHandle } } 30
    if (-not $window) { throw 'NPP did not relaunch.' }
    $surface = [System.Windows.Automation.AutomationElement]::FromHandle($window)
    Assert-Check SecondLaunch ([bool](Wait-RoutingButton $stopLabel 30) -and
        (Read-TcpPath $original) -eq 'PROXIED' -and (Read-TcpPath $relocatedFile) -eq 'PROXIED')
}
catch { $checks.Error = $_.ToString() + [Environment]::NewLine + $_.ScriptStackTrace }
finally {
    if ($npp -and -not $npp.HasExited) {
        try {
            if ($surface -and (Find-Control 'ToggleRouting').Current.Name -eq $stopLabel) {
                $stopButton = Wait-RoutingButton $stopLabel
                if ($stopButton) {
                    $stopButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    $null = Wait-RoutingButton $startLabel
                }
            }
            $null = $npp.CloseMainWindow()
            if (-not $npp.WaitForExit(8000)) { Stop-Process -Id $npp.Id -Force }
        } catch { $checks.CleanupError = $_.ToString() }
    }
    if ($server -and -not $server.HasExited) {
        New-Item -ItemType File -Path (Join-Path $fixture 'stop') -Force | Out-Null
        if (-not $server.WaitForExit(5000)) { Stop-Process -Id $server.Id -Force }
    }
    if (Test-Path -LiteralPath $registry) { Remove-Item -LiteralPath $registry }
    if (Test-Path -LiteralPath $originalRegistry) { Remove-Item -LiteralPath $originalRegistry }
    $checks | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $results 'checks.json') -Encoding UTF8
}
if ($checks.Values | Where-Object { $_ -ne $true }) { exit 1 }
