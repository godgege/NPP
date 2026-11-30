<#
.SYNOPSIS
Build NPP, create installers and update packages, and prepare Windows Sandbox.
.EXAMPLE
.\scripts\build.ps1
.EXAMPLE
.\scripts\build.ps1 -Version 1.1.11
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

    [switch] $PreviousReleaseIsPrerelease,

    [switch] $SkipPortableSync
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repositoryPrefix = $repositoryRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar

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

function Reset-RepositoryDirectory {
    param (
        [Parameter(Mandatory = $true)]
        [string]
        $Path
    )

    $safePath = Get-RepositoryChildPath -Path $Path
    Assert-NoRepositoryReparsePoint -Path $safePath

    if (Test-Path -LiteralPath $safePath) {
        Remove-Item -Recurse -Force -LiteralPath $safePath
    }

    New-Item -ItemType Directory -Force -Path $safePath | Out-Null
    return $safePath
}

function Get-DefaultVersion {
    # Branch and pull-request builds also expose GITHUB_REF_NAME (for example
    # "main" or "123/merge"). Only a SemVer tag is a valid version override;
    # all other CI refs must use the version declared by the NPP project.
    if ($env:GITHUB_REF_TYPE -eq 'tag' -and -Not [string]::IsNullOrWhiteSpace($env:GITHUB_REF_NAME)) {
        $tagVersion = ($env:GITHUB_REF_NAME.Trim() -replace '^[vV]', '')
        if ($tagVersion -match '^\d+\.\d+\.\d+(?:-[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?(?:\+[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?$') {
            return $tagVersion
        }
    }

    $projectPath = Join-Path $repositoryRoot 'NPP\NPP.csproj'
    [xml] $project = Get-Content -Raw -LiteralPath $projectPath
    $projectVersion = @(
        $project.Project.PropertyGroup |
            ForEach-Object { @($_.Version, $_.VersionPrefix) } |
            Where-Object { -Not [string]::IsNullOrWhiteSpace($_) }
    ) | Select-Object -First 1

    if (-Not [string]::IsNullOrWhiteSpace($projectVersion)) {
        return $projectVersion
    }

    throw 'Declare a version in NPP/NPP.csproj or supply -Version.'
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
        '^(?<numeric>\d+\.\d+\.\d+)(?:-[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?(?:\+[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?$')
    if (-Not $match.Success) {
        throw "Version must be a SemVer 2 version with three numeric parts: $Value"
    }

    $numericVersion = "$($match.Groups['numeric'].Value).0"

    return [pscustomobject]@{
        Semantic = $semanticVersion
        Numeric  = $numericVersion
    }
}

