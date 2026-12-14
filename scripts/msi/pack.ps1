[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PublishDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][version] $Version,
    [Parameter(Mandatory)][string] $CleanupDll
)

$ErrorActionPreference = 'Stop'
$publish = (Get-Item -LiteralPath $PublishDirectory).FullName
$output = (Get-Item -LiteralPath $OutputDirectory).FullName
$cleanupBinary = (Get-Item -LiteralPath $CleanupDll).FullName
$packagePath = Join-Path $output 'NPP-x64.msi'
if (Test-Path -LiteralPath $packagePath) { throw "Installer already exists: $packagePath" }
if ($output.Equals($publish, [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($publish.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The installer output must be outside the published application directory.'
}
if ($Version.Major -gt 255 -or $Version.Minor -gt 255 -or $Version.Build -lt 0 -or $Version.Build -gt 65535) {
    throw "The version does not fit Windows Installer: $Version"
}

$mainExe = Get-Item -LiteralPath (Join-Path $publish 'NPP.exe')
if ([version]$mainExe.VersionInfo.FileVersion -ne $Version) {
    throw 'The installer version must match the published NPP.exe file version.'
}

# Use the existing product family so Windows Installer can replace the previous NPP MSI.
$upgradeCode = '{2423BAE3-544B-51A3-B4C1-D0855178CABE}'
$productVersion = $Version.ToString(3)
$scratch = Join-Path $output ('.npp-msi-' + [guid]::NewGuid().ToString('N'))
$database = $installer = $summary = $null
$hasher = [Security.Cryptography.SHA256]::Create()
$encoding = [Text.UTF8Encoding]::new($false, $true)
$directiveEncoding = [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.ANSICodePage,
    [Text.EncoderFallback]::ExceptionFallback, [Text.DecoderFallback]::ExceptionFallback)

function Get-PathHash([string] $Value) {
    $hash = $hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value.ToUpperInvariant()))
    [BitConverter]::ToString($hash).Replace('-', '')
}

function Get-StableGuid([string] $Value) {
    $hash = $hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value.ToUpperInvariant()))
    [guid]::new([byte[]]($hash[0..15])).ToString('B').ToUpperInvariant()
}

function Import-Table([string] $Name, [string] $Columns, [string] $Types, [string] $Keys, $Rows) {
    $columnsList = $Columns.Split(' ')
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add(($columnsList -join "`t"))
    $lines.Add(($Types.Split(' ') -join "`t"))
    $lines.Add(((@('65001', $Name) + $Keys.Split(' ')) -join "`t"))
    foreach ($row in $Rows) {
        if ($row.Count -ne $columnsList.Count) { throw "Invalid field count in MSI table $Name." }
        $line = $row -join "`t"
        if ($line.Contains("`r") -or $line.Contains("`n")) { throw "Invalid line break in MSI table $Name." }
        $lines.Add($line)
    }
    $fileName = "$Name.idt"
    [IO.File]::WriteAllLines((Join-Path $scratch $fileName), $lines, $encoding)
    try { [void]$database.Import($scratch, $fileName) }
    catch { throw "Cannot import MSI table ${Name}: $($_.Exception.Message)" }
}

function Add-MsiStream([string] $Table, [string] $Name, [string] $Path) {
    $record = $view = $null
    try {
        $view = $database.OpenView(('INSERT INTO `{0}` (`Name`, `Data`) VALUES (?, ?)' -f $Table))
        $record = $installer.CreateRecord(2)
        [void]$record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(1, $Name))
        [void]$record.SetStream(2, $Path)
        [void]$view.Execute($record)
    } finally {
        if ($view) { [void]$view.Close() }
        foreach ($item in $record,$view) {
            if ($item) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) }
        }
    }
}

