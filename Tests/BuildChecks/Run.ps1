$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$repositoryRoot = Join-Path $sourceRoot ('Tests\results\BuildChecks-' + [guid]::NewGuid().ToString('N'))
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

foreach ($scriptName in @('build.ps1', 'update-portable.ps1')) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $sourceRoot "scripts\$scriptName"), [ref] $tokens, [ref] $errors)
    if ($errors.Count -gt 0) { throw ($errors | Out-String) }
    foreach ($statement in $ast.EndBlock.Statements) {
        if ($statement -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $statement.Name -in @('Get-RepositoryChildPath', 'Assert-NoRepositoryReparsePoint',
                'Get-VersionInfo', 'New-BuildInfo', 'Get-ReleaseVersion')) {
            . ([scriptblock]::Create($statement.Extent.Text))
        }
    }
}

[IO.Directory]::CreateDirectory((Join-Path $repositoryRoot 'scripts')) | Out-Null
Copy-Item -LiteralPath (Join-Path $sourceRoot 'scripts\clean.ps1') -Destination (Join-Path $repositoryRoot 'scripts\clean.ps1')
$counterPath = Join-Path $repositoryRoot 'dist\.build-number'
$fixtureClean = Join-Path $repositoryRoot 'scripts\clean.ps1'
$environmentNames = @('GITHUB_ACTIONS', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT')
$originalEnvironment = @{}
foreach ($name in $environmentNames) {
    $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
$leases = [Collections.Generic.List[IDisposable]]::new()
try {
    $first = New-BuildInfo -Version '1.1.10'
    $leases.Add($first.Lease)
    Check ($first.Number -eq '1' -and $first.InformationalVersion -eq '1.1.10+build.1') 'the first local build receives a separate build number'
    Reject { New-BuildInfo -Version '1.1.10' } 'a concurrent build cannot overwrite the active build output'
    Reject { & $fixtureClean } 'clean cannot remove files from an active build'
    $first.Lease.Dispose()

    $second = New-BuildInfo -Version '1.1.10'
    $leases.Add($second.Lease)
    Check ($second.Number -eq '2') 'a later build advances the counter even if the previous attempt did not finish'
    $second.Lease.Dispose()

    $explicit = New-BuildInfo -Version '1.2.0+vendor.build.8' -RequestedNumber '99'
    $leases.Add($explicit.Lease)
    Check ($explicit.InformationalVersion -eq '1.2.0+vendor.build.8.build.99') 'an explicit build number preserves caller-supplied release metadata'
    Check ((Get-ReleaseVersion $explicit.InformationalVersion) -eq '1.2.0+vendor.build.8') 'Sandbox removes only the generated build suffix'
    $explicit.Lease.Dispose()

    [Environment]::SetEnvironmentVariable('GITHUB_ACTIONS', 'true')
    [Environment]::SetEnvironmentVariable('GITHUB_RUN_ID', '54321')
    [Environment]::SetEnvironmentVariable('GITHUB_RUN_ATTEMPT', '1')
    $ci = New-BuildInfo -Version '1.1.10'
    $leases.Add($ci.Lease)
    Check ($ci.Number -eq '54321') 'CI uses its unique GitHub run identifier instead of a fresh local counter'
    $ci.Lease.Dispose()
    [Environment]::SetEnvironmentVariable('GITHUB_RUN_ATTEMPT', '2')
    $retry = New-BuildInfo -Version '1.1.10'
    $leases.Add($retry.Lease)
    Check ($retry.Number -eq '54321.2') 'a GitHub retry has a distinct build identity'
    Check ((Get-ReleaseVersion $retry.InformationalVersion) -eq '1.1.10') 'a CI retry still maps to the same release directory'
    $retry.Lease.Dispose()
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $null) }
    Check ((Get-Content -Raw -LiteralPath $counterPath) -eq '2') 'explicit and CI build identifiers do not change the local sequence'

    $fixtureOutput = Join-Path $repositoryRoot 'dist\1.1.10\NPP'
    [IO.Directory]::CreateDirectory($fixtureOutput) | Out-Null
    [IO.File]::WriteAllText((Join-Path $fixtureOutput 'marker.txt'), 'generated output')
    & $fixtureClean -WhatIf
    Check (Test-Path -LiteralPath $fixtureOutput) 'clean preview leaves build output intact'
    & $fixtureClean
    Check (-not (Test-Path -LiteralPath $fixtureOutput) -and
        (Get-Content -Raw -LiteralPath $counterPath) -eq '2') 'clean removes output while preserving the local counter'
    $afterClean = New-BuildInfo -Version '1.2.0'
    $leases.Add($afterClean.Lease)
    Check ($afterClean.Number -eq '3') 'the next build continues its sequence after clean and a release-version change'
    $afterClean.Lease.Dispose()

    Check ((Get-ReleaseVersion '1.2.0-beta.build.7+vendor') -eq '1.2.0-beta.build.7+vendor' -and
        (Get-ReleaseVersion '1.1.10') -eq '1.1.10') 'legacy versions and prerelease labels are preserved'
    foreach ($invalidNumber in @('0', '-1', '01', '1.0', '../outside', '1;command')) {
        Reject { New-BuildInfo -Version '1.1.10' -RequestedNumber $invalidNumber } "invalid build identity is rejected: $invalidNumber"
    }
    Reject { Get-VersionInfo -Value '..\outside' } 'invalid release versions cannot become output paths'
    [IO.File]::WriteAllText($counterPath, 'invalid')
    Reject { New-BuildInfo -Version '1.1.10' } 'a corrupt counter is reported instead of silently reusing build numbers'
    [IO.File]::WriteAllText($counterPath, [long]::MaxValue.ToString())
    Reject { New-BuildInfo -Version '1.1.10' } 'counter overflow is rejected without wrapping'
    Write-Host "$passed build checks passed. Results: $repositoryRoot"
}
finally {
    foreach ($lease in $leases) { $lease.Dispose() }
    foreach ($name in $environmentNames) {
        [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name])
    }
}