function New-BuildInfo {
    param ([string] $Version, [string] $RequestedNumber = '')

    $number = $RequestedNumber
    if ([string]::IsNullOrWhiteSpace($number) -and $env:GITHUB_ACTIONS -eq 'true') {
        $number = $env:GITHUB_RUN_ID
        if ($number -notmatch '^[1-9][0-9]*$') {
            throw 'GitHub Actions did not provide a valid GITHUB_RUN_ID.'
        }
        $attempt = if ([string]::IsNullOrWhiteSpace($env:GITHUB_RUN_ATTEMPT)) { '1' } else { $env:GITHUB_RUN_ATTEMPT }
        if ($attempt -notmatch '^[1-9][0-9]*$') {
            throw 'GitHub Actions did not provide a valid GITHUB_RUN_ATTEMPT.'
        }
        if ($attempt -ne '1') { $number += ".$attempt" }
    }
    if (-not [string]::IsNullOrWhiteSpace($number) -and $number -notmatch '^[1-9][0-9]*(?:\.[1-9][0-9]*)?$') {
        throw 'BuildNumber must be a positive integer, optionally followed by a numeric retry number.'
    }

    $counterPath = Get-RepositoryChildPath -Path 'dist\.build-number'
    Assert-NoRepositoryReparsePoint -Path $counterPath
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($counterPath)) | Out-Null
    try {
        # Keep this lease for the entire build: concurrent builds share output paths.
        $lease = [IO.File]::Open($counterPath, [IO.FileMode]::OpenOrCreate,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    catch [IO.IOException] {
        throw "Cannot acquire the NPP build counter. Another build or clean may be running: $counterPath"
    }

    try {
        if ([string]::IsNullOrWhiteSpace($number)) {
            $reader = [IO.StreamReader]::new($lease, [Text.Encoding]::UTF8, $true, 1024, $true)
            try { $storedNumber = $reader.ReadToEnd().Trim() }
            finally { $reader.Dispose() }
            [long] $previousNumber = 0
            if ($storedNumber.Length -gt 0 -and
                ($storedNumber -notmatch '^[0-9]+$' -or
                 -not [long]::TryParse($storedNumber, [ref] $previousNumber))) {
                throw "The local build counter is invalid: $counterPath"
            }
            if ($previousNumber -eq [long]::MaxValue) {
                throw 'The local build counter has reached its maximum value.'
            }
            $number = ($previousNumber + 1).ToString([Globalization.CultureInfo]::InvariantCulture)
            $bytes = [Text.Encoding]::UTF8.GetBytes($number)
            $lease.Position = 0
            $lease.SetLength(0)
            $lease.Write($bytes, 0, $bytes.Length)
            $lease.Flush($true)
        }

        $separator = if ($Version.Contains('+')) { '.' } else { '+' }
        return [pscustomobject]@{
            Number = $number
            InformationalVersion = "$Version${separator}build.$number"
            Lease = $lease
        }
    }
    catch {
        $lease.Dispose()
        throw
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

function Reset-PackageOutputDirectory {
    param ([string] $PackPath, [string] $OutputPath)

    Assert-PackageDirectories -PackPath $PackPath -OutputPath $OutputPath
    $sourcePath = (Get-RepositoryChildPath -Path $PackPath).TrimEnd('\', '/')
    $packagePath = (Get-RepositoryChildPath -Path $OutputPath).TrimEnd('\', '/')
    $sourceEntry = $null
    if ($sourcePath.StartsWith($packagePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        # The runnable app shares its version directory with the package files.
        # Preserve its entire branch when clearing the previous package output.
        $sourceEntry = ([System.IO.Path]::GetRelativePath($packagePath, $sourcePath) -split '[\\/]')[0]
    }

    if (Test-Path -LiteralPath $packagePath) {
        Get-ChildItem -LiteralPath $packagePath -Force |
            Where-Object { $_.Name -ne $sourceEntry } |
            Remove-Item -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $packagePath | Out-Null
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

$buildInfo = $null
Push-Location $repositoryRoot

try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = Get-DefaultVersion
    }

    $versionInfo = Get-VersionInfo -Value $Version
    $Version = $versionInfo.Semantic
    $buildInfo = New-BuildInfo -Version $Version -RequestedNumber $BuildNumber
    Write-Host "Building NPP $Version (Build $($buildInfo.Number))..."
    $outputPath = Get-RepositoryChildPath -Path "dist\$Version"
    $stagingPath = Get-RepositoryChildPath -Path (Join-Path $outputPath 'NPP')
    Assert-PackageDirectories -PackPath $stagingPath -OutputPath $outputPath

    $applicationManifestPath = Join-Path $repositoryRoot 'NPP\app.manifest'
    Assert-AdministratorManifest -Path $applicationManifestPath
    & (Join-Path $repositoryRoot 'NPP.Nodes\V2rayN\prepare.ps1')
    $stagingPath = Reset-RepositoryDirectory -Path $stagingPath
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
    Write-Host "Publishing NPP $($versionInfo.Semantic) with self-contained .NET $runtimeFrameworkVersion..."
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
        "-p:Version=$($versionInfo.Semantic)",
        "-p:AssemblyVersion=$($versionInfo.Numeric)",
        "-p:FileVersion=$($versionInfo.Numeric)",
        "-p:InformationalVersion=$($buildInfo.InformationalVersion)",
        '-p:IncludeSourceRevisionInInformationalVersion=false'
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
        (Join-Path $stagingPath 'clients\v2rayN\v2rayN.exe'),
        (Join-Path $stagingPath 'clients\v2rayN\package.json'),
        (Join-Path $stagingPath 'clients\v2rayN\LICENSE'),
        (Join-Path $stagingPath 'clients\v2rayN\bin\xray\xray.exe'),
        (Join-Path $stagingPath 'NPP.ico')
    )) {
        if (-Not (Test-Path -LiteralPath $stagedFile -PathType Leaf)) {
            throw "NPP staging verification failed: $stagedFile"
        }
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
    $publishedVersion = (Get-Item -LiteralPath $mainExecutable).VersionInfo.ProductVersion
    if (-not [string]::Equals($publishedVersion, $buildInfo.InformationalVersion, [System.StringComparison]::Ordinal)) {
        throw "NPP staging version mismatch: expected $($buildInfo.InformationalVersion), found $publishedVersion."
    }

    Write-Host "NPP staging is ready: $stagingPath"
    Write-Host "NPP.exe product version: $publishedVersion"
    Write-Host 'NPP.exe execution level: requireAdministrator'

    Reset-PackageOutputDirectory -PackPath $stagingPath -OutputPath $outputPath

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

    Write-Host "Velopack package is ready: $outputPath"
    Write-Host "Administrator installer (ALLUSERS=1): $(Join-Path $outputPath $versionedInstallerName)"
    Write-Host "Portable ZIP: $(Join-Path $outputPath $versionedPortableName)"

    # Prepare local Sandbox only after packaging, so the Sandbox shortcut is
    # not included in the distributed portable ZIP or update packages.
    if (-Not $SkipPortableSync) {
        & (Join-Path $PSScriptRoot 'update-portable.ps1') -Version $Version
    }
}
finally {
    if ($null -ne $buildInfo) { $buildInfo.Lease.Dispose() }
    Pop-Location
}

exit 0
