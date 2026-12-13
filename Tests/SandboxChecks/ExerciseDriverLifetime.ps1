param(
    [Parameter(Mandatory)][string] $ApplicationDirectory,
    [Parameter(Mandatory)][string] $Fixture,
    [Parameter(Mandatory)][string] $Results
)
$ErrorActionPreference = 'Stop'
if ((Get-ItemPropertyValue 'HKLM:\SYSTEM\CurrentControlSet\Control' -Name ContainerType) -ne 4) {
    throw 'The real driver lifetime checks must run inside Windows Sandbox.'
}
$ApplicationDirectory = (Resolve-Path -LiteralPath $ApplicationDirectory).Path
$Fixture = (Resolve-Path -LiteralPath $Fixture).Path
if (Test-Path -LiteralPath $Results) { throw 'Use a new result directory.' }
New-Item -ItemType Directory -Path $Results | Out-Null
$Results = (Resolve-Path -LiteralPath $Results).Path
$privateName = 'NppRoutingFilter'
$legacyName = 'netfilter2'
$legacyImage = Join-Path ([Environment]::SystemDirectory) 'drivers\netfilter2.sys'
$report = [Collections.Generic.List[string]]::new()

function Test-ServicePresent([string] $Name) {
    & sc.exe query $Name *> $null
    if ($LASTEXITCODE -eq 1060) { return $false }
    if ($LASTEXITCODE) { throw "sc query $Name failed: $LASTEXITCODE" }
    return $true
}
function Wait-Until([scriptblock] $Condition, [string] $Message) {
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    while (-not (& $Condition)) {
        if ([DateTime]::UtcNow -ge $deadline) { throw $Message }
        Start-Sleep -Milliseconds 100
    }
}
function Read-LegacyState {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$legacyName"
    $config = if (Test-Path -LiteralPath $key) { Get-ItemProperty -LiteralPath $key }
    $hash = if (Test-Path -LiteralPath $legacyImage) { (Get-FileHash -LiteralPath $legacyImage).Hash }
    return "$($config.Type)|$($config.Start)|$($config.ImagePath)|$($config.DisplayName)|$hash"
}
function Test-ForcedExit([string] $Mode, [string] $Label = $Mode) {
    $ready = Join-Path $Results "$Label.ready"
    $owner = Start-Process -FilePath $Fixture -ArgumentList "$Mode `"$ApplicationDirectory`" `"$ready`"" -WindowStyle Hidden -PassThru
    try {
        Wait-Until {
            if ($owner.HasExited) {
                $detail = Get-Content -LiteralPath "$ready.error" -Raw -ErrorAction SilentlyContinue
                throw "Driver owner exited before startup completed: $detail"
            }
            Test-Path -LiteralPath $ready
        } 'Driver startup timed out.'
        if ([int](Get-Content -LiteralPath $ready) -ne $owner.Id) { throw 'Unexpected owner process.' }
        if (-not (Test-ServicePresent $privateName)) { throw 'The private driver never appeared.' }
        if ($Mode -eq 'driver-session') {
            $trace = "NPP.Process.$($owner.Id)." + $owner.StartTime.ToFileTimeUtc().ToString('x16')
            & logman.exe query $trace -ets *> $null
            if ($LASTEXITCODE -ne 0) { throw 'The process event session never appeared.' }
        }
    }
    finally {
        if (-not $owner.HasExited) { Stop-Process -Id $owner.Id -Force }
        $owner.WaitForExit()
        $owner.Dispose()
    }
    Wait-Until { -not (Test-ServicePresent $privateName) } "Private driver survived $Mode."
    if ($Mode -eq 'driver-session') {
        & logman.exe query $trace -ets *> $null
        if ($LASTEXITCODE -eq 0) { throw 'The process event session survived its owner.' }
        $report.Add('force-termination released the process event session')
    }
    if (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\$privateName") { throw 'Private driver registry key survived.' }
    $report.Add("$Label force-termination released the private driver")
}

if (Test-ServicePresent $privateName) { throw 'An unrelated or active private driver is already registered.' }
$createdLegacy = $false
try {
    if (-not (Test-ServicePresent $legacyName)) {
        & sc.exe create $legacyName type= kernel start= demand binPath= '\??\C:\NppTestOnly\external.sys' DisplayName= 'NPP test external driver' | Out-Null
        if ($LASTEXITCODE) { throw 'Could not create legacy ownership fixture.' }
        $createdLegacy = $true
    }
    $before = Read-LegacyState
    Test-ForcedExit 'driver-before-attach'
    Test-ForcedExit 'driver-session'
    # Simulate loss of the guardian itself after it created the driver but before the
    # client attached. The next guardian must recover only this installation's driver.
    $nonce = [Guid]::NewGuid().ToString('N')
    $pipe = [IO.Pipes.NamedPipeServerStream]::new("NPP.DriverHost.$nonce", [IO.Pipes.PipeDirection]::InOut,
        1, [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous)
    $guard = Start-Process -FilePath (Join-Path $ApplicationDirectory 'NPP.DriverHost.exe') -ArgumentList "$PID $nonce" -WindowStyle Hidden -PassThru
    try {
        if (-not $pipe.WaitForConnectionAsync().Wait(30000)) { throw 'Guard did not connect.' }
        $reader = [IO.BinaryReader]::new($pipe)
        if ($reader.ReadInt32() -ne 0) { throw 'Guard did not acquire the private driver.' }
        Stop-Process -Id $guard.Id -Force
        $guard.WaitForExit()
    }
    finally {
        $pipe.Dispose()
        $guard.Dispose()
    }
    Test-ForcedExit 'driver-before-attach' 'recovered-orphan'
    if ((Read-LegacyState) -ne $before) { throw 'Routing changed a pre-existing driver or its system file.' }
    $report.Add('existing netfilter2 registration and image stayed intact')
}
finally {
    if ($createdLegacy) {
        $config = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$legacyName" -ErrorAction SilentlyContinue
        if ($config.DisplayName -eq 'NPP test external driver' -and $config.ImagePath -eq '\??\C:\NppTestOnly\external.sys') {
            & sc.exe delete $legacyName | Out-Null
        }
    }
    $report | Set-Content -LiteralPath (Join-Path $Results 'driver-lifetime.log')
}
