param([Parameter(Mandatory)][string] $PackagePath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
if ($PSVersionTable.PSEdition -eq 'Core') { Add-Type -AssemblyName System.Security.Cryptography.Pkcs }
else { Add-Type -AssemblyName System.Security }

$file = Get-Item -LiteralPath $PackagePath
$archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
try {
    function Read-PackageXml([string] $Name) {
        $stream = $archive.GetEntry($Name).Open()
        try {
            $doc = [xml]::new()
            $doc.Load($stream)
            return $doc
        } finally { $stream.Dispose() }
    }

    $manifest = Read-PackageXml 'AppxManifest.xml'
    $identity = $manifest.Package.Identity
    if ($identity.Name -cnotin 'NPP.Desktop','NPP.Desktop.Dev' -or
        $identity.ProcessorArchitecture -ne 'x64' -or $identity.Version -notmatch '^\d+\.\d+\.\d+\.\d+$') {
        throw 'Unexpected MSIX identity.'
    }
    $app = $manifest.Package.Applications.Application
    if ($app.Id -cne 'NPP' -or $app.Executable -ine 'NPP.exe') { throw 'Wrong application entry point.' }
    $caps = @($manifest.SelectNodes("//*[local-name()='Capability']") | ForEach-Object { $_.GetAttribute('Name') })
    foreach ($capability in 'runFullTrust','allowElevation','packagedServices','localSystemServices') {
        if ($capability -notin $caps) { throw "Missing MSIX capability $capability" }
    }
    $extension = $app.SelectSingleNode("*[local-name()='Extensions']/*[@Category='windows.service']")
    $service = $extension.SelectSingleNode("*[local-name()='Service']")
    $serviceName = if ($identity.Name -ceq 'NPP.Desktop.Dev') { 'NppRoutingDriverHostDev' } else { 'NppRoutingDriverHost' }
    if ($extension.Executable -ine 'NPP.DriverHost.exe' -or $service.Name -cne $serviceName -or
        $service.StartupType -ine 'manual' -or $service.StartAccount -ine 'localSystem') { throw 'Unexpected packaged driver host declaration.' }

    $required = @('AppxManifest.xml','AppxBlockMap.xml','AppxSignature.p7x','resources.pri','NPP.exe','NPP.dll',
        'NPP.Nodes.dll','NPP.Routing.dll','NPP.DriverHost.exe','Redirector.bin','nfapi.dll','bin/nfdriver.sys','clients/v2rayN/v2rayN.exe')
    $visuals = $app.SelectSingleNode("*[local-name()='VisualElements']")
    $required += @($manifest.Package.Properties.Logo, $visuals.Square44x44Logo, $visuals.Square150x150Logo)
    foreach ($name in $required) {
        $entry = $archive.GetEntry($name.Replace('\','/'))
        if (!$entry -or !$entry.Length) { throw "Missing package file: $name" }
    }
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName -match '(?i)(^|/)([^/]+\.pfx|Velopack\.dll|Update\.exe|\.portable)$|^clients/v2rayN/gui') {
            throw "Unexpected package payload: $($entry.FullName)"
        }
    }
    $reader = [IO.BinaryReader]::new($archive.GetEntry('AppxSignature.p7x').Open())
    try {
        if ([Text.Encoding]::ASCII.GetString($reader.ReadBytes(4)) -cne 'PKCX') { throw 'Invalid MSIX signature header.' }
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
        $cms.Decode($reader.ReadBytes([int]$archive.GetEntry('AppxSignature.p7x').Length))
        $cms.CheckSignature($true)
        if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.Subject -cne $identity.Publisher) {
            throw 'The package signer does not match its manifest publisher.'
        }
    } finally { $reader.Dispose() }
    Write-Output "PASS: signed $($identity.Name) $($identity.Version) x64; desktop entry, elevation and payload verified."
}
finally { $archive.Dispose() }
