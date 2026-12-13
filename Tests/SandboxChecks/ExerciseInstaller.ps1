param(
    [Parameter(Mandatory)][string] $PackagePath,
    [Parameter(Mandatory)][string] $CertificatePath,
    [string] $UpgradePackagePath,
    [string] $UpgradeCertificatePath,
    [string] $ResultsDirectory = 'C:\NPP-Audit\MSIX',
    [switch] $ExerciseRouting,
    [string] $ProbePath,
    [switch] $ExerciseNodes
)
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Run this check inside a disposable Windows Sandbox.' }
$name = 'NPP.Desktop.Dev'
if (Get-AppxPackage -Name $name) { throw 'A previous test package is installed in this sandbox.' }
if (Get-Process -Name NPP -ErrorAction SilentlyContinue) { throw 'Another NPP process is running.' }
[IO.Directory]::CreateDirectory($ResultsDirectory) | Out-Null
$log = Join-Path $ResultsDirectory 'msix-checks.log'
function Report([string] $message) { $message | Tee-Object -FilePath $log -Append | Write-Output }
function Wait-For([scriptblock] $condition, [string] $description) {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        if (& $condition) { Report "PASS: $description"; return }
        Start-Sleep -Milliseconds 400
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out: $description"
}
function Read-SystemState {
    $drivers = @(Get-CimInstance Win32_SystemDriver | Where-Object {
        $_.Name -match '^(netfilter2|npp)' -or $_.PathName -match 'nfdriver\.sys|NPP\.Desktop'
    } | Sort-Object Name | Select-Object Name, PathName, State)
    $files = @(Get-ChildItem -LiteralPath "$env:SystemRoot\System32\drivers" -File |
        Where-Object Name -match '^(netfilter2|nfdriver|npp).*\.sys$' |
        Sort-Object Name | ForEach-Object { "$($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" })
    $rules = @(Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {
        $_.DisplayName -match 'NPP|v2rayN' -or $_.Name -match '[\\]NPP\.Desktop'
    } |
        Sort-Object Name | Select-Object Name, DisplayName)
    $tasks = @(Get-ScheduledTask | Where-Object TaskName -Like 'NPP*' | Sort-Object TaskName | Select-Object TaskName,TaskPath)
    $services = @(Get-CimInstance Win32_Service | Where-Object Name -like 'NppRoutingDriverHost*' |
        Sort-Object Name | Select-Object Name,PathName,StartMode)
    $proxy = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $legacyData = Test-Path -LiteralPath "$env:LOCALAPPDATA\NPP"
    return [ordered]@{ Drivers=$drivers; Services=$services; Files=$files; Firewall=$rules; Tasks=$tasks; LegacyData=$legacyData
        SystemProxy=($proxy | Select-Object ProxyEnable, ProxyServer, AutoConfigURL) } | ConvertTo-Json -Depth 6 -Compress
}
function Start-TestPackage($pkg) {
    $expectedExe = Join-Path $pkg.InstallLocation 'NPP.exe'
    Start-Process -FilePath explorer.exe -ArgumentList "shell:AppsFolder\$($pkg.PackageFamilyName)!NPP"
    Wait-For { Get-Process NPP -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -eq $expectedExe -and $_.MainWindowHandle -ne 0 -and $_.MainWindowTitle -eq 'NPP'
    } } 'the installed WinUI main window opened'
}
$addedCertificates = @()
$installedFullName = $null
$fixtureProcess = $null
try {
    $before = Read-SystemState
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'system-before.json'), $before)
    foreach ($path in @($CertificatePath,$UpgradeCertificatePath) | Where-Object { $_ }) {
        $cer = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Get-Item -LiteralPath $path).FullName)
        $certPath = "Cert:\LocalMachine\TrustedPeople\$($cer.Thumbprint)"
        if (!(Test-Path -LiteralPath $certPath)) {
            Import-Certificate -FilePath $path -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
            $addedCertificates += $certPath
        }
        $cer.Dispose()
    }
    Add-AppxPackage -Path $PackagePath
    $pkg = Get-AppxPackage -Name $name
    if (!$pkg) { throw 'The expected development package was not registered.' }
    $installedFullName = $pkg.PackageFullName
    $familyRoot = Join-Path "$env:LOCALAPPDATA\Packages" $pkg.PackageFamilyName
    $startupKey = "HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\$($pkg.PackageFamilyName)\NppStartup"
    $localState = Join-Path $familyRoot 'LocalState'
    Start-TestPackage $pkg
    Wait-For { Test-Path -LiteralPath (Join-Path $localState '.data-imported-v1') } 'NPP initialized package LocalState'
    $nodeConfig = Join-Path $localState 'clients\v2rayN\guiConfigs'
    [IO.Directory]::CreateDirectory($nodeConfig) | Out-Null
    [IO.File]::WriteAllText((Join-Path $nodeConfig 'audit.txt'), 'MSIX data survives upgrade')
    $process = Get-Process NPP | Where-Object Path -eq (Join-Path $pkg.InstallLocation 'NPP.exe')
    Stop-Process -Id $process.Id -Force
    $process.WaitForExit()
    if ($UpgradePackagePath) {
        Add-AppxPackage -Path $UpgradePackagePath
        $new = Get-AppxPackage -Name $name
        if ($new.PackageFamilyName -ne $pkg.PackageFamilyName -or [version]$new.Version -le [version]$pkg.Version) {
            throw 'The upgrade must install a newer version in the same package family.'
        }
        $pkg = $new
        $installedFullName = $new.PackageFullName
        if ([IO.File]::ReadAllText((Join-Path $nodeConfig 'audit.txt')) -ne 'MSIX data survives upgrade') { throw 'Upgrade lost node data.' }
        Report 'PASS: in-place upgrade preserved user data'
    }
    if ($ExerciseRouting -or $ExerciseNodes) {
        $target = Join-Path $env:SystemRoot 'System32\whoami.exe'
        $port = 10808
        if ($ExerciseRouting -and $ProbePath) {
            $fixtureDir = [IO.Directory]::CreateDirectory((Join-Path $env:TEMP ('NPP-MsixProbe-' + [guid]::NewGuid().ToString('N')))).FullName
            $target = Join-Path $fixtureDir 'SelectedProbe.exe'
            Copy-Item -LiteralPath $ProbePath -Destination $target
            $fixtureProcess = Start-Process -FilePath $ProbePath -ArgumentList @('proxy-only',('"{0}"' -f $fixtureDir)) -PassThru -WindowStyle Hidden
            Wait-For { Test-Path -LiteralPath (Join-Path $fixtureDir 'ready.json') } 'the isolated loopback SOCKS5 test server is ready'
            $fixture = Get-Content -LiteralPath (Join-Path $fixtureDir 'ready.json') -Raw | ConvertFrom-Json
            $port = $fixture.SocksPort
        }
        $source = 'file|' + $target
        $groups = @{}; $groups[$source] = @($target)
        $manual = @{}; $manual[$source] = $null
        $config = @{ schemaVersion=1; runAtStartup=$false; exitWhenClosed=$true; routing=@{
            autoStart=[bool]$ExerciseRouting; proxyHost='127.0.0.1'; proxyPort=[string]$port; manualApplicationTargets=$manual;
            advanced=@{bypassLan=$false}; processGroups=$groups }; nodes=@{startWithNpp=[bool]$ExerciseNodes} }
        if ($ExerciseNodes) {
            [IO.File]::WriteAllText((Join-Path $nodeConfig 'guiNConfig.json'), '{"SystemProxyItem":{"SysProxyType":2}}')
        }
        $settingsDir = [IO.Directory]::CreateDirectory((Join-Path $localState 'data')).FullName
        [IO.File]::WriteAllText((Join-Path $settingsDir 'settings.json'), ($config | ConvertTo-Json -Depth 8))
    }
    Start-TestPackage $pkg
    if ($ExerciseRouting) {
        Wait-For {
            $latest = Get-ChildItem -LiteralPath (Join-Path $localState 'logging') -Filter 'application*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            $latest -and (Select-String -LiteralPath $latest.FullName -SimpleMatch '已启用 1 条精确路径' -Encoding utf8 -Quiet)
        } 'installed NPP started the real routing driver'
        if ($ProbePath) {
            foreach ($protocol in 'tcp','udp') {
                $probe = (& $target probe $protocol $fixture.Address 443 32 normal) | ConvertFrom-Json
                if (!$probe.Success -or $probe.Prefix -ne 'PROXIED') {
                    throw "Packaged NPP failed the $protocol traffic test: $($probe | ConvertTo-Json -Compress)"
                }
                Report "PASS: the selected process used the test SOCKS5 proxy for $protocol"
            }
        }
    }
    if ($ExerciseNodes) {
        $nodeExe = Join-Path $localState 'clients\v2rayN\v2rayN.exe'
        Wait-For {
            (Get-Process v2rayN -ErrorAction SilentlyContinue | Where-Object Path -eq $nodeExe) -and
            (Get-ChildItem -LiteralPath (Join-Path $localState 'logging') -Filter '*.log' |
                Select-String -SimpleMatch '内置 v2rayN 已启动' -Encoding utf8 -Quiet)
        } 'the bundled node client is running from package data'
    }
    # Exercise removal with NPP still open. This cannot rely on a graceful application exit.
    $installedExe = Join-Path $pkg.InstallLocation 'NPP.exe'
    $installedDirectory = $pkg.InstallLocation
    Remove-AppxPackage -Package $installedFullName
    $installedFullName = $null
    Wait-For { !(Get-AppxPackage -Name $name) -and !(Test-Path -LiteralPath $familyRoot) } 'uninstall removed registration and the package user-data directory'
    Wait-For { !(Test-Path -LiteralPath $startupKey) } 'the package login startup registration was removed'
    Wait-For { !(Get-Process NPP -ErrorAction SilentlyContinue | Where-Object Path -eq $installedExe) } 'the packaged process exited'
    if ($ExerciseNodes) { Wait-For { !(Get-Process v2rayN -ErrorAction SilentlyContinue | Where-Object Path -eq $nodeExe) } 'the bundled node client exited' }
    Wait-For { !(Test-Path -LiteralPath $installedDirectory) } 'Windows removed the installed application directory'
    Wait-For { (Read-SystemState) -ceq $before } 'services, drivers, firewall rules, scheduled tasks, system proxy and legacy data match the baseline'
    Report 'PASS: MSIX lifecycle complete'
}
catch {
    Report ("FAIL: " + $_.Exception.Message)
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'system-after.json'), (Read-SystemState))
    if ($localState -and (Test-Path -LiteralPath (Join-Path $localState 'logging'))) {
        Get-ChildItem -LiteralPath (Join-Path $localState 'logging') -File |
            Copy-Item -Destination $ResultsDirectory
    }
    if ($fixtureDir -and (Test-Path -LiteralPath (Join-Path $fixtureDir 'observations.json'))) {
        Copy-Item -LiteralPath (Join-Path $fixtureDir 'observations.json') -Destination $ResultsDirectory
    }
    throw
}
finally {
    if ($fixtureProcess) {
        [IO.File]::WriteAllText((Join-Path $fixtureDir 'stop'), '')
        if (!$fixtureProcess.WaitForExit(5000)) { $fixtureProcess.Kill(); $fixtureProcess.WaitForExit() }
        $fixtureProcess.Dispose()
        if ([IO.Path]::GetDirectoryName($target) -eq $fixtureDir) { Remove-Item -LiteralPath $target -Force }
    }
    if ($installedFullName) { Remove-AppxPackage -Package $installedFullName -ErrorAction Continue }
    foreach ($path in $addedCertificates) { Remove-Item -LiteralPath $path -ErrorAction Continue }
}
