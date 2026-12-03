function Enter-NppBuildLock {
    param ([Parameter(Mandatory = $true)][string] $RepositoryRoot)

    $normalizedRoot = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/').ToUpperInvariant()
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($normalizedRoot))
    }
    finally {
        $sha256.Dispose()
    }

    $mutexName = 'Global\NPP.Build.' + [BitConverter]::ToString($hash).Replace('-', '')
    $mutex = [System.Threading.Mutex]::new($false, $mutexName)
    try {
        $acquired = $mutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        # WaitOne transfers ownership when the previous owner exited without releasing it.
        $acquired = $true
    }
    catch {
        $mutex.Dispose()
        throw
    }

    if (-not $acquired) {
        $mutex.Dispose()
        throw 'Another NPP build or clean is already running in this repository.'
    }
    return $mutex
}

function Exit-NppBuildLock {
    param ([System.Threading.Mutex] $Lease)

    if ($null -ne $Lease) {
        try {
            $Lease.ReleaseMutex()
        }
        finally {
            $Lease.Dispose()
        }
    }
}
