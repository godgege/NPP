$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$repositoryRoot = Join-Path $sourceRoot ('Tests\results\BuildChecks ' + [guid]::NewGuid().ToString('N'))
$repositoryPrefix = $repositoryRoot + [IO.Path]::DirectorySeparatorChar
$passed = 0

function Check {
    param ([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
    $script:passed++
    Write-Host "PASS: $Message"
}

function Reject {
    param ([scriptblock] $Action, [string] $Message)
    try { & $Action | Out-Null }
    catch { Check $true $Message; return }
    throw $Message
}

$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $sourceRoot 'scripts\build.ps1'), [ref] $tokens, [ref] $errors)
if ($errors.Count -gt 0) { throw ($errors | Out-String) }
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $statement.Name -in @('Get-RepositoryChildPath', 'Assert-NoRepositoryReparsePoint',
            'Get-RepositoryVersion', 'Get-DefaultVersion', 'Get-VersionInfo', 'New-BuildInfo',
            'New-BuildOutputDirectory', 'Publish-LatestLauncher')) {
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}

[IO.Directory]::CreateDirectory((Join-Path $repositoryRoot 'scripts')) | Out-Null
foreach ($script in @('build-lock.ps1', 'build.ps1', 'clean.ps1', 'launch-latest.cmd')) {
    Copy-Item -LiteralPath (Join-Path $sourceRoot "scripts\$script") -Destination (Join-Path $repositoryRoot "scripts\$script")
}
. (Join-Path $repositoryRoot 'scripts\build-lock.ps1')
$launcherSource = Join-Path $repositoryRoot 'scripts\launch-latest.cmd'
$legacyCounterPath = Join-Path $repositoryRoot 'dist\.build-number'
$fixtureClean = Join-Path $repositoryRoot 'scripts\clean.ps1'
$fixtureProject = 'NPP\NPP.csproj'
$fixtureVersionPath = Join-Path $repositoryRoot $fixtureProject
$fixtureVersionXml = @'
<Project>
  <PropertyGroup><Version>1.1.10+29</Version></PropertyGroup>
  <PropertyGroup Condition="'$(NppVersionOverride)' != ''"><Version>$(NppVersionOverride)</Version></PropertyGroup>