try {
    [void][IO.Directory]::CreateDirectory($scratch)
    $files = @(Get-ChildItem -LiteralPath $publish -Recurse -File -Force | Sort-Object FullName)
    $directories = @(Get-ChildItem -LiteralPath $publish -Recurse -Directory -Force | Sort-Object FullName)
    if (($files + $directories) | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }) {
        throw 'Unexpected reparse point in the published application.'
    }

    $directoryRows = [Collections.Generic.List[object[]]]::new()
    $directoryRows.Add(@('TARGETDIR', '', 'SourceDir'))
    $directoryRows.Add(@('ProgramFiles64Folder', 'TARGETDIR', '.'))
    $directoryRows.Add(@('INSTALLFOLDER', 'ProgramFiles64Folder', 'NPP'))
    $directoryRows.Add(@('ProgramMenuFolder', 'TARGETDIR', '.'))
    $directoryIds = @{ $publish = 'INSTALLFOLDER' }
    foreach ($directory in $directories) {
        $relative = $directory.FullName.Substring($publish.Length + 1)
        $id = 'D_' + (Get-PathHash $relative).Substring(0, 24)
        $directoryIds[$directory.FullName] = $id
        $directoryRows.Add(@($id, $directoryIds[$directory.Parent.FullName], $directory.Name))
    }

    $fileRows = [Collections.Generic.List[object[]]]::new()
    $componentRows = [Collections.Generic.List[object[]]]::new()
    $featureRows = [Collections.Generic.List[object[]]]::new()
    $directives = [Collections.Generic.List[string]]::new()
    foreach ($directive in @(
        '.Set Cabinet=on',
        '.Set Compress=on',
        '.Set CompressionType=LZX',
        '.Set CompressionMemory=18',
        '.Set MaxDiskSize=0',
        '.Set CabinetNameTemplate=npp.cab',
        ".Set DiskDirectoryTemplate=""$scratch""",
        ".Set InfFileName=""$scratch\files.inf""",
        ".Set RptFileName=""$scratch\cabinet.rpt"""
    )) { $directives.Add($directive) }

    $mainComponent = $null
    $mainFile = $null
    $sequence = 0
    foreach ($file in $files) {
        if ($file.Extension -in '.pfx','.p12','.key') { throw "Unexpected private key: $($file.Name)" }
        $relative = $file.FullName.Substring($publish.Length + 1)
        $identity = (Get-PathHash $relative).Substring(0, 24)
        $fileId = "F_$identity"
        $componentId = "C_$identity"
        $componentRows.Add(@($componentId, (Get-StableGuid "NPP component $relative"), $directoryIds[$file.DirectoryName], 256, '', $fileId))
        $featureRows.Add(@('Main', $componentId))
        $fileVersion = ''
        if ($file.Extension -in '.exe','.dll','.sys','.bin') {
            $info = $file.VersionInfo
            if ($info.FileVersion) {
                $fileVersion = '{0}.{1}.{2}.{3}' -f $info.FileMajorPart,$info.FileMinorPart,$info.FileBuildPart,$info.FilePrivatePart
            }
        }
        $sequence++
        $fileRows.Add(@($fileId, $componentId, $file.Name, $file.Length, $fileVersion, '', 16384, $sequence))
        $directives.Add(('"{0}" "{1}"' -f $file.FullName, $fileId))
        if ($relative -eq 'NPP.exe') {
            $mainComponent = $componentId
            $mainFile = $fileId
        }
    }

    $ddfPath = Join-Path $scratch 'files.ddf'
    [IO.File]::WriteAllLines($ddfPath, $directives, $directiveEncoding)
    Write-Host "Compressing $sequence files for the x64 Windows Installer package..."
    $cabinetLog = & (Join-Path $env:SystemRoot 'System32\makecab.exe') /V0 /F $ddfPath | Select-Object -Last 8
    if ($LASTEXITCODE -ne 0) { throw "MakeCab failed ($LASTEXITCODE): $($cabinetLog -join [Environment]::NewLine)" }

    $installer = New-Object -ComObject WindowsInstaller.Installer
    $temporaryMsi = Join-Path $scratch 'NPP-x64.msi'
    $database = $installer.OpenDatabase($temporaryMsi, 3)
    [IO.File]::WriteAllLines((Join-Path $scratch '_ForceCodepage.idt'), @('', '', "65001`t_ForceCodepage"))
    [void]$database.Import($scratch, '_ForceCodepage.idt')

    $productCode = Get-StableGuid "NPP MSI $($mainExe.VersionInfo.ProductVersion)"
    Import-Table 'Property' 'Property Value' 's72 l0' 'Property' @(
        , @('ALLUSERS', '1')
        , @('ProductName', 'NPP')
        , @('Manufacturer', 'NPP')
        , @('ProductLanguage', '2052')
        , @('ProductCode', $productCode)
        , @('ProductVersion', $productVersion)
        , @('UpgradeCode', $upgradeCode)
        , @('ARPNOMODIFY', '1')
        # Keep Windows Installer Basic UI for installs and upgrades. Users launch NPP after setup.
        # The custom actions support user data and login task cleanup on standalone uninstall only.
        , @('LIMITUI', '1')
        # Costing runs before the old MSI is removed. Install every bundled file
        # even when the existing copy has the same version.
        , @('REINSTALLMODE', 'amus')
        , @('SecureCustomProperties', 'NPP_UPGRADE;NPP_NEWER')
    )
    Import-Table 'Directory' 'Directory Directory_Parent DefaultDir' 's72 S72 l255' 'Directory' $directoryRows
    Import-Table 'Component' 'Component ComponentId Directory_ Attributes Condition KeyPath' 's72 S38 s72 i2 S255 S72' 'Component' $componentRows
    Import-Table 'Feature' 'Feature Feature_Parent Title Description Display Level Directory_ Attributes' 's38 S38 L64 L255 I2 i2 S72 i2' 'Feature' (, @('Main','','NPP','',1,1,'INSTALLFOLDER',0))
    Import-Table 'FeatureComponents' 'Feature_ Component_' 's38 s72' 'Feature_ Component_' $featureRows
    Import-Table 'File' 'File Component_ FileName FileSize Version Language Attributes Sequence' 's72 s72 l255 i4 S72 S20 I2 i4' 'File' $fileRows
    Import-Table 'Media' 'DiskId LastSequence DiskPrompt Cabinet VolumeLabel Source' 'i2 i4 L64 S255 S32 S72' 'DiskId' (, @(1,$sequence,'','#npp.cab','',''))
    Import-Table 'Shortcut' 'Shortcut Directory_ Name Component_ Target Arguments Description Hotkey Icon_ IconIndex ShowCmd WkDir' 's72 s72 l128 s72 s72 S255 L255 I2 S72 I2 I2 S72' 'Shortcut' (
        , @('NppStart','ProgramMenuFolder','NPP',$mainComponent,"[#$mainFile]",'','NPP','','','','1','INSTALLFOLDER'))
    Import-Table 'Upgrade' 'UpgradeCode VersionMin VersionMax Language Attributes Remove ActionProperty' 's38 S20 S20 S255 i4 S255 s72' 'UpgradeCode VersionMin VersionMax Language Attributes' @(
        , @($upgradeCode,'',$productVersion,'',512,'','NPP_UPGRADE')
        , @($upgradeCode,$productVersion,'','',2,'','NPP_NEWER')
    )
    Import-Table 'LaunchCondition' 'Condition Description' 's255 l255' 'Condition' (, @('Installed OR NOT NPP_NEWER','此电脑已安装更新版本的 NPP。'))
    Import-Table 'Binary' 'Name Data' 's72 v0' 'Name' @()
    $standaloneUninstall = 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE'
    # Embedded DLL, impersonated commit action, with uninstall continuing if cleanup fails.
    # TSAware preserves impersonation on Remote Desktop Session Hosts.
    Import-Table 'CustomAction' 'Action Type Source Target' 's72 i2 S72 S255' 'Action' @(
        , @('NppSetInstallFolder',51,'NppRemoveUserData','[INSTALLFOLDER]')
        , @('NppRemoveUserData',17985,'NppMsiCleanup','RemoveNppUserData')
    )
    Import-Table 'InstallExecuteSequence' 'Action Condition Sequence' 's72 S255 I2' 'Action' @(
        , @('FindRelatedProducts','',25)
        , @('LaunchConditions','',100)
        , @('CostInitialize','',800)
        , @('FileCost','',900)
        , @('CostFinalize','',1000)
        , @('InstallValidate','',1400)
        , @('InstallInitialize','',1500)
        , @('RemoveExistingProducts','',1501)
        , @('ProcessComponents','',1600)
        , @('UnpublishFeatures','',1800)
        , @('RemoveShortcuts','',3200)
        , @('RemoveFiles','',3500)
        , @('InstallFiles','',4000)
        , @('CreateShortcuts','',4500)
        , @('RegisterUser','',6000)
        , @('RegisterProduct','',6100)
        , @('PublishFeatures','',6300)
        , @('PublishProduct','',6400)
        , @('NppSetInstallFolder',$standaloneUninstall,6598)
        , @('NppRemoveUserData',$standaloneUninstall,6599)
        , @('InstallFinalize','',6600)
    )
    $summary = $database.SummaryInformation(12)
    $properties = @{
        # Windows Installer drops summary strings when persisted with UTF-8.
        1 = 1252
        2 = 'Installation Database'
        3 = 'NPP'
        4 = 'NPP'
        7 = 'x64;2052'
        9 = [guid]::NewGuid().ToString('B').ToUpperInvariant()
        14 = 500
        15 = 2
        19 = 2
    }
    foreach ($id in $properties.Keys) {
        [void]$summary.GetType().InvokeMember('Property', 'SetProperty', $null, $summary, @($id, $properties[$id]))
    }
    [void]$summary.Persist()
    Add-MsiStream -Table '_Streams' -Name 'npp.cab' -Path (Join-Path $scratch 'npp.cab')
    Add-MsiStream -Table 'Binary' -Name 'NppMsiCleanup' -Path $cleanupBinary
    [void]$database.Commit()
    foreach ($item in $summary,$database,$installer) {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item)
    }
    $summary = $database = $installer = $null

    [IO.File]::Move($temporaryMsi, $packagePath)
    Write-Host "Unsigned x64 MSI: $packagePath"
} finally {
    $hasher.Dispose()
    foreach ($item in $summary,$database,$installer) {
        if ($item) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) }
    }
    if (Test-Path -LiteralPath $scratch -PathType Container) {
        foreach ($file in (Get-ChildItem -LiteralPath $scratch -File -Force)) { [IO.File]::Delete($file.FullName) }
        [IO.Directory]::Delete($scratch, $false)
    }
}
