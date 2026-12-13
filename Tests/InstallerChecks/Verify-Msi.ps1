[CmdletBinding()]
param([Parameter(Mandatory)][string] $PackagePath)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $PackagePath
if ((Get-AuthenticodeSignature -LiteralPath $file.FullName).Status -ne 'NotSigned') {
    throw 'Expected an unsigned MSI.'
}

function Read-MsiField([string] $Query, [switch] $All) {
    $view = $record = $null
    try {
        $view = $database.OpenView($Query)
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            $record.StringData(1)
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
            $record = $null
            if (-not $All) { break }
        }
    } finally {
        if ($record) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
        if ($view) {
            [void]$view.Close()
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
        }
    }
}

$installer = $database = $summary = $null
try {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.OpenDatabase($file.FullName, 0)
    $summary = $database.SummaryInformation(0)
    if ($summary.Property(7) -ne 'x64;2052') { throw 'Expected a Chinese x64 installer.' }

    $allUsers = Read-MsiField 'SELECT `Value` FROM `Property` WHERE `Property` = ''ALLUSERS'''
    $upgradeCode = Read-MsiField 'SELECT `Value` FROM `Property` WHERE `Property` = ''UpgradeCode'''
    if ($allUsers -ne '1' -or $upgradeCode -ne '{2423BAE3-544B-51A3-B4C1-D0855178CABE}') {
        throw 'Expected the per-machine NPP upgrade family.'
    }
    if (([int]$summary.Property(15) -band 8) -ne 0) {
        throw 'A per-machine package must allow Windows Installer elevation.'
    }
    $exeComponent = Read-MsiField 'SELECT `Component`.`ComponentId` FROM `File`,`Component` WHERE `File`.`FileName` = ''NPP.exe'' AND `File`.`Component_` = `Component`.`Component`'
    if ($exeComponent -ne '{49AFB576-1689-00EB-302C-136E071A473F}') {
        throw 'The application must have its stable MSI component for login startup detection.'
    }
    if ((Read-MsiField 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory` = ''INSTALLFOLDER''') -ne 'ProgramFiles64Folder') {
        throw 'Invalid x64 installation folder.'
    }
    if (-not (Read-MsiField 'SELECT `Shortcut` FROM `Shortcut` WHERE `Shortcut` = ''NppStart''')) {
        throw 'Missing Start menu shortcut.'
    }
    $limitUi = Read-MsiField 'SELECT `Value` FROM `Property` WHERE `Property` = ''LIMITUI'''
    $arpNoModify = Read-MsiField 'SELECT `Value` FROM `Property` WHERE `Property` = ''ARPNOMODIFY'''
    $tables = @(Read-MsiField 'SELECT `Name` FROM `_Tables`' -All)
    if ($limitUi -ne '1' -or $arpNoModify -ne '1' -or
        ($tables | Where-Object { $_ -in 'Dialog','Control','ControlEvent','EventMapping','TextStyle','InstallUISequence' })) {
        throw 'Expected the built-in Windows Installer Basic UI without authored dialogs.'
    }
    if (-not (Read-MsiField 'SELECT `Action` FROM `InstallExecuteSequence` WHERE `Action` = ''RemoveExistingProducts''')) {
        throw 'Missing the Windows Installer major upgrade action.'
    }
    if ((Read-MsiField 'SELECT `Value` FROM `Property` WHERE `Property` = ''REINSTALLMODE''') -ne 'amus') {
        throw 'An upgrade must reinstall every bundled file after removing the old product.'
    }
    if ((Read-MsiField 'SELECT `Cabinet` FROM `Media` WHERE `DiskId` = 1') -ne '#npp.cab' -or
        -not (Read-MsiField 'SELECT `Name` FROM `_Streams` WHERE `Name` = ''npp.cab''')) {
        throw 'Expected an embedded application payload.'
    }
    $files = @(Read-MsiField 'SELECT `FileName` FROM `File`' -All)
    foreach ($name in 'NPP.exe','NPP.DriverHost.exe','NPP.pri','Redirector.bin','nfapi.dll','nfdriver.sys',
        'coreclr.dll','Microsoft.UI.Xaml.dll','Microsoft.UI.pri','Microsoft.UI.Xaml.Controls.pri','Microsoft.WindowsAppRuntime.pri',
        'Microsoft.Win32.TaskScheduler.dll','v2rayN.exe') {
        if ($name -notin $files) {
            throw "The MSI is missing $name."
        }
    }
    $actions = @(Read-MsiField 'SELECT `Action` FROM `CustomAction`' -All)
    $cleanupType = Read-MsiField 'SELECT `Type` FROM `CustomAction` WHERE `Action` = ''NppRemoveUserData'''
    $cleanupSource = Read-MsiField 'SELECT `Source` FROM `CustomAction` WHERE `Action` = ''NppRemoveUserData'''
    $cleanupTarget = Read-MsiField 'SELECT `Target` FROM `CustomAction` WHERE `Action` = ''NppRemoveUserData'''
    $cleanupBinary = Read-MsiField 'SELECT `Name` FROM `Binary` WHERE `Name` = ''NppMsiCleanup'''
    $cleanupCondition = Read-MsiField 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action` = ''NppRemoveUserData'''
    $cleanupSequence = [int](Read-MsiField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''NppRemoveUserData''')
    $folderType = Read-MsiField 'SELECT `Type` FROM `CustomAction` WHERE `Action` = ''NppSetInstallFolder'''
    $folderSource = Read-MsiField 'SELECT `Source` FROM `CustomAction` WHERE `Action` = ''NppSetInstallFolder'''
    $folderTarget = Read-MsiField 'SELECT `Target` FROM `CustomAction` WHERE `Action` = ''NppSetInstallFolder'''
    $folderCondition = Read-MsiField 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action` = ''NppSetInstallFolder'''
    $folderSequence = [int](Read-MsiField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''NppSetInstallFolder''')
    $installInitialize = [int](Read-MsiField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''InstallInitialize''')
    $installFinalize = [int](Read-MsiField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''InstallFinalize''')
    if ($actions.Count -ne 2 -or $cleanupType -ne '17985' -or $cleanupSource -ne 'NppMsiCleanup' -or
        $cleanupTarget -ne 'RemoveNppUserData' -or !$cleanupBinary -or
        $cleanupCondition -cne 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE' -or
        $folderType -ne '51' -or $folderSource -ne 'NppRemoveUserData' -or $folderTarget -cne '[INSTALLFOLDER]' -or
        $folderCondition -cne $cleanupCondition -or $installInitialize -le 0 -or
        $folderSequence -le $installInitialize -or $cleanupSequence -le $folderSequence -or $cleanupSequence -ge $installFinalize) {
        throw 'Expected an impersonated commit action that clears user data on standalone uninstall only.'
    }
    Write-Output 'PASS: unsigned x64 MSI, built-in Basic UI, upgrade family, embedded files and standalone uninstall cleanup.'
} finally {
    foreach ($item in $summary,$database,$installer) {
        if ($item) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) }
    }
}
