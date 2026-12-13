[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PublishDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][version] $Version,
    [string] $Publisher,
    [string] $CertificateThumbprint,
    [switch] $DevelopmentCertificate
)

$ErrorActionPreference = 'Stop'
$publish = (Get-Item -LiteralPath $PublishDirectory).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($output.Equals($publish, [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($publish.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The package output must be outside the published application directory.'
}
if ($Version.Revision -lt 0 -or ($Version.ToString().Split('.') | Where-Object { [int]$_ -gt 65535 })) {
    throw 'The MSIX version must consist of four numbers between 0 and 65535.'
}
foreach ($required in 'NPP.exe','NPP.DriverHost.exe','NPP.dll','NPP.pri','coreclr.dll','Microsoft.UI.Xaml.dll','bin\nfdriver.sys') {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) {
        throw "The self-contained x64 publish output is missing $required."
    }
}
if ([version](Get-Item -LiteralPath (Join-Path $publish 'NPP.exe')).VersionInfo.FileVersion -ne $Version) {
    throw 'The MSIX version must match the published NPP.exe file version.'
}

# Prefer the SDK restored by this project. Hosted build agents can also use an installed Windows SDK.
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
[xml]$project = Get-Content -Raw -LiteralPath (Join-Path $repo 'NPP\NPP.csproj')
$sdkVersion = $project.SelectSingleNode("//PackageReference[@Include='Microsoft.Windows.SDK.BuildTools']").Version
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$sdkRoots = @((Join-Path $packages "microsoft.windows.sdk.buildtools\$sdkVersion\bin"),
              (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'))
$sdkBin = foreach ($base in $sdkRoots) {
    if (Test-Path -LiteralPath $base) {
        Get-ChildItem -LiteralPath $base -Directory | Where-Object { $_.Name -as [version] } |
            Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'x64' } |
            Where-Object { (Test-Path -LiteralPath (Join-Path $_ 'makeappx.exe')) -and
                           (Test-Path -LiteralPath (Join-Path $_ 'signtool.exe')) -and
                           (Test-Path -LiteralPath (Join-Path $_ 'makepri.exe')) } | Select-Object -First 1
    }
}
$sdkBin = $sdkBin | Select-Object -First 1
if (-not $sdkBin) { throw 'Restore the project or install the Windows SDK with MakeAppx, MakePRI and SignTool.' }

$packageName = if ($DevelopmentCertificate) { 'NPP.Desktop.Dev' } else { 'NPP.Desktop' }
$fileName = if ($DevelopmentCertificate) { 'NPP-x64-dev.msix' } else { 'NPP-x64.msix' }
if (-not $Publisher) {
    $Publisher = if ($DevelopmentCertificate) { 'CN=NPP Development' } elseif ($env:NPP_MSIX_PUBLISHER) {
        $env:NPP_MSIX_PUBLISHER
    } else { 'CN=NPP' }
}
$pfx = $env:NPP_MSIX_PFX_PATH
if ($CertificateThumbprint -and $pfx) { throw 'Select either a certificate thumbprint or a PFX.' }
if (-not ($DevelopmentCertificate -or $CertificateThumbprint -or $pfx)) {
    throw 'Supply a production signing certificate, or select -DevelopmentCertificate for a local build.'
}
$packagePath = Join-Path $output $fileName
$publicPath = Join-Path $output 'NPP-development.cer'
if ((Test-Path -LiteralPath $packagePath) -or ($DevelopmentCertificate -and (Test-Path -LiteralPath $publicPath))) {
    throw "A package or its development certificate already exists in $output."
}

$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$temp = Join-Path $tempRoot ('NPP-msix-' + [guid]::NewGuid().ToString('N'))
$resourceRoot = Join-Path $temp 'resources'
$assets = Join-Path $resourceRoot 'PackageAssets'
[IO.Directory]::CreateDirectory($assets) | Out-Null
$certificate = $null
$key = $null
try {
    $password = $env:NPP_MSIX_PFX_PASSWORD
    if ($CertificateThumbprint) {
        if ($CertificateThumbprint -notmatch '^[0-9a-fA-F]{40}$') { throw 'Invalid certificate thumbprint.' }
        $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    } elseif ($pfx) {
        $pfx = (Get-Item -LiteralPath $pfx).FullName
        $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
            $pfx, [string]$password, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    } else {
        $key = [Security.Cryptography.RSA]::Create()
        $key.KeySize = 2048
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new($Publisher, $key,
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $usage = [Security.Cryptography.OidCollection]::new()
        $null = $usage.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage, $true))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false,$false,0,$true))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
            [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $true))
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddMonths(3))
        $pfx = Join-Path $temp 'development.pfx'
        $password = [guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllBytes($pfx, $certificate.Export('Pfx', $password))
    }
    if (-not $certificate.HasPrivateKey -or $certificate.Subject -cne $Publisher) {
        throw "The signing certificate must have a private key and match the manifest publisher '$Publisher'."
    }

    [xml]$manifest = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.xml')
    $manifest.Package.Identity.Name = $packageName
    $manifest.Package.Identity.Version = $Version.ToString()
    $manifest.Package.Identity.Publisher = $Publisher
    if ($DevelopmentCertificate) {
        $manifest.Package.Properties.DisplayName = 'NPP (Dev)'
        $manifest.Package.Applications.Application.VisualElements.DisplayName = 'NPP (Dev)'
        $manifest.SelectSingleNode("//*[local-name()='Service']").SetAttribute('Name', 'NppRoutingDriverHostDev')
    }
    $manifestPath = Join-Path $temp 'AppxManifest.xml'
    $manifest.Save($manifestPath)

    Add-Type -AssemblyName System.Drawing
    $logo = [Drawing.Image]::FromFile((Join-Path $repo 'NPP\Assets\NPP.png'))
    try {
        $sizes = [ordered]@{ StoreLogo=50; Square44x44Logo=44; Square150x150Logo=150 }
        foreach ($name in $sizes.Keys) {
            $size = $sizes[$name]
            $bitmap = [Drawing.Bitmap]::new($size, $size)
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.DrawImage($logo, 0, 0, $size, $size)
                $bitmap.Save((Join-Path $assets "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
            } finally { $graphics.Dispose(); $bitmap.Dispose() }
        }
    } finally { $logo.Dispose() }

    # Reindex the compiled application XBF and strings under this package's actual resource-map name.
    Copy-Item -LiteralPath (Join-Path $publish 'NPP.pri') -Destination $resourceRoot
    $pri = Join-Path $temp 'resources.pri'
    & (Join-Path $sdkBin 'makepri.exe') new /pr $resourceRoot /cf (Join-Path $PSScriptRoot 'priconfig.xml') /in $packageName /of $pri | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "MakePRI failed ($LASTEXITCODE)." }

    # A map avoids a second copy of the large self-contained runtime and bundled node clients.
    $map = [Collections.Generic.List[string]]::new()
    $map.Add('[Files]')
    $map.Add('"{0}" "AppxManifest.xml"' -f $manifestPath)
    $map.Add('"{0}" "resources.pri"' -f $pri)
    foreach ($file in (Get-ChildItem -LiteralPath $assets -File)) {
        $map.Add(('"{0}" "PackageAssets\{1}"' -f $file.FullName, $file.Name))
    }
    foreach ($entry in (Get-ChildItem -LiteralPath $publish -Recurse -Force)) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Unexpected reparse point in publish output: $($entry.FullName)" }
        if ($entry.PSIsContainer) { continue }
        $relative = $entry.FullName.Substring($publish.TrimEnd('\').Length + 1)
        if ($relative -in @('AppxManifest.xml','resources.pri','AppxBlockMap.xml','AppxSignature.p7x','[Content_Types].xml') -or
            $relative.StartsWith('PackageAssets\', [StringComparison]::OrdinalIgnoreCase) -or
            $entry.Extension -in @('.pfx','.p12','.key')) { throw "Unexpected file in publish output: $relative" }
        $map.Add(('"{0}" "{1}"' -f $entry.FullName, $relative))
    }
    $mapping = Join-Path $temp 'package.map'
    [IO.File]::WriteAllLines($mapping, $map, [Text.UTF8Encoding]::new($true))
    $package = Join-Path $temp $fileName
    & (Join-Path $sdkBin 'makeappx.exe') pack /f $mapping /p $package /h SHA256 | Select-Object -Last 3 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed ($LASTEXITCODE)." }

    $signArgs = @('sign','/fd','SHA256')
    if ($CertificateThumbprint) { $signArgs += @('/sha1', $CertificateThumbprint) }
    else {
        $signArgs += @('/f', $pfx)
        if ($password) { $signArgs += @('/p', $password) }
    }
    if (-not $DevelopmentCertificate -and $env:NPP_MSIX_TIMESTAMP_URL) {
        $signArgs += @('/tr', $env:NPP_MSIX_TIMESTAMP_URL, '/td', 'SHA256')
    }
    & (Join-Path $sdkBin 'signtool.exe') @signArgs $package | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed ($LASTEXITCODE)." }

    [IO.Directory]::CreateDirectory($output) | Out-Null
    if ($DevelopmentCertificate) {
        $cer = Join-Path $temp 'NPP-development.cer'
        [IO.File]::WriteAllBytes($cer, $certificate.Export('Cert'))
        [IO.File]::Move($cer, $publicPath)
    }
    try { [IO.File]::Move($package, $packagePath) }
    catch {
        if ($DevelopmentCertificate) { [IO.File]::Delete($publicPath) }
        throw
    }
    Write-Host "Signed package: $packagePath"
} finally {
    if ($certificate) { $certificate.Dispose() }
    if ($key) { $key.Dispose() }
    $scratch = Get-Item -LiteralPath $temp
    if ($scratch.Parent.FullName -ne $tempRoot -or $scratch.Name -notmatch '^NPP-msix-[a-f0-9]{32}$' -or
        ($scratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to clean an unexpected temporary path: $($scratch.FullName)"
    }
    Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
}
