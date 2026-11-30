param (
    [Parameter()]
    [string] $SourcePath = '',

    [Parameter()]
    [string] $Version = ''
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repositoryPrefix = $repositoryRoot.TrimEnd('\') + '\'
$source = $null

function Get-ReleaseVersion {
    param ([string] $ProductVersion)

    $parts = $ProductVersion -split '\+', 2
    if ($parts.Count -eq 1) { return $ProductVersion }
    $metadata = $parts[1] -replace '(?:^|\.)build\.[1-9][0-9]*(?:\.[1-9][0-9]*)?$', ''
    if ($metadata.Length -eq 0) { return $parts[0] }
    return $parts[0] + '+' + $metadata
}

if (-not [string]::IsNullOrWhiteSpace($SourcePath)) {
    $source = if ([IO.Path]::IsPathRooted($SourcePath)) {
        [IO.Path]::GetFullPath($SourcePath)
    } else {
        [IO.Path]::GetFullPath((Join-Path $repositoryRoot $SourcePath))
    }
    $source = $source.TrimEnd('\', '/')
    if (-not $source.StartsWith($repositoryPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The portable source must be a child of this repository.'
    }
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    if ($null -ne $source) {
        $Version = Get-ReleaseVersion -ProductVersion (Get-Item -LiteralPath (Join-Path $source 'NPP.exe')).VersionInfo.ProductVersion
    } else {
        [xml] $project = Get-Content -Raw -LiteralPath (Join-Path $repositoryRoot 'NPP\NPP.csproj')
        $Version = @($project.Project.PropertyGroup | ForEach-Object { @($_.Version, $_.VersionPrefix) } |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) | Select-Object -First 1
    }
}
$Version = ($Version.Trim() -replace '^[vV]', '')
if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?(?:\+[0-9A-Za-z](?:[0-9A-Za-z.-]*[0-9A-Za-z])?)?$') {
    throw "Version must be a SemVer 2 version with three numeric parts: $Version"
}

$target = Join-Path $repositoryRoot "dist\$Version\NPP"
if ($null -eq $source) { $source = $target }
$shortcutName = 'NPP-Portable.lnk'
foreach ($required in @('NPP.exe', 'NPP.dll', 'NPP.Routing.dll', 'NPP.Nodes.dll', 'clients\v2rayN\v2rayN.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $source $required) -PathType Leaf)) {
        throw "Portable build is incomplete: $required"
    }
}
$sourceVersion = Get-ReleaseVersion -ProductVersion (Get-Item -LiteralPath (Join-Path $source 'NPP.exe')).VersionInfo.ProductVersion
if ($sourceVersion -ne $Version) {
    throw "Portable build version does not match the requested directory version: $Version"
}

# Default builds already use the canonical directory. Only copy files when
# importing a build from an explicitly selected alternative source.
$changes = @()
$sourceFiles = if (-not $source.Equals($target, [StringComparison]::OrdinalIgnoreCase)) {
    Get-ChildItem -LiteralPath $source -Recurse -File
} else { @() }
foreach ($file in $sourceFiles) {
    $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
    if ($relative -eq $shortcutName) { continue }
    $destination = Join-Path $target $relative
    if (-not (Test-Path -LiteralPath $destination -PathType Leaf) -or
        (Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        $changes += [pscustomobject]@{ Source = $file.FullName; Destination = $destination }
    }
}

# Preflight every changed file before copying any of them, so a locked DLL
# cannot leave a mixture of old and new XAML/assemblies in the shared folder.
foreach ($change in $changes) {
    if (Test-Path -LiteralPath $change.Destination -PathType Leaf) {
        try {
            $handle = [IO.File]::Open($change.Destination, [IO.FileMode]::Open,
                [IO.FileAccess]::ReadWrite, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            $handle.Dispose()
        }
        catch {
            throw "Close NPP from its tray menu inside Sandbox, then run scripts\update-portable.ps1 again. File in use: $($change.Destination)"
        }
    }
}

foreach ($change in $changes) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($change.Destination)) | Out-Null
    Copy-Item -LiteralPath $change.Source -Destination $change.Destination -Force
}

$shortcutLocations = @(
    @{ Directory = $target; GuestDirectory = 'C:\Users\WDAGUtilityAccount\Desktop\NPP-Portable' }
)
$shell = New-Object -ComObject WScript.Shell
try {
    foreach ($location in $shortcutLocations) {
        [IO.Directory]::CreateDirectory($location.Directory) | Out-Null
        $shortcut = $shell.CreateShortcut((Join-Path $location.Directory $shortcutName))
        try {
            $shortcut.TargetPath = Join-Path $location.GuestDirectory 'NPP.exe'
            $shortcut.WorkingDirectory = $location.GuestDirectory
            $shortcut.IconLocation = $shortcut.TargetPath + ',0'
            $shortcut.Description = 'NPP'
            $shortcut.Save()
        }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut) }
    }
}
finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }

$sandboxPath = Join-Path $repositoryRoot 'NPP-Sandbox.wsb'
$sandbox = New-Object System.Xml.XmlDocument
$sandbox.PreserveWhitespace = $true
$sandbox.Load($sandboxPath)
$mappedFolder = $sandbox.SelectSingleNode('/Configuration/MappedFolders/MappedFolder/HostFolder')
if ($null -eq $mappedFolder) { throw 'NPP-Sandbox.wsb is missing its mapped host folder.' }
if (-not $mappedFolder.InnerText.Equals($target, [StringComparison]::OrdinalIgnoreCase)) {
    $mappedFolder.InnerText = $target
    [IO.File]::WriteAllText($sandboxPath, $sandbox.OuterXml, [Text.UTF8Encoding]::new($false))
}
Write-Host "Latest portable build: $target"
Write-Host "Updated files: $($changes.Count). Entry: $shortcutName"
Write-Host "Sandbox mapping: $target"
