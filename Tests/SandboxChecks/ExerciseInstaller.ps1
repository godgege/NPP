param(
    [Parameter(Mandatory)][string] $MsiPath,
    [string] $UpgradeMsiPath,
    [string] $ResultsDirectory = 'C:\NPP-Audit\Installer',
    [switch] $KeepData
)
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'This test must run inside Windows Sandbox.' }

function Read-MsiPackage([string] $PackagePath) {
    $path = [IO.Path]::GetFullPath($PackagePath)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "The MSI file is missing: $path" }
    $installer = $database = $view = $record = $null
    $identity = @{ Path = $path }
    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($path, 0))
        foreach ($property in @('ProductCode', 'ProductVersion', 'UpgradeCode', 'ProductName')) {
            $query = "SELECT ``Value`` FROM ``Property`` WHERE ``Property``='$property'"
            $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($query))
            $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
            $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
            if ($null -eq $record) { throw "MSI property '$property' is missing from $path" }
            $identity[$property] = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
            [Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) | Out-Null
            $record = $null
            [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) | Out-Null
            $view = $null
        }
    }
    finally {
        foreach ($item in @($record, $view, $database, $installer)) {
            if ($null -ne $item -and [Runtime.InteropServices.Marshal]::IsComObject($item)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) | Out-Null
            }
        }
    }
    if ($identity.ProductName -ne 'NPP') { throw "The test requires an NPP MSI: $path" }
    return [pscustomobject]$identity
}

function Installed-Npp {
    return @(Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'NPP' -and $_.SystemComponent -ne 1 })
}

function Invoke-Msi([string] $Action, [string] $Package, [string] $LogName, [switch] $PreserveUserData) {
    $arguments = @($Action, ('"{0}"' -f $Package), '/qn', '/norestart', '/L*v', ('"{0}"' -f (Join-Path $ResultsDirectory $LogName)))
    if ($PreserveUserData) { $arguments += 'NPP_KEEP_DATA=1' }
    $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    try { return $process.ExitCode }
    finally { $process.Dispose() }
}

$initialPackage = Read-MsiPackage $MsiPath
$upgradePackage = $null
if ($UpgradeMsiPath) {
    $upgradePackage = Read-MsiPackage $UpgradeMsiPath
    if ($initialPackage.UpgradeCode -ne $upgradePackage.UpgradeCode -or
        $initialPackage.ProductCode -eq $upgradePackage.ProductCode -or
        [version]$initialPackage.ProductVersion -ge [version]$upgradePackage.ProductVersion) {
        throw 'The upgrade MSI must have the same UpgradeCode, a different ProductCode and a newer version.'
    }
}
if (@(Installed-Npp).Count -ne 0) { throw 'Refusing to replace an existing installed NPP instance.' }
if (@(Get-Process NPP,v2rayN -ErrorAction SilentlyContinue).Count -ne 0) { throw 'Close the sandbox NPP and v2rayN processes before testing installation.' }
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $ResultsDirectory) { throw 'Use a fresh installer test result directory.' }
New-Item -ItemType Directory -Path $ResultsDirectory | Out-Null

$checks = [Collections.Generic.List[object]]::new()
function Check([string] $Name, [bool] $Passed, $Evidence = $null) {
    $checks.Add([pscustomobject]@{ Name = $Name; Passed = $Passed; Evidence = $Evidence })
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'installer-checks.json'), (ConvertTo-Json -InputObject @($checks.ToArray()) -Depth 8))
}

$localAppData = (Get-Item -LiteralPath ([Environment]::GetFolderPath('LocalApplicationData'))).FullName
$dataRoot = Join-Path $localAppData 'NPP'
$testId = [guid]::NewGuid().ToString('N')
$backupName = 'NPP.installer-test-backup-' + $testId
$backupPath = Join-Path $localAppData $backupName
$residueName = 'NPP.installer-test-residue-' + $testId
$settingsPath = Join-Path $dataRoot 'data\settings.json'
$clientCache = Join-Path $dataRoot 'clients\v2rayN\installer-cache.txt'
$subscription = Join-Path $dataRoot 'clients\v2rayN\guiConfigs\installer-subscription.json'