</Project>
'@
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($fixtureVersionPath)) | Out-Null
[IO.File]::WriteAllText($fixtureVersionPath, $fixtureVersionXml)
$environmentNames = @(
    'GITHUB_ACTIONS', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_REF_TYPE', 'GITHUB_REF_NAME',
    'NPP_BUILD_CHECKS_LAUNCHER', 'NPP_BUILD_CHECKS_SHORTCUT_OUTPUT'
)
$originalEnvironment = @{}
foreach ($name in $environmentNames) {
    $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
try {
    Check ((Get-DefaultVersion) -eq '1.1.10+29') 'the default version comes from the main NPP.csproj'
    $first = New-BuildInfo -Version (Get-DefaultVersion)
    Check ($first.Number -eq '29' -and $first.InformationalVersion -eq '1.1.10+29' -and
        $first.FileVersion -eq '1.1.10.29' -and $first.PackageVersion -eq '1.1.10') `
        'a fresh checkout gets the configured build number in the EXE version and a three-part package version'
    Check (-not (Test-Path -LiteralPath $legacyCounterPath)) 'reading the configured version creates no local counter'

    $secondCheckout = Join-Path $repositoryRoot 'Second checkout'
    $secondProjectPath = Join-Path $secondCheckout $fixtureProject
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($secondProjectPath)) | Out-Null
    Copy-Item -LiteralPath $fixtureVersionPath -Destination $secondProjectPath
    $secondCheckoutBuild = & {
        param ([string] $CheckoutRoot)
        $repositoryRoot = $CheckoutRoot
        $repositoryPrefix = $CheckoutRoot + [IO.Path]::DirectorySeparatorChar
        New-BuildInfo -Version (Get-DefaultVersion)
    } $secondCheckout
    Check ($secondCheckoutBuild.InformationalVersion -eq $first.InformationalVersion -and
        $secondCheckoutBuild.FileVersion -eq $first.FileVersion) 'a second checkout gets the same version'

    $firstOutput = New-BuildOutputDirectory -BuildVersion $first.InformationalVersion
    $firstExecutable = Join-Path $firstOutput 'NPP\NPP.exe'
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($firstExecutable)) | Out-Null
    [IO.File]::WriteAllText($firstExecutable, 'running old build')
    $portableZip = Join-Path $repositoryRoot 'NPP-portable-test.zip'
    & (Join-Path $sourceRoot 'scripts\pack-portable.ps1') -PublishDirectory (Split-Path $firstExecutable) -OutputPath $portableZip
    $portable = [IO.Compression.ZipFile]::OpenRead($portableZip)
    try {
        Check ($null -ne $portable.GetEntry('.portable') -and $null -ne $portable.GetEntry('NPP.cmd') -and
            $null -ne $portable.GetEntry('current/NPP.exe') -and $null -eq $portable.GetEntry('Update.exe')) 'the portable ZIP keeps its isolated data layout without an external updater'
    } finally { $portable.Dispose() }
    Check ($firstOutput -eq (Join-Path $repositoryRoot 'dist\1.1.10+29')) 'the output directory uses the configured informational version'
    $buildLease = Enter-NppBuildLock -RepositoryRoot $repositoryRoot
    try {
        $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        foreach ($operation in @('build', 'clean')) {
            $operationScript = Join-Path $repositoryRoot "scripts\$operation.ps1"
            $operationErrorPath = Join-Path $repositoryRoot "$operation-error.txt"
            $process = Start-Process -FilePath $windowsPowerShell `
                -ArgumentList @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "`"$operationScript`"") `
                -RedirectStandardError $operationErrorPath -WindowStyle Hidden -Wait -PassThru
            $operationError = Get-Content -LiteralPath $operationErrorPath -Raw
            Check ($process.ExitCode -ne 0 -and $operationError -match 'Another NPP build or clean is already running' -and
                (Test-Path -LiteralPath $firstExecutable)) "$operation in a separate PowerShell process respects the active build lock"
        }
    }
    finally { Exit-NppBuildLock -Lease $buildLease }

    Check ((New-BuildInfo -Version '1.1.10').Number -eq '29') 'rebuilding the same release does not advance the configured number'
    $second = New-BuildInfo -Version '1.1.10+30'
    Check ($second.Number -eq '30' -and $second.FileVersion -eq '1.1.10.30') 'a numeric version suffix overrides the configured number'
    $occupiedExecutable = [IO.File]::Open($firstExecutable, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $secondOutput = New-BuildOutputDirectory -BuildVersion $second.InformationalVersion
        Check ($secondOutput -ne $firstOutput -and [IO.File]::ReadAllText($firstExecutable) -eq 'running old build') `
            'a new build can be created while an old build executable is occupied'
        Reject { New-BuildOutputDirectory -BuildVersion $first.InformationalVersion } 'an existing build directory is never overwritten'
    }
    finally { $occupiedExecutable.Dispose() }

    Reject { New-BuildInfo -Version '1.2.0+vendor.build.8' } 'the version suffix only accepts an integer build number'
    Reject { New-BuildOutputDirectory -BuildVersion '1.2.0+42.2' } 'a retry suffix cannot become a build output directory'

    $override = New-BuildInfo -Version '1.2.0-beta.3+16' -RequestedNumber '42'
    Check ($override.Number -eq '42' -and $override.InformationalVersion -eq '1.2.0-beta.3+42' -and
        $override.FileVersion -eq '1.2.0.42' -and $override.PackageVersion -eq '1.2.0-beta.3') `
        'an integer build number overrides the suffix while preserving the prerelease'

    [Environment]::SetEnvironmentVariable('GITHUB_ACTIONS', 'true')
    [Environment]::SetEnvironmentVariable('GITHUB_RUN_ID', '54321')
    [Environment]::SetEnvironmentVariable('GITHUB_RUN_ATTEMPT', '2')
    [Environment]::SetEnvironmentVariable('GITHUB_REF_TYPE', 'branch')
    [Environment]::SetEnvironmentVariable('GITHUB_REF_NAME', 'main')
    Check ((New-BuildInfo -Version (Get-DefaultVersion)).InformationalVersion -eq '1.1.10+29') `
        'CI uses the same configured version across run identifiers and retries'
    [Environment]::SetEnvironmentVariable('GITHUB_REF_TYPE', 'tag')
    [Environment]::SetEnvironmentVariable('GITHUB_REF_NAME', 'v1.2.0-beta.3')
    $tagBuild = New-BuildInfo -Version (Get-DefaultVersion)
    Check ($tagBuild.InformationalVersion -eq '1.2.0-beta.3+29' -and $tagBuild.PackageVersion -eq '1.2.0-beta.3') `
        'a release tag can override the package version and inherit the configured build number'
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $null) }

    $launcherFixtureRoot = Join-Path $repositoryRoot 'dist'
    $launcherFixture = Join-Path $launcherFixtureRoot '启动最新版.cmd'
    [IO.File]::WriteAllText($launcherFixture, 'stale launcher')
    $publishedLauncher = Publish-LatestLauncher
    Check ($publishedLauncher -eq $launcherFixture -and
        (Get-FileHash -LiteralPath $launcherFixture).Hash -eq (Get-FileHash -LiteralPath $launcherSource).Hash) 'packaging refreshes the fixed launcher from its source'
    $shortcutPath = Join-Path $repositoryRoot 'Launch latest.lnk'
    $shortcutOutput = Join-Path $repositoryRoot 'shortcut-selection.txt'
    [Environment]::SetEnvironmentVariable('NPP_BUILD_CHECKS_LAUNCHER', $launcherFixture)
    [Environment]::SetEnvironmentVariable('NPP_BUILD_CHECKS_SHORTCUT_OUTPUT', $shortcutOutput)
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
    # Resolve the localized batch file inside cmd, avoiding Shell Link target
    # validation on localized document paths on hosted runners.
    $shortcut.TargetPath = $env:ComSpec
    $shortcut.WorkingDirectory = $repositoryRoot
    $shortcut.Arguments = '/d /c call "%NPP_BUILD_CHECKS_LAUNCHER%" /check > "%NPP_BUILD_CHECKS_SHORTCUT_OUTPUT%" 2>&1'
    $shortcut.Save()
    $savedShortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
    function Check-ShortcutBuild([string] $Number) {
        if ($originalEnvironment['GITHUB_ACTIONS'] -eq 'true') {
            # Hosted runners have no interactive Explorer session.
            $launchOptions = @{
                FilePath = $savedShortcut.TargetPath
                ArgumentList = $savedShortcut.Arguments
                WorkingDirectory = $savedShortcut.WorkingDirectory
            }
            $process = Start-Process @launchOptions -WindowStyle Hidden -Wait -PassThru
        }
        else {
            $process = Start-Process -FilePath $shortcutPath -WindowStyle Hidden -Wait -PassThru
        }
        $selection = Get-Content -LiteralPath $shortcutOutput -Encoding Oem -Raw
        if ($process.ExitCode -ne 0) { throw $selection }
        Check ($selection.Trim().EndsWith("\1.1.14+$Number\NPP\NPP.exe")) "the same Windows shortcut selects build $Number"
    }
    function Get-LauncherSelection {
        $launcherOutput = @(& $env:ComSpec /d /c "call `"$launcherFixture`" /check" 2>&1)
        if ($LASTEXITCODE -ne 0) { throw ($launcherOutput -join [Environment]::NewLine) }
        return ($launcherOutput -join [Environment]::NewLine).Trim()
    }
    function New-LauncherFixture {
        param ([string] $Number, [switch] $IncompletePackage, [switch] $IncompleteProgram)
        $buildRoot = Join-Path $launcherFixtureRoot "1.1.14+$Number"
        $programRoot = Join-Path $buildRoot 'NPP'
        [IO.Directory]::CreateDirectory($programRoot) | Out-Null
        foreach ($file in @('NPP.exe','NPP.dll','NPP.Routing.dll','NPP.Nodes.dll','NPP.pri','NPP.deps.json','NPP.runtimeconfig.json','hostfxr.dll')) {
            if ($IncompleteProgram -and $file -eq 'NPP.Nodes.dll') { continue }
            [IO.File]::WriteAllText((Join-Path $programRoot $file), 'fixture')
        }
        if (-not $IncompletePackage) {
            [IO.File]::WriteAllText((Join-Path $buildRoot 'NPP-x64.msi'), 'fixture')
            [IO.File]::WriteAllText((Join-Path $buildRoot '.portable'), '')
        }
        return (Join-Path $programRoot 'NPP.exe')
    }
    Reject { Get-LauncherSelection } 'the launcher reports when there are no complete builds without starting a process'
    $tenthBuild = New-LauncherFixture '10'
    [void](New-LauncherFixture '9')
    [void](New-LauncherFixture '11' -IncompletePackage)
    Check ((Get-LauncherSelection) -eq $tenthBuild) 'the launcher sorts build numbers numerically and skips unfinished packages'
    Check-ShortcutBuild '10'
    $launcherHash = (Get-FileHash -LiteralPath $launcherFixture).Hash
    $eleventhBuild = New-LauncherFixture '11'
    Check ((Get-LauncherSelection) -eq $eleventhBuild -and (Get-FileHash -LiteralPath $launcherFixture).Hash -eq $launcherHash) `
        'the same launcher discovers a newly completed build without rewriting its target'
    Check-ShortcutBuild '11'
    [void](New-LauncherFixture '12' -IncompleteProgram)
    Check ((Get-LauncherSelection) -eq $eleventhBuild) 'the launcher skips a newer directory with missing application files'
    [void](New-LauncherFixture '20.1')
    [void](New-LauncherFixture '20.2')
    Check ((Get-LauncherSelection) -eq $eleventhBuild) 'the launcher skips legacy retry folders'
    [void](New-LauncherFixture '99999999999999999999')
    $largeBuild = New-LauncherFixture '100000000000000000000'
    Check ((Get-LauncherSelection) -eq $largeBuild) 'legacy integer build numbers exceeding Int64 still sort numerically'

    $fixtureOutput = Join-Path $repositoryRoot 'dist\1.1.10\NPP'
    [IO.Directory]::CreateDirectory($fixtureOutput) | Out-Null
    [IO.File]::WriteAllText((Join-Path $fixtureOutput 'marker.txt'), 'generated output')
    $msiProject = Join-Path $repositoryRoot 'scripts\msi'
    $msiBin = Join-Path $msiProject 'bin'
    $msiObj = Join-Path $msiProject 'obj'
    [IO.Directory]::CreateDirectory($msiBin) | Out-Null
    [IO.Directory]::CreateDirectory($msiObj) | Out-Null
    $msiSource = Join-Path $msiProject 'UninstallCleanup.cpp'
    [IO.File]::WriteAllText($msiSource, 'source')
    $userSettings = Join-Path $msiProject 'UninstallCleanup.vcxproj.user'
    [IO.File]::WriteAllText($userSettings, 'local settings')
    [IO.File]::WriteAllText($legacyCounterPath, 'obsolete counter contents')
    Check ((New-BuildInfo -Version '1.1.10').Number -eq '29') 'an obsolete local counter does not affect the build number'
    & $fixtureClean -WhatIf
    Check (Test-Path -LiteralPath $fixtureOutput) 'clean preview leaves build output intact'
    Check ((Test-Path -LiteralPath $msiBin) -and (Test-Path -LiteralPath $msiObj)) 'clean preview preserves MSI build output'
    & $fixtureClean
    Check (-not (Test-Path -LiteralPath $msiBin) -and -not (Test-Path -LiteralPath $msiObj) -and
        [IO.File]::ReadAllText($msiSource) -eq 'source') 'clean removes MSI bin and obj while preserving its source'
    Check ([IO.File]::ReadAllText($userSettings) -eq 'local settings') 'clean preserves local Visual Studio project settings'
    Check (-not (Test-Path -LiteralPath $launcherFixtureRoot) -and
        [IO.File]::ReadAllText($fixtureVersionPath) -eq $fixtureVersionXml) 'clean removes all build output while preserving the tracked version'
    $afterClean = New-BuildInfo -Version '1.2.0'
    Check ($afterClean.InformationalVersion -eq '1.2.0+29' -and $afterClean.FileVersion -eq '1.2.0.29') `
        'a different release still inherits the configured build number after clean'
    [void](New-BuildOutputDirectory -BuildVersion $afterClean.InformationalVersion)
    Check ((Publish-LatestLauncher) -eq $launcherFixture -and (Test-Path -LiteralPath $launcherFixture -PathType Leaf) -and
        -not (Test-Path -LiteralPath $legacyCounterPath)) 'packaging restores the shortcut target without a local counter'

    Check ((New-BuildInfo -Version '1.1.10+65535').FileVersion -eq '1.1.10.65535') `
        'the largest supported Windows build number is accepted for the EXE version'
    foreach ($invalidNumber in @('0', '-1', '01', '42.2', '65536', '100000000000000000000', '../outside', '1;command')) {
        Reject { New-BuildInfo -Version '1.1.10' -RequestedNumber $invalidNumber } "invalid build identity is rejected: $invalidNumber"
    }
    Reject { New-BuildInfo -Version '1.1.10+42.2' } 'a version cannot specify a retry suffix'
    Reject { Get-VersionInfo -Value '..\outside' } 'invalid release versions cannot become output paths'
    [IO.File]::WriteAllText($fixtureVersionPath, $fixtureVersionXml.Replace('1.1.10+29', '1.1.10'))
    Reject { New-BuildInfo -Version '1.1.10' } 'a version without a configured build number cannot silently restart numbering'
    Write-Host "$passed build checks passed. Results: $repositoryRoot"
}
finally {
    foreach ($name in $environmentNames) {
        [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name])
    }
}
