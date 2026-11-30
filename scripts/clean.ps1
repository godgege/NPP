[CmdletBinding(SupportsShouldProcess = $true)]
param ()

$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repositoryPrefix = $repositoryRoot.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar

function Remove-RepositoryItem {
    param ([string] $RelativePath)

    $fullPath = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $RelativePath))
    if (-not $fullPath.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a path outside the repository: $fullPath"
    }

    if (-not (Test-Path -LiteralPath $fullPath)) {
        return
    }

    $currentPath = $fullPath
    while (-not $currentPath.Equals($repositoryRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        if (Test-Path -LiteralPath $currentPath) {
            $item = Get-Item -Force -LiteralPath $currentPath
            if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to clean a path through a reparse point: $currentPath"
            }
        }
        $currentPath = [System.IO.Path]::GetDirectoryName($currentPath)
    }

    if ($PSCmdlet.ShouldProcess($fullPath, 'Remove build output')) {
        Remove-Item -Recurse -Force -LiteralPath $fullPath
    }
}

$counterPath = Join-Path $repositoryRoot 'dist\.build-number'
$buildLease = $null
try {
    if (Test-Path -LiteralPath $counterPath) {
        foreach ($path in @((Join-Path $repositoryRoot 'dist'), $counterPath)) {
            if (((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to access a build counter through a reparse point: $path"
            }
        }
        if (-not $WhatIfPreference) {
            try {
                $buildLease = [IO.File]::Open($counterPath, [IO.FileMode]::Open,
                    [IO.FileAccess]::Read, [IO.FileShare]::None)
            }
            catch [IO.IOException] {
                throw 'Cannot clean while another NPP build or clean is running.'
            }
        }
    }

    foreach ($outputDirectory in @('.vs', 'Tests\results')) {
        Remove-RepositoryItem $outputDirectory
    }
    if (Test-Path -LiteralPath $counterPath) {
        # The counter is local state, not a release asset; retain it across clean.
        Get-ChildItem -LiteralPath (Join-Path $repositoryRoot 'dist') -Force |
            Where-Object { $_.Name -ne '.build-number' } | ForEach-Object {
                Remove-RepositoryItem (Join-Path 'dist' $_.Name)
            }
    }
    else {
        Remove-RepositoryItem 'dist'
    }

    $projectDirectories = @(
        'NPP', 'NPP.Routing', 'NPP.Nodes',
        'NPP.Routing\Native\Redirector',
        'Tests', 'Tests\ConnectivityChecks', 'Tests\NodeChecks', 'Tests\ModernizationChecks'
    )
    foreach ($projectDirectory in $projectDirectories) {
        Remove-RepositoryItem "$projectDirectory\bin"
        Remove-RepositoryItem "$projectDirectory\obj"

        $projectPath = Join-Path $repositoryRoot $projectDirectory
        if (Test-Path -LiteralPath $projectPath) {
            Get-ChildItem -LiteralPath $projectPath -File -Filter '*.*proj.user' | ForEach-Object {
                Remove-RepositoryItem (Join-Path $projectDirectory $_.Name)
            }
        }
    }
}
finally {
    if ($null -ne $buildLease) { $buildLease.Dispose() }
}
