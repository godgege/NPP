[CmdletBinding(SupportsShouldProcess = $true)]
param ()

$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repositoryPrefix = $repositoryRoot.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
. (Join-Path $PSScriptRoot 'build-lock.ps1')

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

$buildLease = $null
try {
    if (-not $WhatIfPreference) {
        $buildLease = Enter-NppBuildLock -RepositoryRoot $repositoryRoot
    }

    foreach ($outputDirectory in @('.vs', 'Tests\results', 'dist')) {
        Remove-RepositoryItem $outputDirectory
    }

    $projectDirectories = @(
        'NPP', 'NPP.Routing', 'NPP.Nodes',
        'NPP.Routing\Native\Redirector', 'NPP.Routing\Native\DriverHost',
        'Tests', 'Tests\ConnectivityChecks', 'Tests\NodeChecks', 'Tests\ModernizationChecks',
        'Tests\InteractionChecks', 'Tests\SandboxChecks'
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
    Exit-NppBuildLock -Lease $buildLease
}
