<#
.SYNOPSIS
Build the self-contained desktop app and an x64 Windows installer.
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

    [string] $V2rayNArchivePath = '',
    [ValidateSet('MSI', 'MSIX')]
    [string] $PackageType = 'MSI',
    [switch] $Production,
    [string] $Publisher = $env:NPP_MSIX_PUBLISHER,
    [string] $CertificateThumbprint,
    [string] $ReleaseTag,
    [string] $RepositoryUrl = 'https://github.com/godgege/NPP'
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
        $discoveredPath = & $vswherePath -latest -products '*' `
            -requires Microsoft.Component.MSBuild Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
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
    if ($PackageType -eq 'MSI') {
        $nativeProjects += 'scripts\msi\UninstallCleanup.vcxproj'
    }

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
    $runtimeFrameworkVersion = '11.0.1'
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

    $packParameters = @{
        PublishDirectory = $stagingPath
        OutputDirectory = $outputPath
        Version = $buildInfo.FileVersion
    }
    if ($PackageType -eq 'MSIX') {
        $packParameters.DevelopmentCertificate = -not $Production
        if ($Publisher) { $packParameters.Publisher = $Publisher }
        if ($CertificateThumbprint) { $packParameters.CertificateThumbprint = $CertificateThumbprint }
        & (Join-Path $PSScriptRoot 'msix\pack.ps1') @packParameters
    } else {
        $cleanupDll = Join-Path $PSScriptRoot "msi\bin\$Configuration\NPP.MsiCleanup.dll"
        & (Join-Path $PSScriptRoot 'msi\pack.ps1') @packParameters -CleanupDll $cleanupDll
    }
    if ($Production) {
        & (Join-Path $PSScriptRoot 'pack-portable.ps1') -PublishDirectory $stagingPath -OutputPath (Join-Path $outputPath "NPP-$Version-Portable.zip")
    }
    if ($PackageType -eq 'MSIX' -and $Production -and !$buildInfo.PackageVersion.Contains('-')) {
        if (!$ReleaseTag) { $ReleaseTag = $buildInfo.PackageVersion }
        & (Join-Path $PSScriptRoot 'msix-feed.ps1') -PackagePath (Join-Path $outputPath 'NPP-x64.msix') -RepositoryUrl $RepositoryUrl -ReleaseTag $ReleaseTag
    }

    # The loose build is for local development. Keep its data with its own build.
    [IO.File]::WriteAllText((Join-Path $outputPath '.portable'), '')
    $latestLauncherPath = Publish-LatestLauncher
    Write-Host "$PackageType build is ready: $outputPath"
    Write-Host "Launch latest development build: $latestLauncherPath"

    if (-Not [string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT)) {
        Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "output-path=$outputPath" -Encoding utf8
    }

}
finally {
    Exit-NppBuildLock -Lease $buildLease
    Pop-Location
}

exit 0
