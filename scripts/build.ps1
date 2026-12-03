<#
.SYNOPSIS
Build NPP and create installers and update packages.
.EXAMPLE
.\scripts\build.ps1
.EXAMPLE
.\scripts\build.ps1 -Version 1.1.11
.EXAMPLE
.\scripts\build.ps1 -V2rayNArchivePath D:\Downloads\v2rayN-windows-64-desktop-aot.zip
#>
param (
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [string] $Version = '',

    [string] $BuildNumber = '',

    [string] $PlatformToolset = '',

    [ValidateSet('win-x64')]
    [string] $Runtime = 'win-x64',

    [ValidateNotNullOrEmpty()]
    [string] $Channel = 'stable',

    [string] $PreviousReleaseRepositoryUrl = '',

    [string] $V2rayNArchivePath = '',

    [switch] $PreviousReleaseIsPrerelease
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repositoryPrefix = $repositoryRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
. (Join-Path $PSScriptRoot 'build-lock.ps1')

function Get-RepositoryChildPath {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'A repository-relative path cannot be empty.'
    }

    $candidate = if ([System.IO.Path]::IsPathRooted($Path)) {
        $Path
    }
    else {
        Join-Path $repositoryRoot $Path
    }

    $fullPath = [System.IO.Path]::GetFullPath($candidate)
    if (-Not $fullPath.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path must be a child of the repository: $fullPath"
    }

    return $fullPath
}

function Assert-NoRepositoryReparsePoint {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path
    )

    $currentPath = $Path
    while (-Not $currentPath.Equals($repositoryRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        if (Test-Path -LiteralPath $currentPath) {
            $item = Get-Item -Force -LiteralPath $currentPath
            if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to modify a repository path that traverses a reparse point: $currentPath"
            }
        }

        $parentPath = [System.IO.Path]::GetDirectoryName($currentPath)
        if ([string]::IsNullOrWhiteSpace($parentPath) -or $parentPath.Equals($currentPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Could not validate repository path: $Path"
        }

        $currentPath = $parentPath
    }
}

function New-BuildOutputDirectory {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $BuildVersion
    )

    $validatedVersion = (Get-VersionInfo -Value $BuildVersion).Semantic
    $directoryName = $validatedVersion -replace '([+.])build\.([1-9][0-9]*(?:\.[1-9][0-9]*)?)$', '$1$2'
    $safePath = Get-RepositoryChildPath -Path "dist\$directoryName"
    Assert-NoRepositoryReparsePoint -Path $safePath

    if (Test-Path -LiteralPath $safePath) {
        throw "Build output already exists; choose a new build number instead of overwriting it: $safePath"
    }

    New-Item -ItemType Directory -Path $safePath | Out-Null
    return $safePath
}

