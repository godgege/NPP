param([string] $SourceMsi)
$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ([string]::IsNullOrWhiteSpace($SourceMsi)) {
    $SourceMsi = (Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'dist') -Filter 'NPP-*.msi' -File -Recurse |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}
if (-not (Test-Path -LiteralPath $SourceMsi -PathType Leaf)) { throw 'A complete NPP MSI is required.' }
$resultRoot = Join-Path $sourceRoot ('Tests\results\InstallerPolicy-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($resultRoot) | Out-Null
$fixtureMsi = Join-Path $resultRoot 'NPP-policy.msi'
Copy-Item -LiteralPath $SourceMsi -Destination $fixtureMsi
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $sourceRoot 'scripts\build.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { throw ($errors | Out-String) }
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [Management.Automation.Language.FunctionDefinitionAst] -and $statement.Name -eq 'Set-MsiMachineInstallPolicy') {
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}
function Msi-Query([string] $Path, [string] $Query, [switch] $Write) {
    $installer = $database = $view = $record = $null
    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, [int]$Write.IsPresent))
        $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Query))
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        if ($Write) { $database.GetType().InvokeMember('Commit', 'InvokeMethod', $null, $database, $null) | Out-Null; return }
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if ($record) { return $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1) }
    }
    finally {
        foreach ($item in @($record, $view, $database, $installer)) {
            if ($null -ne $item -and [Runtime.InteropServices.Marshal]::IsComObject($item)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) | Out-Null
            }
        }
    }
}
$passed = 0
function Check([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    $script:passed++
    Write-Output ('PASS: ' + $Message)
}
# Reproduce the upstream template even if the input MSI has already been repaired.
Msi-Query $fixtureMsi 'UPDATE `Directory` SET `Directory_Parent`=''TARGETDIR'' WHERE `Directory`=''INSTALLFOLDER''' -Write
Msi-Query $fixtureMsi 'UPDATE `CustomAction` SET `Target`=''[INSTALLFOLDER]"[RustAppId]"[TempFolder]'' WHERE `Action`=''SetRustCleanupData''' -Write
# Exercise the cleanup condition from previously patched MSI files when it is present.
$legacyCleanupCondition = 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE AND LocalAppDataFolder'
Msi-Query $fixtureMsi ('UPDATE `InstallExecuteSequence` SET `Condition`=''{0}'' WHERE `Action`=''SetNppUserCleanupData'' OR `Action`=''NppUserCleanup''' -f $legacyCleanupCondition) -Write
$policy = Set-MsiMachineInstallPolicy -Path $fixtureMsi
Check ((Msi-Query $fixtureMsi 'SELECT `Value` FROM `Registry` WHERE `Component_`=''ArpRegistration'' AND `Name`=''UninstallString''') -eq 'msiexec.exe /x [ProductCode] /qf') 'Windows Installed Apps requests the full MSI uninstall UI'
Check ((Msi-Query $fixtureMsi 'SELECT `Value` FROM `Registry` WHERE `Component_`=''ArpRegistration'' AND `Name`=''QuietUninstallString''') -eq 'msiexec.exe /x [ProductCode] /qn') 'quiet uninstall still runs without interactive dialogs'
Check ($policy.InstallFolderParent -eq 'ProgramFiles64Folder') 'silent machine installs default to the 64-bit Program Files directory'
Check ((Msi-Query $fixtureMsi 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory`=''ProgramFiles64Folder''') -eq 'TARGETDIR') 'the standard machine directory exists in the committed MSI'
Check ((Msi-Query $fixtureMsi 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetRustCleanupData''') -eq '[INSTALLFOLDER]') 'machine cleanup handles only the program installation directory'
Check ((Msi-Query $fixtureMsi 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetNppUserCleanupData'' AND `Type`=51 AND `Source`=''NppUserCleanup''') -eq '[LocalAppDataFolder]NPP') 'the user cleanup receives one explicit NPP data path from MSI'
Check ((Msi-Query $fixtureMsi 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''NppUserCleanup'' AND `Type`=1601 AND `Source`=''RustDll''') -eq 'CleanupDeferred') 'user data cleanup runs as the installing user at commit'
$expectedCleanupCondition = $legacyCleanupCondition + ' AND NPP_KEEP_DATA <> "1"'
$setCleanupCondition = Msi-Query $fixtureMsi 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action`=''SetNppUserCleanupData'''
$runCleanupCondition = Msi-Query $fixtureMsi 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action`=''NppUserCleanup'''
Check ($setCleanupCondition -eq $expectedCleanupCondition -and $runCleanupCondition -eq $expectedCleanupCondition) 'user cleanup runs only on standalone full uninstall without a request to keep data'
$setterSequence = [int](Msi-Query $fixtureMsi 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''SetNppUserCleanupData''')
$cleanupSequence = [int](Msi-Query $fixtureMsi 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''NppUserCleanup''')
$initializeSequence = [int](Msi-Query $fixtureMsi 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''InstallInitialize''')
$finalizeSequence = [int](Msi-Query $fixtureMsi 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''InstallFinalize''')
Check (0 -lt $initializeSequence -and $initializeSequence -lt $setterSequence -and $setterSequence -lt $cleanupSequence -and $cleanupSequence -lt $finalizeSequence) 'user cleanup arguments and commit action are ordered within the MSI transaction'

$directUninstallCondition = 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE AND NOT RESUME AND UILevel = 5'
$actualDirectCondition = Msi-Query $fixtureMsi 'SELECT `Condition` FROM `InstallUISequence` WHERE `Action`=''NppUninstallDlg'' AND `Sequence`=1295'
Check ($actualDirectCondition -eq $directUninstallCondition) 'direct interactive uninstall opens the confirmation dialog before execution'
Check ((Msi-Query $fixtureMsi 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''MaintenanceTypeDlg'' AND `Control_`=''RemoveButton'' AND `Event`=''NewDialog''') -eq 'NppUninstallDlg') 'the maintenance Remove button opens the same confirmation dialog'
$checkboxProperty = Msi-Query $fixtureMsi 'SELECT `Property` FROM `Control` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control`=''KeepData'' AND `Type`=''CheckBox'''
$checkboxValue = Msi-Query $fixtureMsi 'SELECT `Value` FROM `CheckBox` WHERE `Property`=''NPP_KEEP_DATA'''
$checkboxDefault = Msi-Query $fixtureMsi 'SELECT `Property` FROM `Property` WHERE `Property`=''NPP_KEEP_DATA'''
Check ($checkboxProperty -eq 'NPP_KEEP_DATA' -and $checkboxValue -eq '1' -and $null -eq $checkboxDefault) 'the unchecked by default checkbox sets the keep-data property when selected'
Check ((Msi-Query $fixtureMsi 'SELECT `Text` FROM `Control` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control`=''KeepData''') -ceq '{\NppUninstallFont}保留用户数据') 'the Chinese checkbox label and its text style survive the MSI database round trip'
Check ((Msi-Query $fixtureMsi 'SELECT `FaceName` FROM `TextStyle` WHERE `TextStyle`=''NppUninstallFont''') -ceq 'Microsoft YaHei UI') 'the uninstall dialog specifies a font that renders the Chinese controls'
$secureProperties = (Msi-Query $fixtureMsi 'SELECT `Value` FROM `Property` WHERE `Property`=''SecureCustomProperties''') -split ';'
Check (@($secureProperties | Where-Object { $_ -eq 'NPP_KEEP_DATA' }).Count -eq 1 -and 'WIX_UPGRADE_DETECTED' -in $secureProperties) 'the keep-data property crosses into elevated execution without dropping stock secure properties'
$setRemoveMode = Msi-Query $fixtureMsi 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control_`=''Remove'' AND `Event`=''[WixUI_InstallMode]'' AND `Ordering`=1'
$removeFeatures = Msi-Query $fixtureMsi 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control_`=''Remove'' AND `Event`=''Remove'' AND `Ordering`=2'
$confirmUninstall = Msi-Query $fixtureMsi 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control_`=''Remove'' AND `Event`=''EndDialog'' AND `Ordering`=3'
Check ($setRemoveMode -eq 'Remove' -and $removeFeatures -eq 'All' -and $confirmUninstall -eq 'Return') 'confirmation selects all program features for removal before proceeding'
Check ((Msi-Query $fixtureMsi 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''NppUninstallDlg'' AND `Control_`=''Cancel'' AND `Event`=''EndDialog'' AND `Ordering`=1') -eq 'Exit') 'Cancel exits the uninstall flow'

Check ((Msi-Query $fixtureMsi 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetINSTALLFOLDER''') -eq '[VELOPACK_INSTALLDIR]') 'explicit install-directory overrides remain available'
Check ((Msi-Query $fixtureMsi 'SELECT `Value` FROM `Property` WHERE `Property`=''ALLUSERS''') -eq '1') 'the package stays a machine installation'
Check ((Msi-Query $fixtureMsi 'SELECT `Value` FROM `Property` WHERE `Property`=''ARPSYSTEMCOMPONENT''') -eq '1') 'the implementation MSI entry remains hidden behind the visible application entry'
$appliedAgain = Set-MsiMachineInstallPolicy -Path $fixtureMsi
$repeatedDirectCondition = Msi-Query $fixtureMsi 'SELECT `Condition` FROM `InstallUISequence` WHERE `Action`=''NppUninstallDlg'' AND `Sequence`=1295'
Check ($appliedAgain.CleanupArguments -eq '[INSTALLFOLDER]' -and $repeatedDirectCondition -eq $directUninstallCondition) 'applying the MSI policy twice retains the cleanup arguments and uninstall dialog route'
$unsupportedMsi = Join-Path $resultRoot 'unsupported-template.msi'
Copy-Item -LiteralPath $fixtureMsi -Destination $unsupportedMsi
Msi-Query $unsupportedMsi 'UPDATE `Directory` SET `Directory_Parent`=''TARGETDIR'' WHERE `Directory`=''INSTALLFOLDER''' -Write
Msi-Query $unsupportedMsi 'UPDATE `CustomAction` SET `Target`=''unsupported-template'' WHERE `Action`=''SetRustCleanupData''' -Write
$rejected = $false
try { Set-MsiMachineInstallPolicy -Path $unsupportedMsi | Out-Null } catch { $rejected = $true }
Check $rejected 'an unknown cleanup ABI fails the build instead of guessing destructive arguments'
Check ((Msi-Query $unsupportedMsi 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory`=''INSTALLFOLDER''') -eq 'TARGETDIR') 'rejecting an unknown template cannot partially commit policy changes'
Write-Output "$passed installer policy checks passed. Patched fixture: $fixtureMsi"