function Test-UserData {
    if (-not (Test-Path -LiteralPath $settingsPath) -or -not (Test-Path -LiteralPath $clientCache) -or -not (Test-Path -LiteralPath $subscription)) { return $false }
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    return $settings.routing.proxyPort -eq '18085' -and [IO.File]::ReadAllText($clientCache) -eq $testId -and [IO.File]::ReadAllText($subscription) -eq $testId
}

$startupTasks = @{}
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
foreach ($taskName in @('NPP Startup', "NPP Startup - $userSid")) {
    if (Get-ScheduledTask -TaskPath '\' -TaskName $taskName -ErrorAction SilentlyContinue) {
        $startupTasks[$taskName] = Export-ScheduledTask -TaskPath '\' -TaskName $taskName
    }
}
$runKeyPath = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$legacyRunValue = $null
$runKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($runKeyPath)
if ($runKey) {
    try {
        $legacyRunValue = $runKey.GetValue('NPP', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($null -ne $legacyRunValue) { $legacyRunKind = $runKey.GetValueKind('NPP') }
    }
    finally { $runKey.Dispose() }
}

$fixtureOwnsDataRoot = $false
$activePackage = $null
$application = $null
$launcher = $null
$installedExecutable = $null
$attemptedLaunch = $false
try {
    if (Test-Path -LiteralPath $dataRoot) {
        # Keep the actual profile outside the uninstall target for the entire test.
        Rename-Item -LiteralPath $dataRoot -NewName $backupName
        Write-Output "Original sandbox data moved to $backupPath"
    }
    $fixtureOwnsDataRoot = $true
    foreach ($path in @($settingsPath, $clientCache, $subscription)) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
    }
    [IO.File]::WriteAllText($settingsPath, '{"schemaVersion":1,"runAtStartup":false,"checkUpdateWhenOpened":false,"routing":{"autoStart":false,"proxyPort":"18085"}}')
    [IO.File]::WriteAllText((Join-Path $dataRoot '.data-imported-v1'), '1')
    [IO.File]::WriteAllText($clientCache, $testId)
    [IO.File]::WriteAllText($subscription, $testId)

    $installExit = Invoke-Msi '/i' $initialPackage.Path 'install.log'
    $installed = $installExit -in @(0, 3010)
    Check 'the administrator MSI installs successfully over a synthetic user profile' $installed $installExit
    if (-not $installed) { throw 'MSI installation failed; inspect install.log.' }
    $activePackage = $initialPackage
    $records = @(Installed-Npp)
    Check 'the MSI registers one visible installed NPP product' ($records.Count -eq 1) @($records | Select-Object DisplayName, DisplayVersion, InstallLocation)
    if ($records.Count -ne 1) { throw 'Cannot identify the visible application registration.' }
    $installedRoot = $records[0].InstallLocation
    Check 'a silent machine installation defaults to Program Files' ($installedRoot.StartsWith($env:ProgramFiles.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) $installedRoot
    $installedLauncher = Join-Path $installedRoot 'NPP.exe'
    $installedExecutable = Join-Path $installedRoot 'current\NPP.exe'
    Check 'the machine installation contains its launcher and current application runtime' ((Test-Path -LiteralPath $installedLauncher) -and (Test-Path -LiteralPath $installedExecutable)) @($installedLauncher, $installedExecutable)
    if (-not (Test-Path -LiteralPath $installedExecutable)) { throw 'The installed application runtime is missing.' }
    $runtimeDirectory = Split-Path -Parent $installedExecutable
    Check 'the machine installation contains the self-contained runtime and native routing files' ((Test-Path -LiteralPath (Join-Path $runtimeDirectory 'hostfxr.dll')) -and (Test-Path -LiteralPath (Join-Path $runtimeDirectory 'Redirector.bin')) -and (Test-Path -LiteralPath (Join-Path $runtimeDirectory 'bin\nfdriver.sys')))
    $attemptedLaunch = $true
    $launcher = Start-Process -FilePath $installedLauncher -WorkingDirectory $installedRoot -WindowStyle Hidden -PassThru
    $startTimer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 250
        $application = Get-Process NPP -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExecutable } | Select-Object -First 1
    } while ($null -eq $application -and $startTimer.Elapsed.TotalSeconds -lt 15)
    if ($application) { Start-Sleep -Seconds 3; $application.Refresh() }
    Check 'the installed launcher starts the application without an external .NET runtime' ($null -ne $application -and -not $application.HasExited) $(if ($application) { $application.Id } else { 'runtime did not start' })
    Check 'launching the installed application retains the settings, cache and subscription probes' (Test-UserData)
    if ($application -and -not $application.HasExited) {
        Stop-Process -Id $application.Id -Force
        if (-not $application.WaitForExit(10000)) { throw 'The installed test application is still running.' }
    }

    if ($upgradePackage) {
        $upgradeExit = Invoke-Msi '/i' $upgradePackage.Path 'upgrade.log'
        $upgraded = $upgradeExit -in @(0, 3010)
        Check 'the MSI major upgrade succeeds' $upgraded $upgradeExit
        if (-not $upgraded) { throw 'MSI major upgrade failed; inspect upgrade.log.' }
        $activePackage = $upgradePackage
        $upgradedRecords = @(Installed-Npp)
        Check 'the major upgrade replaces the older product registration' ($upgradedRecords.Count -eq 1 -and $upgradedRecords[0].UninstallString -like "*$($upgradePackage.ProductCode)*")
        Check 'the major upgrade preserves settings, cache and subscription probes' (Test-UserData)
    }
}
catch { Check 'installer verification completed without an unexpected exception' $false $_.Exception.ToString() }
finally {
    try {
        if ($application) {
            $application.Refresh()
            if (-not $application.HasExited) { Stop-Process -Id $application.Id -Force; $application.WaitForExit(10000) | Out-Null }
            $application.Dispose()
        }
        if ($launcher) { $launcher.Dispose() }
        if ($activePackage) {
            $uninstallExit = Invoke-Msi '/x' $activePackage.ProductCode 'uninstall.log' -PreserveUserData:$KeepData
            Check 'the test installation uninstalls successfully' ($uninstallExit -in @(0, 3010)) $uninstallExit
            Check 'uninstallation removes the registered product and installed executable' (@(Installed-Npp).Count -eq 0 -and ($null -eq $installedExecutable -or -not (Test-Path -LiteralPath $installedExecutable)))
            if ($KeepData) {
                Check 'NPP_KEEP_DATA=1 preserves the settings, cache and subscription after silent uninstall' (Test-UserData) $dataRoot
            }
            else {
                Check 'default uninstallation clears the synthetic NPP data directory including settings, cache and subscription' (-not (Test-Path -LiteralPath $dataRoot)) $dataRoot
            }
        }
    }
    finally {
        if ($fixtureOwnsDataRoot -and (Test-Path -LiteralPath $dataRoot)) {
            Rename-Item -LiteralPath $dataRoot -NewName $residueName
            Write-Output "Test data left for inspection at $(Join-Path $localAppData $residueName)"
        }
        if (Test-Path -LiteralPath $backupPath) { Rename-Item -LiteralPath $backupPath -NewName 'NPP' }
        if ($attemptedLaunch) {
            foreach ($taskName in $startupTasks.Keys) {
                Register-ScheduledTask -TaskPath '\' -TaskName $taskName -Xml $startupTasks[$taskName] -Force | Out-Null
            }
            if ($null -ne $legacyRunValue) {
                $runKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($runKeyPath)
                try { $runKey.SetValue('NPP', $legacyRunValue, $legacyRunKind) }
                finally { $runKey.Dispose() }
            }
        }
    }
}
if (@($checks | Where-Object { -not $_.Passed }).Count -gt 0) { exit 1 }
exit 0
