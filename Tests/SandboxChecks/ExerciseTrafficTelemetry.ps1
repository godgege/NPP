param(
    [Parameter(Mandatory)][string] $SharedDirectory,
    [string] $ApplicationDirectory = (Join-Path $SharedDirectory 'NPP')
)

$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Sandbox only.' }
if (Get-Process NPP -ErrorAction SilentlyContinue) { throw 'Exit other NPP instances in this sandbox first.' }

$results = Join-Path $SharedDirectory 'ui'
$root = Join-Path $env:TEMP ('NppTelemetry-' + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'NPP'
$workers = Join-Path $root 'Applications\Development Tools\Antigravity IDE\Stable Channel\Windows x64\Extended Workspace Builds\Workers'
$fixture = Join-Path $root 'Fixture'
$selected = Join-Path $workers 'SelectedProbe.exe'
$logs = Join-Path $root 'logging'
$checks = [ordered]@{}
$npp = $null
$server = $null

function Wait-For($Operation, [int] $Seconds = 15) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = & $Operation
        if ($value) { return $value }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
}

function Find-Element($Root, $Property, [string] $Value) {
    $condition = New-Object System.Windows.Automation.PropertyCondition($Property, $Value)
    return $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Read-LocalLogs {
    Get-ChildItem -LiteralPath $logs -File -Filter 'application-session-*.log' | ForEach-Object {
        $stream = [IO.File]::Open($_.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        $reader = [IO.StreamReader]::new($stream)
        try { $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
}

try {
    New-Item -ItemType Directory -Path $results, $root, $workers, $fixture, $logs, (Join-Path $root 'data') -Force | Out-Null
    Copy-Item -LiteralPath $ApplicationDirectory -Destination $app -Recurse
    $fixtureExe = Join-Path $fixture 'NPP.Sandbox.Checks.exe'
    Copy-Item -LiteralPath (Join-Path $SharedDirectory 'Fixture\NPP.Sandbox.Checks.exe') -Destination $fixtureExe
    Copy-Item -LiteralPath $fixtureExe -Destination $selected
    New-Item -ItemType File -Path (Join-Path $root '.portable') | Out-Null
    Set-Content -LiteralPath (Join-Path $logs 'application20261201.log') -Value 'old daily log'
    Set-Content -LiteralPath (Join-Path $logs 'application-notes.log') -Value 'unrelated'

    $server = Start-Process -FilePath $fixtureExe -ArgumentList ('proxy-only "{0}"' -f $fixture) -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $results 'fixture-errors.log')
    $fixtureReady = Join-Path $fixture 'ready.json'
    if (-not (Wait-For { (Test-Path -LiteralPath $fixtureReady) -and (Get-Item -LiteralPath $fixtureReady).Length -gt 0 })) {
        throw 'The SOCKS5 fixture did not start.'
    }
    $proxy = Get-Content -LiteralPath $fixtureReady -Raw | ConvertFrom-Json
    $groups = @{}
    $groups["directory|$workers"] = @($selected)
    $launch = @{}
    $launch["directory|$workers"] = @{ executablePath = $selected }
    $settings = @{
        schemaVersion = 1
        runAtStartup = $false
        checkUpdateWhenOpened = $false
        routing = @{
            autoStart = $true
            proxyHost = '127.0.0.1'
            proxyPort = [string]$proxy.SocksPort
            processGroups = $groups
            applicationLaunch = $launch
            advanced = @{ enableUdp = $true }
        }
        nodes = @{ startWithNpp = $false }
    }
    [IO.File]::WriteAllText((Join-Path $root 'data\settings.json'), ($settings | ConvertTo-Json -Depth 8))
    $npp = Start-Process -FilePath (Join-Path $app 'NPP.exe') -WorkingDirectory $app -PassThru
    $running = Wait-For { (Read-LocalLogs | Out-String) -match [regex]::Escape($proxy.SocksPort.ToString()) } 30
    if (-not $running) { throw 'NPP did not log the configured SOCKS5 entry.' }

    $http = & $selected probe http '203.0.113.55' 18080 64 normal | ConvertFrom-Json
    $tls = & $selected probe tls '203.0.113.55' 18443 64 normal | ConvertFrom-Json
    $dns = & $selected probe dns '192.0.2.53' 53 64 normal | ConvertFrom-Json
    $udp = & $selected probe udp '203.0.113.55' 18081 64 normal | ConvertFrom-Json
    $checks.ProxyTransfers = [bool]($http.Success -and $tls.Success -and $dns.Success -and $udp.Success)
    @($http, $tls, $dns, $udp) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $results 'probes.json') -Encoding UTF8

    $null = Wait-For { (Read-LocalLogs | Out-String).Contains('traffic-tls.example.test') } 6
    $content = Read-LocalLogs | Out-String
    $content | Set-Content -LiteralPath (Join-Path $results 'application.log') -Encoding UTF8
    $checks.ObservedDomains = $content -match 'SelectedProbe\.exe .*traffic-http\.example\.test' -and
        $content -match 'SelectedProbe\.exe .*traffic-tls\.example\.test.*TLS SNI' -and
        $content -match 'SelectedProbe\.exe .*npp\.test'
    $checks.ObservedLiteralAddress = $content -match 'SelectedProbe\.exe .*203\.0\.113\.55:18081.*UDP'
    $checks.NoRequestPath = -not $content.Contains('fixture-private-token')
    $checks.StartupCleanup = -not (Test-Path -LiteralPath (Join-Path $logs 'application20261201.log')) -and
        (Get-Content -LiteralPath (Join-Path $logs 'application-notes.log') -Raw).Trim() -eq 'unrelated'

    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TelemetryWindow {
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
}
'@
    $window = Wait-For { $npp.Refresh(); if ($npp.MainWindowHandle -ne 0) { $npp.MainWindowHandle } }
    if (-not $window) { throw 'NPP did not create a window.' }
    $surface = [System.Windows.Automation.AutomationElement]::FromHandle($window)
    $automationId = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $rate = Wait-For { Find-Element $surface $automationId 'ApplicationInboundRate' }
    if (-not $rate) { throw 'The routed application has no inbound chart rate.' }
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    $row = $rate
    while ($row -and $row.Current.ControlType -ne [System.Windows.Automation.ControlType]::ListItem) {
        $row = $walker.GetParent($row)
    }
    if (-not $row) { throw 'The chart is not inside an application list row.' }
    $name = Find-Element $row $automationId 'ApplicationName'
    $path = Find-Element $row $automationId 'ApplicationInstallPath'
    if (-not $name -or -not $path) { throw 'The application name or path is missing.' }
    $launchButton = Find-Element $row $automationId 'ApplicationLaunchAction'
    $autoStart = Find-Element $row $automationId 'ApplicationAutoStart'
    if (-not $launchButton -or -not $autoStart) { throw 'The application launch controls are missing.' }
    $rowBounds = $row.Current.BoundingRectangle
    $rateBounds = $rate.Current.BoundingRectangle
    $launchBounds = $launchButton.Current.BoundingRectangle
    $autoStartBounds = $autoStart.Current.BoundingRectangle
    $nameBounds = $name.Current.BoundingRectangle
    $pathBounds = $path.Current.BoundingRectangle
    $dipPerPixel = 96 / [TelemetryWindow]::GetDpiForWindow($window)
    $height = $rowBounds.Height * $dipPerPixel
    $checks.CompactRow = [Math]::Abs($height - 56) -lt 0.5
    $rowCenter = $rowBounds.Top + $rowBounds.Height / 2
    $checks.RightControlsVerticallyCentered = -not (@($rateBounds, $launchBounds, $autoStartBounds) |
        Where-Object { [Math]::Abs(($_.Top + $_.Height / 2 - $rowCenter) * $dipPerPixel) -ge 1 })
    $textCenter = ($nameBounds.Top + $pathBounds.Bottom) / 2
    $checks.NameAndPathVerticallyCentered = [Math]::Abs(($textCenter - $rowCenter) * $dipPerPixel) -lt 1
    # The 112 DIP chart and 10 DIP gap precede the rate label.
    $chartLeft = $rateBounds.Left - (112 + 10) / $dipPerPixel
    $checks.PathStaysInsideTextColumn = $pathBounds.Top -ge $nameBounds.Bottom -and
        $pathBounds.Bottom -le $rowBounds.Bottom -and $pathBounds.Right -le $chartLeft -and
        [Math]::Abs(($pathBounds.Left - $nameBounds.Left) * $dipPerPixel) -lt 1
    $checks.LaunchControlsGap = [Math]::Abs(($autoStartBounds.Left - $launchBounds.Right) * $dipPerPixel - 10) -le 1
    # A 1 DIP divider with identical 14 DIP margins separates the rate from the launch button.
    $checks.TrafficAndLaunchGroupGap = [Math]::Abs(($launchBounds.Left - $rateBounds.Right) * $dipPerPixel - 29) -le 1
    $activeRate = $null
    for ($attempt = 0; $attempt -lt 5 -and -not $activeRate; $attempt++) {
        $null = & $selected probe http '203.0.113.55' 18080 64 normal
        $activeRate = Wait-For { if ($rate.Current.Name -match '^\d[\d.,]*\s+(KiB|MiB)/s$') { $rate.Current.Name } } 2
    }
    $checks.MeasuredInboundRate = -not [string]::IsNullOrWhiteSpace($activeRate)
    [ordered]@{
        Height = $height
        Row = $rowBounds.ToString()
        Rate = $rateBounds.ToString()
        Launch = $launchBounds.ToString()
        AutoStart = $autoStartBounds.ToString()
        Name = $nameBounds.ToString()
        Path = $pathBounds.ToString()
        ObservedRate = $activeRate
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'row-layout.json') -Encoding UTF8

    $logButton = Find-Element $surface $automationId 'LogNavButton'
    if (-not $logButton) {
        $logButton = Find-Element $surface ([System.Windows.Automation.AutomationElement]::NameProperty) ([string][char]0x65e5 + [char]0x5fd7)
    }
    if (-not $logButton) { throw 'Cannot switch to the log page.' }
    $logButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $checks.DomainInDefaultLogView = [bool](Wait-For {
        $condition = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
        $surface.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) |
            Where-Object { $_.Current.Name -like '*traffic-http.example.test*' } | Select-Object -First 1
    } 8)
}
catch {
    $checks.Error = $_.ToString()
}
finally {
    if ($npp -and -not $npp.HasExited) {
        $npp.Kill()
        $npp.WaitForExit(5000) | Out-Null
    }
    if ($server -and -not $server.HasExited) {
        New-Item -ItemType File -Path (Join-Path $fixture 'stop') -Force | Out-Null
        if (-not $server.WaitForExit(5000)) { $server.Kill() }
    }
    $checks | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'checks.json') -Encoding UTF8
}

if ($checks.Contains('Error') -or $checks.Values -contains $false) { exit 1 }