function Publish-LatestLauncher {
    $source = Join-Path $repositoryRoot 'scripts\launch-latest.cmd'
    $destination = Get-RepositoryChildPath -Path 'dist\启动最新版.cmd'
    Assert-NoRepositoryReparsePoint -Path $destination
    if (-not (Test-Path -LiteralPath $destination) -or
        (Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
    return $destination
}

function Get-RepositoryVersion {
    $versionPath = Join-Path $repositoryRoot 'NPP\NPP.csproj'
    [xml] $project = Get-Content -Raw -LiteralPath $versionPath
    $versionNodes = $project.SelectNodes('/Project/PropertyGroup[not(@Condition)]/Version')
    if ($versionNodes.Count -ne 1 -or [string]::IsNullOrWhiteSpace($versionNodes[0].InnerText)) {
        throw 'Declare one version such as 1.1.14+29 in NPP/NPP.csproj.'
    }
    return $versionNodes[0].InnerText.Trim()
}

function Get-DefaultVersion {
    # Branch and pull-request builds also expose GITHUB_REF_NAME (for example
    # "main" or "123/merge"). Only a SemVer tag is a valid version override;
    # all other CI refs use the repository version.
    if ($env:GITHUB_REF_TYPE -eq 'tag' -and -Not [string]::IsNullOrWhiteSpace($env:GITHUB_REF_NAME)) {
        $tagVersion = ($env:GITHUB_REF_NAME.Trim() -replace '^[vV]', '')
        if ($tagVersion -match '^\d+\.\d+\.\d+(?:-[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?(?:\+[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?$') {
            return $tagVersion
        }
    }

    return Get-RepositoryVersion
}

function Assert-AdministratorManifest {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path
    )

    [xml] $manifest = Get-Content -Raw -LiteralPath $Path
    $requestedExecutionLevel = $manifest.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
    if ($null -eq $requestedExecutionLevel -or
        $requestedExecutionLevel.GetAttribute('level') -ne 'requireAdministrator') {
        throw "NPP must request administrator privileges in its application manifest: $Path"
    }
}

function Assert-EmbeddedAdministratorManifest {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $ExecutablePath
    )

    $mtCommand = Get-Command 'mt.exe' -ErrorAction SilentlyContinue
    $mtPath = if ($null -ne $mtCommand) { $mtCommand.Source } else { $null }

    if ([string]::IsNullOrWhiteSpace($mtPath)) {
        $globalPackagesOutput = @(& dotnet nuget locals global-packages --list)
        if ($LASTEXITCODE -ne 0 -or $globalPackagesOutput.Count -eq 0) {
            throw 'Unable to locate the NuGet global-packages directory for manifest verification.'
        }

        $globalPackagesPath = ($globalPackagesOutput[0] -replace '^[^:]+:\s*', '').Trim()
        $sdkBuildToolsPath = Join-Path $globalPackagesPath 'microsoft.windows.sdk.buildtools'
        $mtPath = Get-ChildItem -LiteralPath $sdkBuildToolsPath -Recurse -Filter 'mt.exe' -File |
            Where-Object { $_.FullName -match '[\\/]x64[\\/]mt\.exe$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }

    if ([string]::IsNullOrWhiteSpace($mtPath) -or -Not (Test-Path -LiteralPath $mtPath -PathType Leaf)) {
        throw 'Microsoft Manifest Tool (mt.exe) was not found; NPP.exe elevation cannot be verified.'
    }

    $extractedManifestPath = Join-Path ([System.IO.Path]::GetTempPath()) "NPP-manifest-$([guid]::NewGuid().ToString('N')).xml"
    try {
        & $mtPath '-nologo' "-inputresource:$ExecutablePath;#1" "-out:$extractedManifestPath"
        if ($LASTEXITCODE -ne 0) {
            throw "Extracting the NPP executable manifest failed with exit code $LASTEXITCODE."
        }

        [xml] $embeddedManifest = Get-Content -Raw -LiteralPath $extractedManifestPath
        $requestedExecutionLevel = $embeddedManifest.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
        if ($null -eq $requestedExecutionLevel -or
            $requestedExecutionLevel.GetAttribute('level') -ne 'requireAdministrator') {
            throw "Published NPP.exe does not request administrator privileges: $ExecutablePath"
        }
    }
    finally {
        if (Test-Path -LiteralPath $extractedManifestPath) {
            Remove-Item -Force -LiteralPath $extractedManifestPath
        }
    }
}

function Get-VersionInfo {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Value
    )

    $semanticVersion = ($Value.Trim() -replace '^[vV]', '')
    $match = [regex]::Match(
        $semanticVersion,
        '^(?<release>(?<numeric>\d+\.\d+\.\d+)(?:-[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?)(?:\+(?<metadata>[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?))?$')
    if (-Not $match.Success) {
        throw "Version must be a SemVer 2 version with three numeric parts: $Value"
    }

    return [pscustomobject]@{
        Semantic = $semanticVersion
        Release  = $match.Groups['release'].Value
        Core     = $match.Groups['numeric'].Value
        Metadata = $match.Groups['metadata'].Value
    }
}

function New-BuildInfo {
    param ([string] $Version, [string] $RequestedNumber = '')

    $versionInfo = Get-VersionInfo -Value $Version
    $number = $RequestedNumber
    $metadata = $versionInfo.Metadata
    $packageVersion = $versionInfo.Release
    if ($metadata -match '^[0-9]+(?:\.[0-9]+)?$') {
        if ([string]::IsNullOrWhiteSpace($number)) { $number = $metadata }
        $metadata = ''
    }
    if ([string]::IsNullOrWhiteSpace($number)) {
        $number = (Get-VersionInfo -Value (Get-RepositoryVersion)).Metadata
        if ($number -notmatch '^[1-9][0-9]*$') {
            throw 'Add a numeric build suffix such as +29 to the version in NPP/NPP.csproj.'
        }
    }
    if ($number -notmatch '^[1-9][0-9]*(?:\.[1-9][0-9]*)?$') {
        throw 'BuildNumber must be a positive integer, optionally followed by a numeric retry number.'
    }
    $fileRevision = ($number -split '\.', 2)[0]
    [UInt16] $revision = 0
    if (-not [UInt16]::TryParse($fileRevision, [ref] $revision)) {
        throw 'The build number must be at most 65535 to fit the Windows file version.'
    }

    $informationalVersion = if ($metadata) { "$($versionInfo.Semantic).build.$number" } else { "$packageVersion+$number" }
    return [pscustomobject]@{
        Number = $number
        PackageVersion = $packageVersion
        FileVersion = "$($versionInfo.Core).$revision"
        InformationalVersion = $informationalVersion
    }
}

function Get-MSBuildPath {
    $msbuildCommand = Get-Command 'msbuild.exe' -ErrorAction SilentlyContinue
    if ($null -ne $msbuildCommand) {
        return $msbuildCommand.Source
    }

    $programFilesX86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
    $vswherePath = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswherePath) {
        $discoveredPaths = @(& $vswherePath -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe')
        $discoveredPath = $discoveredPaths | Select-Object -First 1
        if (-Not [string]::IsNullOrWhiteSpace($discoveredPath) -and (Test-Path -LiteralPath $discoveredPath)) {
            return $discoveredPath
        }
    }

    throw 'MSBuild was not found. Install Visual Studio C++ Build Tools or run microsoft/setup-msbuild first.'
}

function Invoke-CheckedCommand {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $FilePath,

        [Parameter(Mandatory = $true)]
        [string[]]
        $ArgumentList,

        [Parameter(Mandatory = $true)]
        [string]
        $Description
    )

    & $FilePath @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Assert-PackageDirectories {
    param ([string] $PackPath, [string] $OutputPath)

    $sourcePath = (Get-RepositoryChildPath -Path $PackPath).TrimEnd('\', '/')
    $packagePath = (Get-RepositoryChildPath -Path $OutputPath).TrimEnd('\', '/')
    if ($sourcePath.Equals($packagePath, [System.StringComparison]::OrdinalIgnoreCase) -or
        $packagePath.StartsWith($sourcePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Package output must be outside the directory being packaged.'
    }

    Assert-NoRepositoryReparsePoint -Path $sourcePath
    Assert-NoRepositoryReparsePoint -Path $packagePath
}

function Get-MsiPropertyValue {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path,

        [Parameter(Mandatory = $true)]
        [string]
        $Name
    )

    $installer = $null
    $database = $null
    $view = $null
    $record = $null

    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember(
            'OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
        $query = "SELECT ``Value`` FROM ``Property`` WHERE ``Property``='$Name'"
        $view = $database.GetType().InvokeMember(
            'OpenView', 'InvokeMethod', $null, $database, @($query))
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if ($null -eq $record) {
            return $null
        }

        return $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    }
    finally {
        foreach ($comObject in @($record, $view, $database, $installer)) {
            if ($null -ne $comObject -and [Runtime.InteropServices.Marshal]::IsComObject($comObject)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($comObject) | Out-Null
            }
        }
    }
}

function Set-MsiPropertyValue {
    param (
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [string]$Value
    )

    $installer = $database = $view = $record = $null
    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember(
            'OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 1)) # Transacted
        $view = $database.GetType().InvokeMember(
            'OpenView', 'InvokeMethod', $null, $database, @('SELECT `Property`, `Value` FROM `Property`'))
        $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
        $record = $installer.GetType().InvokeMember('CreateRecord', 'InvokeMethod', $null, $installer, @(2))
        $record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(1, $Name)) | Out-Null
        $record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(2, $Value)) | Out-Null
        $view.GetType().InvokeMember('Modify', 'InvokeMethod', $null, $view, @(3, $record)) | Out-Null # Assign
        $database.GetType().InvokeMember('Commit', 'InvokeMethod', $null, $database, $null) | Out-Null
    }
    finally {
        foreach ($comObject in @($record, $view, $database, $installer)) {
            if ($null -ne $comObject -and [Runtime.InteropServices.Marshal]::IsComObject($comObject)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($comObject) | Out-Null
            }
        }
    }
}

function Set-MsiMachineInstallPolicy {
    param ([Parameter(Mandatory = $true)][string] $Path)

    $installer = $database = $null
    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 1))

        function Read-PolicyField([string] $Query) {
            $policyView = $policyRecord = $null
            try {
                $policyView = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Query))
                $policyView.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $policyView, $null) | Out-Null
                $policyRecord = $policyView.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $policyView, $null)
                if ($null -eq $policyRecord) { return $null }
                return $policyRecord.GetType().InvokeMember('StringData', 'GetProperty', $null, $policyRecord, 1)
            }
            finally {
                foreach ($policyObject in @($policyRecord, $policyView)) {
                    if ($null -ne $policyObject -and [Runtime.InteropServices.Marshal]::IsComObject($policyObject)) {
                        [Runtime.InteropServices.Marshal]::FinalReleaseComObject($policyObject) | Out-Null
                    }
                }
            }
        }

        function Write-PolicyQuery([string] $Query) {
            $policyView = $null
            try {
                $policyView = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Query))
                $policyView.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $policyView, $null) | Out-Null
            }
            catch { throw [InvalidOperationException]::new("MSI statement failed: $Query", $_.Exception) }
            finally {
                if ($null -ne $policyView -and [Runtime.InteropServices.Marshal]::IsComObject($policyView)) {
                    [Runtime.InteropServices.Marshal]::FinalReleaseComObject($policyView) | Out-Null
                }
            }
        }

        function Add-MsiUninstallDialog {
            $directUninstall = 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE AND NOT RESUME AND UILevel = 5'
            $uninstallCommand = Read-PolicyField 'SELECT `Value` FROM `Registry` WHERE `Component_`=''ArpRegistration'' AND `Name`=''UninstallString'''
            if ($uninstallCommand -eq 'msiexec.exe /x [ProductCode]') {
                # Windows Installer defaults /x to basic UI. Request full UI from Installed Apps.
                Write-PolicyQuery 'UPDATE `Registry` SET `Value`=''msiexec.exe /x [ProductCode] /qf'' WHERE `Component_`=''ArpRegistration'' AND `Name`=''UninstallString'''
            }
            elseif ($uninstallCommand -ne 'msiexec.exe /x [ProductCode] /qf') {
                throw 'Unsupported MSI template: the registered uninstall command has changed.'
            }

            $secureProperties = Read-PolicyField 'SELECT `Value` FROM `Property` WHERE `Property`=''SecureCustomProperties'''
            if ($secureProperties -notmatch '^[A-Za-z0-9_;]+$') { throw 'Unsupported MSI secure property table.' }
            if (($secureProperties -split ';') -notcontains 'NPP_KEEP_DATA') {
                Write-PolicyQuery "UPDATE ``Property`` SET ``Value``='$secureProperties;NPP_KEEP_DATA' WHERE ``Property``='SecureCustomProperties'"
            }

            if ($null -ne (Read-PolicyField 'SELECT `Dialog` FROM `Dialog` WHERE `Dialog`=''NppUninstallDlg''')) { return }

            # Velopack's registered /x command enters the UI sequence directly. Maintenance mode reaches
            # the same dialog through its Remove button. Both continue through standard MSI execution.
            $maintenanceEntry = Read-PolicyField 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_`=''MaintenanceTypeDlg'' AND `Control_`=''RemoveButton'' AND `Event`=''NewDialog'''
            $executeSequence = Read-PolicyField 'SELECT `Sequence` FROM `InstallUISequence` WHERE `Action`=''ExecuteAction'''
            $occupiedSlot = Read-PolicyField 'SELECT `Action` FROM `InstallUISequence` WHERE `Sequence`=1295'
            if ($maintenanceEntry -ne 'VerifyReadyDlg' -or $executeSequence -ne '1300' -or $null -ne $occupiedSlot) {
                throw 'Unsupported MSI template: the uninstall dialog entry points have changed.'
            }

            # The stock WiX UI font does not render CJK text in these native controls.
            Write-PolicyQuery 'INSERT INTO `TextStyle` (`TextStyle`, `FaceName`, `Size`) VALUES (''NppUninstallFont'', ''Microsoft YaHei UI'', 9)'
            Write-PolicyQuery 'INSERT INTO `Dialog` (`Dialog`, `HCentering`, `VCentering`, `Width`, `Height`, `Attributes`, `Title`, `Control_First`, `Control_Default`, `Control_Cancel`) VALUES (''NppUninstallDlg'', 50, 50, 300, 122, 3, ''卸载 [ProductName]'', ''KeepData'', ''Cancel'', ''Cancel'')'
            Write-PolicyQuery 'INSERT INTO `Control` (`Dialog_`, `Control`, `Type`, `X`, `Y`, `Width`, `Height`, `Attributes`, `Text`) VALUES (''NppUninstallDlg'', ''Explanation'', ''Text'', 16, 13, 268, 28, 3, ''{\NppUninstallFont}卸载默认会删除当前用户的配置、节点、订阅、日志和客户端缓存。'')'
            Write-PolicyQuery 'INSERT INTO `Control` (`Dialog_`, `Control`, `Type`, `X`, `Y`, `Width`, `Height`, `Attributes`, `Property`, `Text`, `Control_Next`) VALUES (''NppUninstallDlg'', ''KeepData'', ''CheckBox'', 16, 47, 268, 20, 3, ''NPP_KEEP_DATA'', ''{\NppUninstallFont}保留用户数据'', ''Remove'')'
            Write-PolicyQuery 'INSERT INTO `Control` (`Dialog_`, `Control`, `Type`, `X`, `Y`, `Width`, `Height`, `Attributes`, `Text`, `Control_Next`) VALUES (''NppUninstallDlg'', ''Remove'', ''PushButton'', 168, 88, 54, 17, 3, ''{\NppUninstallFont}卸载'', ''Cancel'')'
            Write-PolicyQuery 'INSERT INTO `Control` (`Dialog_`, `Control`, `Type`, `X`, `Y`, `Width`, `Height`, `Attributes`, `Text`, `Control_Next`) VALUES (''NppUninstallDlg'', ''Cancel'', ''PushButton'', 230, 88, 54, 17, 3, ''{\NppUninstallFont}取消'', ''KeepData'')'
            Write-PolicyQuery 'INSERT INTO `CheckBox` (`Property`, `Value`) VALUES (''NPP_KEEP_DATA'', ''1'')'
            Write-PolicyQuery 'INSERT INTO `ControlEvent` (`Dialog_`, `Control_`, `Event`, `Argument`, `Condition`, `Ordering`) VALUES (''NppUninstallDlg'', ''Remove'', ''[WixUI_InstallMode]'', ''Remove'', ''1'', 1)'
            Write-PolicyQuery 'INSERT INTO `ControlEvent` (`Dialog_`, `Control_`, `Event`, `Argument`, `Condition`, `Ordering`) VALUES (''NppUninstallDlg'', ''Remove'', ''Remove'', ''All'', ''1'', 2)'
            Write-PolicyQuery 'INSERT INTO `ControlEvent` (`Dialog_`, `Control_`, `Event`, `Argument`, `Condition`, `Ordering`) VALUES (''NppUninstallDlg'', ''Remove'', ''EndDialog'', ''Return'', ''1'', 3)'
            Write-PolicyQuery 'INSERT INTO `ControlEvent` (`Dialog_`, `Control_`, `Event`, `Argument`, `Condition`, `Ordering`) VALUES (''NppUninstallDlg'', ''Cancel'', ''EndDialog'', ''Exit'', ''1'', 1)'
            # Argument is part of the ControlEvent key, so replace this row rather than updating it.
            Write-PolicyQuery 'DELETE FROM `ControlEvent` WHERE `Dialog_`=''MaintenanceTypeDlg'' AND `Control_`=''RemoveButton'' AND `Event`=''NewDialog'' AND `Argument`=''VerifyReadyDlg'''
            Write-PolicyQuery 'INSERT INTO `ControlEvent` (`Dialog_`, `Control_`, `Event`, `Argument`, `Condition`, `Ordering`) VALUES (''MaintenanceTypeDlg'', ''RemoveButton'', ''NewDialog'', ''NppUninstallDlg'', ''1'', 1)'
            Write-PolicyQuery "INSERT INTO ``InstallUISequence`` (``Action``, ``Condition``, ``Sequence``) VALUES ('NppUninstallDlg', '$directUninstall', 1295)"

            foreach ($dialogName in @('ResumeDlg', 'MaintenanceWelcomeDlg')) {
                $originalCondition = Read-PolicyField "SELECT ``Condition`` FROM ``InstallUISequence`` WHERE ``Action``='$dialogName'"
                if ([string]::IsNullOrWhiteSpace($originalCondition)) { throw "Unsupported MSI template: $dialogName is missing." }
                Write-PolicyQuery "UPDATE ``InstallUISequence`` SET ``Condition``='($originalCondition) AND NOT ($directUninstall)' WHERE ``Action``='$dialogName'"
            }
        }

        $installParent = Read-PolicyField 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory`=''INSTALLFOLDER'''
        $cleanupTarget = Read-PolicyField 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetRustCleanupData'''
        if ($installParent -notin @('TARGETDIR', 'ProgramFiles64Folder') -or
            $cleanupTarget -notin @('[INSTALLFOLDER]"[RustAppId]"[TempFolder]', '[INSTALLFOLDER]')) {
            throw 'Unsupported MSI template: install-directory or uninstall-cleanup policy has changed.'
        }

        if ($installParent -eq 'TARGETDIR') {
            if ($null -eq (Read-PolicyField 'SELECT `Directory` FROM `Directory` WHERE `Directory`=''ProgramFiles64Folder''')) {
                Write-PolicyQuery 'INSERT INTO `Directory` (`Directory`, `Directory_Parent`, `DefaultDir`) VALUES (''ProgramFiles64Folder'', ''TARGETDIR'', ''.'')'
            }
            Write-PolicyQuery 'UPDATE `Directory` SET `Directory_Parent`=''ProgramFiles64Folder'' WHERE `Directory`=''INSTALLFOLDER'''
        }
        if ($cleanupTarget -ne '[INSTALLFOLDER]') {
            # Program files are cleaned separately from the uninstalling user's data.
            Write-PolicyQuery 'UPDATE `CustomAction` SET `Target`=''[INSTALLFOLDER]'' WHERE `Action`=''SetRustCleanupData'''
        }

        # Velopack's cleanup entry point takes a directory as its first argument.
        # Use the MSI-resolved profile path and run as that user at commit, only on standalone uninstall.
        $previousCleanupCondition = 'Installed AND REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE AND LocalAppDataFolder'
        $cleanupCondition = $previousCleanupCondition + ' AND NPP_KEEP_DATA <> "1"'
        if ($null -eq (Read-PolicyField 'SELECT `Action` FROM `CustomAction` WHERE `Action`=''SetNppUserCleanupData''')) {
            $initializeSequence = [int](Read-PolicyField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''InstallInitialize''')
            $finalizeSequence = [int](Read-PolicyField 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action`=''InstallFinalize''')
            $occupiedSlot = Read-PolicyField 'SELECT `Action` FROM `InstallExecuteSequence` WHERE `Sequence`=6598 OR `Sequence`=6599'
            if ($initializeSequence -le 0 -or $initializeSequence -ge 6598 -or $finalizeSequence -le 6599 -or $null -ne $occupiedSlot) {
                throw 'Unsupported MSI template: no reserved sequence slots for user-data cleanup.'
            }
            # 51 sets a property. 1601 calls a binary DLL in the impersonated commit script and ignores cleanup errors.
            Write-PolicyQuery 'INSERT INTO `CustomAction` (`Action`, `Type`, `Source`, `Target`) VALUES (''SetNppUserCleanupData'', 51, ''NppUserCleanup'', ''[LocalAppDataFolder]NPP'')'
            Write-PolicyQuery 'INSERT INTO `CustomAction` (`Action`, `Type`, `Source`, `Target`) VALUES (''NppUserCleanup'', 1601, ''RustDll'', ''CleanupDeferred'')'
            Write-PolicyQuery "INSERT INTO ``InstallExecuteSequence`` (``Action``, ``Condition``, ``Sequence``) VALUES ('SetNppUserCleanupData', '$cleanupCondition', 6598)"
            Write-PolicyQuery "INSERT INTO ``InstallExecuteSequence`` (``Action``, ``Condition``, ``Sequence``) VALUES ('NppUserCleanup', '$cleanupCondition', 6599)"
        }
        else {
            Write-PolicyQuery "UPDATE ``InstallExecuteSequence`` SET ``Condition``='$cleanupCondition' WHERE (``Action``='SetNppUserCleanupData' OR ``Action``='NppUserCleanup') AND ``Condition``='$previousCleanupCondition'"
        }

        $cleanupSetter = Read-PolicyField 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetNppUserCleanupData'' AND `Type`=51 AND `Source`=''NppUserCleanup'''
        $cleanupEntry = Read-PolicyField 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''NppUserCleanup'' AND `Type`=1601 AND `Source`=''RustDll'''
        $setterCondition = Read-PolicyField 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action`=''SetNppUserCleanupData'' AND `Sequence`=6598'
        $actionCondition = Read-PolicyField 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action`=''NppUserCleanup'' AND `Sequence`=6599'
        if ($cleanupSetter -ne '[LocalAppDataFolder]NPP' -or $cleanupEntry -ne 'CleanupDeferred' -or
            $setterCondition -cne $cleanupCondition -or $actionCondition -cne $cleanupCondition) {
            throw 'MSI verification failed: standalone uninstall cleanup was not applied.'
        }

        Add-MsiUninstallDialog
        $database.GetType().InvokeMember('Commit', 'InvokeMethod', $null, $database, $null) | Out-Null
        return [pscustomobject]@{
            InstallFolderParent = Read-PolicyField 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory`=''INSTALLFOLDER'''
            CleanupArguments = Read-PolicyField 'SELECT `Target` FROM `CustomAction` WHERE `Action`=''SetRustCleanupData'''
        }
    }
    finally {
        foreach ($policyObject in @($database, $installer)) {
            if ($null -ne $policyObject -and [Runtime.InteropServices.Marshal]::IsComObject($policyObject)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($policyObject) | Out-Null
            }
        }
    }
}

function Remove-FileWithRetry {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path,

        [Parameter()]
        [ValidateRange(1, 60)]
        [int]
        $Attempts = 20,

        [Parameter()]
        [ValidateRange(1, 5000)]
        [int]
        $DelayMilliseconds = 500
    )

    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            Remove-Item -Force -LiteralPath $Path
            return
        }
        catch [System.IO.IOException], [System.UnauthorizedAccessException] {
            if ($attempt -eq $Attempts) {
                throw
            }

            Start-Sleep -Milliseconds $DelayMilliseconds
        }
    }
}

$buildLease = $null
if (-not [string]::IsNullOrWhiteSpace($V2rayNArchivePath)) {
    $V2rayNArchivePath = (Resolve-Path -LiteralPath $V2rayNArchivePath).ProviderPath
}
Push-Location $repositoryRoot

try {
    $buildLease = Enter-NppBuildLock -RepositoryRoot $repositoryRoot
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = Get-DefaultVersion
    }

    $buildInfo = New-BuildInfo -Version $Version -RequestedNumber $BuildNumber
    $Version = $buildInfo.PackageVersion
    Write-Host "Building NPP $Version (Build $($buildInfo.Number))..."

    $nodeResourceRoot = Join-Path $repositoryRoot 'NPP.Nodes\V2rayN'
    & (Join-Path $nodeResourceRoot 'prepare.ps1') -ArchivePath $V2rayNArchivePath
    $v2rayNMetadata = Get-Content -Raw -LiteralPath (Join-Path $nodeResourceRoot 'v2rayN.package.json') | ConvertFrom-Json

    $outputPath = New-BuildOutputDirectory -BuildVersion $buildInfo.InformationalVersion
    $stagingPath = Get-RepositoryChildPath -Path (Join-Path $outputPath 'NPP')
    Assert-PackageDirectories -PackPath $stagingPath -OutputPath $outputPath

    $applicationManifestPath = Join-Path $repositoryRoot 'NPP\app.manifest'
    Assert-AdministratorManifest -Path $applicationManifestPath
    New-Item -ItemType Directory -Path $stagingPath | Out-Null
    $msbuildPath = Get-MSBuildPath

    Write-Host "Building NPP native components ($Configuration|x64)..."
    $nativeProjects = @(
        'NPP.Routing\Native\Redirector\Redirector.vcxproj'
    )

    foreach ($nativeProject in $nativeProjects) {
        $nativeBuildArguments = @(
            (Join-Path $repositoryRoot $nativeProject),
            '/nologo',
            '/m',
            '/verbosity:minimal',
            "/property:Configuration=$Configuration",
            '/property:Platform=x64'
        )

        if (-Not [string]::IsNullOrWhiteSpace($PlatformToolset)) {
            $nativeBuildArguments += "/property:PlatformToolset=$PlatformToolset"
        }

        Invoke-CheckedCommand `
            -FilePath $msbuildPath `
            -ArgumentList $nativeBuildArguments `
            -Description "Building $nativeProject"
    }

    $redirectorPath = Join-Path $repositoryRoot "NPP.Routing\Native\Redirector\bin\$Configuration\Redirector.bin"
    $nfapiPath = Join-Path $repositoryRoot "NPP.Routing\Native\Redirector\bin\$Configuration\nfapi.dll"
    $nfdriverPath = Join-Path $repositoryRoot 'NPP.Routing\Native\Redirector\static\nfdriver.sys'
    $iconPath = Join-Path $repositoryRoot 'NPP\Assets\NPP.ico'

    foreach ($requiredFile in @($redirectorPath, $nfapiPath, $nfdriverPath, $iconPath)) {
        if (-Not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) {
            throw "Required NPP release file was not produced: $requiredFile"
        }
    }

    # Use the same .NET runtime patch in local and CI builds.
    $runtimeFrameworkVersion = '8.0.34'
    Write-Host "Publishing NPP $Version with self-contained .NET $runtimeFrameworkVersion..."
    $publishArguments = @(
        'publish',
        (Join-Path $repositoryRoot 'NPP\NPP.csproj'),
        '--configuration', $Configuration,
        '--runtime', $Runtime,
        '--self-contained', 'true',
        '--output', $stagingPath,
        '-p:Platform=x64',
        "-p:NppBundledRuntimeVersion=$runtimeFrameworkVersion",
        '-p:WindowsAppSDKSelfContained=true',
        '-p:EnableMsixTooling=true',
        '-p:PublishSingleFile=false',
        '-p:PublishTrimmed=false',
        '-p:PublishReadyToRun=false',
        "-p:NppVersionOverride=$($buildInfo.InformationalVersion)"
    )

    if ($Configuration -eq 'Release') {
        $publishArguments += @('-p:DebugSymbols=false', '-p:DebugType=None')
    }

    Invoke-CheckedCommand `
        -FilePath 'dotnet' `
        -ArgumentList $publishArguments `
        -Description 'Publishing NPP'

    $nativeBinPath = Join-Path $stagingPath 'bin'
    Copy-Item -Force -LiteralPath $iconPath -Destination (Join-Path $stagingPath 'NPP.ico')

    $mainExecutable = Join-Path $stagingPath 'NPP.exe'
    foreach ($stagedFile in @(
        $mainExecutable,
        (Join-Path $stagingPath 'NPP.dll'),
        (Join-Path $stagingPath 'NPP.Routing.dll'),
        (Join-Path $stagingPath 'NPP.Nodes.dll'),
        (Join-Path $stagingPath 'NPP.deps.json'),
        (Join-Path $stagingPath 'NPP.runtimeconfig.json'),
        (Join-Path $stagingPath 'NPP.pri'),
        (Join-Path $stagingPath 'hostfxr.dll'),
        (Join-Path $stagingPath 'hostpolicy.dll'),
        (Join-Path $stagingPath 'coreclr.dll'),
        (Join-Path $stagingPath 'System.Private.CoreLib.dll'),
        (Join-Path $stagingPath 'Velopack.dll'),
        (Join-Path $stagingPath 'Assets\NPP.ico'),
        (Join-Path $stagingPath 'Assets\NPP.svg'),
        (Join-Path $stagingPath 'Redirector.bin'),
        (Join-Path $stagingPath 'nfapi.dll'),
        (Join-Path $nativeBinPath 'nfdriver.sys'),
        (Join-Path $stagingPath 'NPP.ico')
    )) {
        if (-Not (Test-Path -LiteralPath $stagedFile -PathType Leaf)) {
            throw "NPP staging verification failed: $stagedFile"
        }
    }

    $stagedV2rayN = Join-Path $stagingPath 'clients\v2rayN'
    foreach ($requiredFile in @('package.json', 'LICENSE') + @($v2rayNMetadata.requiredFiles)) {
        $stagedFile = Join-Path $stagedV2rayN $requiredFile
        if (-not (Test-Path -LiteralPath $stagedFile -PathType Leaf) -or
            (Get-Item -LiteralPath $stagedFile).Length -eq 0) {
            throw "NPP staging verification failed: bundled v2rayN resource is missing or empty: $stagedFile"
        }
    }
    if (Get-ChildItem -LiteralPath $stagedV2rayN -Filter 'gui*' -Force) {
        throw "NPP staging verification failed: bundled v2rayN contains GUI user data: $stagedV2rayN"
    }

    $runtimeConfig = Get-Content -Raw -LiteralPath (Join-Path $stagingPath 'NPP.runtimeconfig.json') | ConvertFrom-Json
    $dependencies = Get-Content -Raw -LiteralPath (Join-Path $stagingPath 'NPP.deps.json') | ConvertFrom-Json
    $framework = $runtimeConfig.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' }
    if ($framework.version -ne $runtimeFrameworkVersion) {
        throw "NPP must include Microsoft.NETCore.App $runtimeFrameworkVersion. Found '$($framework.version)'."
    }
    $runtimePack = "runtimepack.Microsoft.NETCore.App.Runtime.$Runtime/$runtimeFrameworkVersion"
    if (-not $dependencies.libraries.PSObject.Properties[$runtimePack]) {
        throw "NPP publish output is missing the pinned runtime pack '$runtimePack'."
    }
    $hostVersion = (Get-Item -LiteralPath (Join-Path $stagingPath 'hostfxr.dll')).VersionInfo.ProductVersion
    $runtimeVersionPattern = '^' + [regex]::Escape($runtimeFrameworkVersion) + '(?=$|[+\s-])'
    if ($hostVersion -notmatch $runtimeVersionPattern) {
        throw "NPP must ship hostfxr.dll from .NET $runtimeFrameworkVersion. Found '$hostVersion'."
    }

    foreach ($legacyFile in @('Netch.exe', 'NPP.Core.dll', 'RouteHelper.bin', 'tun2socks.bin', 'aiodns.bin')) {
        if (Test-Path -LiteralPath (Join-Path $stagingPath $legacyFile)) {
            throw "NPP staging verification failed because it contains the legacy $legacyFile."
        }
    }

    Assert-EmbeddedAdministratorManifest -ExecutablePath $mainExecutable
    $executableVersions = (Get-Item -LiteralPath $mainExecutable).VersionInfo
    $publishedVersion = $executableVersions.ProductVersion
    if (-not [string]::Equals($publishedVersion, $buildInfo.InformationalVersion, [System.StringComparison]::Ordinal)) {
        throw "NPP staging version mismatch: expected $($buildInfo.InformationalVersion), found $publishedVersion."
    }
    if ($executableVersions.FileVersion -ne $buildInfo.FileVersion) {
        throw "NPP staging file version mismatch: expected $($buildInfo.FileVersion), found $($executableVersions.FileVersion)."
    }

    Write-Host "NPP staging is ready: $stagingPath"
    Write-Host "NPP.exe product version: $publishedVersion"
    Write-Host 'NPP.exe execution level: requireAdministrator'

    dotnet tool restore
    if ($LASTEXITCODE -ne 0) {
        throw "Restoring the Velopack tool failed with exit code $LASTEXITCODE."
    }

    if (-Not [string]::IsNullOrWhiteSpace($PreviousReleaseRepositoryUrl)) {
        $downloadArguments = @(
            'tool', 'run', 'vpk', '--', 'download', 'github',
            '--repoUrl', $PreviousReleaseRepositoryUrl,
            '--outputDir', $outputPath,
            '--channel', $Channel
        )
        if ($PreviousReleaseIsPrerelease) {
            $downloadArguments += @('--pre', 'true')
        }

        & dotnet @downloadArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Downloading the previous Velopack release failed with exit code $LASTEXITCODE."
        }
    }

    $velopackArguments = @(
        'tool', 'run', 'vpk', '--', 'pack',
        '--packId', 'NPP',
        '--packVersion', $Version,
        '--packDir', $stagingPath,
        '--mainExe', 'NPP.exe',
        '--packTitle', 'NPP',
        '--packAuthors', 'NPP',
        '--runtime', $Runtime,
        '--channel', $Channel,
        '--icon', $iconPath,
        '--outputDir', $outputPath,
        '--msi', 'true',
        '--instLocation', 'PerMachine'
    )
    & dotnet @velopackArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Velopack packaging failed with exit code $LASTEXITCODE."
    }

    $machineInstallers = @(Get-ChildItem -LiteralPath $outputPath -Filter '*.msi' -File)
    if ($machineInstallers.Count -ne 1) {
        throw "Expected exactly one per-machine MSI installer, but found $($machineInstallers.Count)."
    }

    $allUsers = Get-MsiPropertyValue -Path $machineInstallers[0].FullName -Name 'ALLUSERS'
    if ($allUsers -ne '1') {
        throw "MSI verification failed: expected ALLUSERS=1, found '$allUsers'."
    }

    # Windows Installer can plan to keep a newer DLL, then remove it with the old product.
    # Force installation of the complete, self-contained runtime shipped by this package.
    Set-MsiPropertyValue -Path $machineInstallers[0].FullName -Name 'REINSTALLMODE' -Value 'amus'
    if ((Get-MsiPropertyValue -Path $machineInstallers[0].FullName -Name 'REINSTALLMODE') -ne 'amus') {
        throw 'MSI verification failed: REINSTALLMODE must force file replacement.'
    }
    $machinePolicy = Set-MsiMachineInstallPolicy -Path $machineInstallers[0].FullName
    if ($machinePolicy.InstallFolderParent -ne 'ProgramFiles64Folder' -or $machinePolicy.CleanupArguments -ne '[INSTALLFOLDER]') {
        throw 'MSI verification failed: machine install location or program cleanup policy was not applied.'
    }

    $perUserInstallers = @(Get-ChildItem -LiteralPath $outputPath -Filter '*-Setup.exe' -File)
    foreach ($perUserInstaller in $perUserInstallers) {
        Remove-FileWithRetry -Path $perUserInstaller.FullName
    }

    $assetManifestPath = Join-Path $outputPath "assets.$Channel.json"
    if (-Not (Test-Path -LiteralPath $assetManifestPath -PathType Leaf)) {
        throw "Velopack asset manifest not found: $assetManifestPath"
    }

    $publishedAssets = @(Get-Content -Raw -LiteralPath $assetManifestPath | ConvertFrom-Json)
    $administratorAssets = @($publishedAssets | Where-Object { $_.Type -ne 'Installer' })
    $installerAssets = @($administratorAssets | Where-Object { $_.Type -eq 'Msi' })
    $machineInstaller = $machineInstallers[0]
    if ($installerAssets.Count -ne 1 -or $installerAssets[0].RelativeFileName -ne $machineInstaller.Name) {
        throw 'Velopack asset manifest does not match the administrator MSI.'
    }

    $versionedInstallerName = "NPP-$Version.msi"
    if ($machineInstaller.Name -ne $versionedInstallerName) {
        Rename-Item -LiteralPath $machineInstaller.FullName -NewName $versionedInstallerName
    }
    $installerAssets[0].RelativeFileName = $versionedInstallerName

    $portableAssets = @($administratorAssets | Where-Object { $_.Type -eq 'Portable' })
    if ($portableAssets.Count -ne 1) {
        throw "Expected exactly one portable ZIP asset, but found $($portableAssets.Count)."
    }

    $portablePackage = Get-Item -LiteralPath (Join-Path $outputPath $portableAssets[0].RelativeFileName)
    $versionedPortableName = "NPP-$Version-Portable.zip"
    if ($portablePackage.Name -ne $versionedPortableName) {
        Rename-Item -LiteralPath $portablePackage.FullName -NewName $versionedPortableName
    }
    $portableAssets[0].RelativeFileName = $versionedPortableName

    ConvertTo-Json -InputObject $administratorAssets -Compress |
        Set-Content -NoNewline -Encoding UTF8 -LiteralPath $assetManifestPath

    $latestLauncherPath = Publish-LatestLauncher

    Write-Host "Velopack package is ready: $outputPath"
    Write-Host "Administrator installer (ALLUSERS=1): $(Join-Path $outputPath $versionedInstallerName)"
    Write-Host "Portable ZIP: $(Join-Path $outputPath $versionedPortableName)"
    Write-Host "Launch latest complete build: $latestLauncherPath"

    if (-Not [string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT)) {
        Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "output-path=$outputPath" -Encoding utf8
    }

}
finally {
    Exit-NppBuildLock -Lease $buildLease
    Pop-Location
}

exit 0
