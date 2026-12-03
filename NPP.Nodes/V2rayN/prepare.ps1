param (
    [Parameter()]
    [string] $ArchivePath = '',

    [switch] $ValidateOnly
)

$ErrorActionPreference = 'Stop'
$resourceRoot = $PSScriptRoot
$packagePath = Join-Path $resourceRoot 'client'
$metadataPath = Join-Path $resourceRoot 'v2rayN.package.json'
$metadata = Get-Content -Raw -LiteralPath $metadataPath | ConvertFrom-Json
$markerPath = Join-Path $packagePath 'package.json'

function Get-PreparedResourceIssue {
    if (-not (Test-Path -LiteralPath $packagePath -PathType Container)) {
        return 'the resource directory is missing'
    }
    if (((Get-Item -Force -LiteralPath $packagePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        return 'the resource directory is a reparse point'
    }
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
        return 'the local package metadata is missing'
    }

    try {
        $installed = Get-Content -Raw -LiteralPath $markerPath | ConvertFrom-Json
    }
    catch {
        return 'the local package metadata is unreadable'
    }
    if ($installed.version -ne $metadata.version -or $installed.sha256 -ne $metadata.sha256) {
        return 'the local package metadata does not match the pinned version and archive SHA256'
    }

    foreach ($requiredFile in $metadata.requiredFiles) {
        $path = Join-Path $packagePath $requiredFile
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-Item -LiteralPath $path).Length -eq 0) {
            return "the resource is missing or empty: $requiredFile"
        }
    }
}

if ($ValidateOnly -or [string]::IsNullOrWhiteSpace($ArchivePath)) {
    $issue = Get-PreparedResourceIssue
    if ([string]::IsNullOrEmpty($issue)) {
        Write-Host "v2rayN $($metadata.version) resources are ready: $packagePath"
        return
    }
    if ($ValidateOnly) {
        throw "v2rayN $($metadata.version) is not ready for publishing because $issue. Run NPP.Nodes\V2rayN\prepare.ps1 first, or use scripts\build.ps1 to prepare and package it."
    }
}

$stagingPath = Join-Path $resourceRoot ('.v2rayN-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stagingPath | Out-Null
try {
    if ([string]::IsNullOrWhiteSpace($ArchivePath)) {
        $ArchivePath = Join-Path $stagingPath 'v2rayN.zip'
        Write-Host "Downloading v2rayN $($metadata.version)..."
        Invoke-WebRequest -Uri $metadata.url -OutFile $ArchivePath
    }

    $actualHash = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash
    if ($actualHash -ne $metadata.sha256) {
        throw "v2rayN archive SHA256 mismatch. Expected $($metadata.sha256), found $actualHash."
    }

    Expand-Archive -LiteralPath $ArchivePath -DestinationPath (Join-Path $stagingPath 'extracted')
    $extractedPath = Join-Path (Join-Path $stagingPath 'extracted') $metadata.archiveRoot
    foreach ($requiredFile in $metadata.requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $extractedPath $requiredFile) -PathType Leaf)) {
            throw "v2rayN resource is missing: $requiredFile"
        }
    }

    # This directory contains distribution files only. Never replace a directory
    # into which somebody has launched the portable client and saved their data.
    foreach ($userDirectory in @('guiConfigs', 'guiBackups', 'guiLogs')) {
        if (Test-Path -LiteralPath (Join-Path $packagePath $userDirectory)) {
            throw "Move user data out of NPP.Nodes\V2rayN\client before replacing resources: $userDirectory"
        }
    }

    $resourcePrefix = [IO.Path]::GetFullPath($resourceRoot).TrimEnd('\') + '\'
    $resolvedPackage = [IO.Path]::GetFullPath($packagePath)
    $resolvedExtracted = [IO.Path]::GetFullPath($extractedPath)
    if (-not $resolvedPackage.StartsWith($resourcePrefix, [StringComparison]::OrdinalIgnoreCase) -or
        -not $resolvedExtracted.StartsWith([IO.Path]::GetFullPath($stagingPath) + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Resource paths must remain inside NPP.Nodes\V2rayN.'
    }
    if (Test-Path -LiteralPath $packagePath) {
        if (((Get-Item -Force -LiteralPath $packagePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'The v2rayN resource directory cannot be a reparse point.'
        }
        Remove-Item -Recurse -Force -LiteralPath $resolvedPackage
    }
    Move-Item -LiteralPath $resolvedExtracted -Destination $resolvedPackage
    Copy-Item -LiteralPath $metadataPath -Destination $markerPath
    Copy-Item -LiteralPath (Join-Path $resourceRoot 'v2rayN.LICENSE') -Destination (Join-Path $packagePath 'LICENSE')
    Write-Host "v2rayN $($metadata.version) resources prepared: $packagePath"
}
finally {
    $resolvedStaging = [IO.Path]::GetFullPath($stagingPath)
    $stagingPrefix = [IO.Path]::GetFullPath($resourceRoot).TrimEnd('\') + '\.v2rayN-'
    if ($resolvedStaging.StartsWith($stagingPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedStaging)) {
        Remove-Item -Recurse -Force -LiteralPath $resolvedStaging
    }
}
