function Test-AppInstallerFeed([string] $FeedScript, [string] $Directory) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Directory]::CreateDirectory($Directory) | Out-Null
    function New-PackageFixture([string] $Name, [string] $Path) {
        [xml]$manifest = '<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity /></Package>'
        $identity = $manifest.DocumentElement.FirstChild
        $identity.SetAttribute('Name', $Name)
        $identity.SetAttribute('Version', '1.2.3.29')
        $identity.SetAttribute('ProcessorArchitecture', 'x64')
        $identity.SetAttribute('Publisher', $publisher)
        $archive = [IO.Compression.ZipFile]::Open($Path, 'Create')
        try {
            $stream = $archive.CreateEntry('AppxManifest.xml').Open()
            try { $manifest.Save($stream) } finally { $stream.Dispose() }
        } finally { $archive.Dispose() }
    }

    $publisher = 'CN="Sample & Co.", O="NPP <Testing>"'
    $packageFile = Join-Path $Directory 'NPP-x64.msix'
    $feedFile = Join-Path $Directory 'NPP.appinstaller'
    New-PackageFixture 'NPP.Desktop' $packageFile
    $repository = 'https://github.com/example/NPP/'
    & $FeedScript -PackagePath $packageFile -RepositoryUrl $repository -ReleaseTag 'v1.2.3+29'
    [xml]$feed = [IO.File]::ReadAllText($feedFile)
    $root = $feed.DocumentElement
    $ns = [Xml.XmlNamespaceManager]::new($feed.NameTable)
    $ns.AddNamespace('ai', 'http://schemas.microsoft.com/appx/appinstaller/2018')
    $main = $root.SelectSingleNode('ai:MainPackage', $ns)
    Check ($root.NamespaceURI -ceq $ns.LookupNamespace('ai') -and
        $root.GetAttribute('Version') -ceq '1.2.3.29' -and $main.GetAttribute('Version') -ceq '1.2.3.29' -and
        $main.GetAttribute('Name') -ceq 'NPP.Desktop' -and $main.GetAttribute('ProcessorArchitecture') -ceq 'x64' -and
        $main.GetAttribute('Publisher') -ceq $publisher) 'the feed preserves the package identity, build version and publisher XML characters'
    Check ($root.GetAttribute('Uri') -ceq 'https://github.com/example/NPP/releases/latest/download/NPP.appinstaller' -and
        $main.GetAttribute('Uri') -ceq 'https://github.com/example/NPP/releases/download/v1.2.3%2B29/NPP-x64.msix' -and
        $root.SelectSingleNode('ai:UpdateSettings/ai:OnLaunch', $ns).GetAttribute('HoursBetweenUpdateChecks') -eq '0') `
        'the stable update URI stays fixed and the download URI preserves the exact escaped v-prefixed tag'

    $before = (Get-FileHash -LiteralPath $feedFile).Hash
    $development = Join-Path $Directory 'NPP-x64-dev.msix'
    New-PackageFixture 'NPP.Desktop.Dev' $development
    Reject { & $FeedScript -PackagePath $development -RepositoryUrl $repository -ReleaseTag '1.2.3' } 'development identities cannot enter the production update feed'
    Reject { & $FeedScript -PackagePath $packageFile -RepositoryUrl $repository -ReleaseTag '1.2.4' } 'a release tag cannot advertise a package built for a different version'
    Reject { & $FeedScript -PackagePath $packageFile -RepositoryUrl ($repository + '?query=wrong') -ReleaseTag '1.2.3' } 'repository queries cannot hide the release path in a malformed download URI'
    Check ((Get-FileHash -LiteralPath $feedFile).Hash -ceq $before) 'rejected feed inputs preserve the last generated subscription'
}
