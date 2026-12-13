param (
    [Parameter(Mandatory)][string] $PackagePath,
    [Parameter(Mandatory)][uri] $RepositoryUrl,
    [Parameter(Mandatory)][string] $ReleaseTag
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = Get-Item -LiteralPath $PackagePath
if (-not $RepositoryUrl.IsAbsoluteUri -or $RepositoryUrl.Scheme -ne 'https' -or
    $RepositoryUrl.Query -or $RepositoryUrl.Fragment -or $RepositoryUrl.UserInfo -or
    $ReleaseTag -notmatch '^[vV]?\d+\.\d+\.\d+(?:\+[A-Za-z0-9.-]+)?$') {
    throw 'A stable release tag and HTTPS repository URL are required for the update feed.'
}
$archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
try {
    $manifest = [xml]::new()
    $entry = $archive.GetEntry('AppxManifest.xml')
    if (!$entry) { throw 'The update package does not contain AppxManifest.xml.' }
    $stream = $entry.Open()
    try { $manifest.Load($stream) } finally { $stream.Dispose() }
}
finally { $archive.Dispose() }
$identity = $manifest.Package.Identity
if ($identity.Name -cne 'NPP.Desktop' -or $identity.ProcessorArchitecture -ne 'x64') {
    throw 'The update feed requires the production NPP x64 package identity.'
}
$releaseVersion = ($ReleaseTag -replace '^[vV]', '' -split '\+', 2)[0]
$packageVersion = $null
if (-not [version]::TryParse($identity.Version, [ref]$packageVersion) -or $packageVersion.Revision -lt 0 -or
    $packageVersion.ToString(3) -cne $releaseVersion -or [string]::IsNullOrWhiteSpace($identity.Publisher)) {
    throw 'The update feed requires a publisher and a four-part MSIX version matching its release tag.'
}
$base = $RepositoryUrl.AbsoluteUri.TrimEnd('/')
[xml]$feed = @'
<AppInstaller xmlns="http://schemas.microsoft.com/appx/appinstaller/2018">
  <MainPackage />
  <UpdateSettings><OnLaunch HoursBetweenUpdateChecks="0" /></UpdateSettings>
</AppInstaller>
'@
$feed.DocumentElement.SetAttribute('Version', $identity.Version)
$feed.DocumentElement.SetAttribute('Uri', "$base/releases/latest/download/NPP.appinstaller")
$main = $feed.DocumentElement.SelectSingleNode("*[local-name()='MainPackage']")
foreach ($attribute in 'Name','Publisher','Version','ProcessorArchitecture') {
    $main.SetAttribute($attribute, $identity.GetAttribute($attribute))
}
$main.SetAttribute('Uri', "$base/releases/download/$([Uri]::EscapeDataString($ReleaseTag))/$([Uri]::EscapeDataString($package.Name))")
$feed.Save((Join-Path $package.DirectoryName 'NPP.appinstaller'))
