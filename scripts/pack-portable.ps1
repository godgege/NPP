param(
    [Parameter(Mandatory)][string] $PublishDirectory,
    [Parameter(Mandatory)][string] $OutputPath
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$source = (Get-Item -LiteralPath $PublishDirectory).FullName
$target = [IO.Path]::GetFullPath($OutputPath)
if ($target.StartsWith($source.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The portable ZIP must be outside the application directory.'
}
$tmp = "$target.$([guid]::NewGuid().ToString('N')).tmp"
try {
    $zip = [IO.Compression.ZipFile]::Open($tmp, 'Create')
    try {
        [void]$zip.CreateEntry('.portable')
        $launcher = [IO.StreamWriter]::new($zip.CreateEntry('NPP.cmd').Open(), [Text.Encoding]::ASCII)
        try { $launcher.WriteLine('@start "" "%~dp0current\NPP.exe" %*') } finally { $launcher.Dispose() }
        foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File -Force) {
            $relative = $file.FullName.Substring($source.Length + 1).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, "current/$relative", 'Optimal')
        }
    } finally { $zip.Dispose() }
    [IO.File]::Move($tmp, $target)
} finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
