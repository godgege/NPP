@echo off
setlocal DisableDelayedExpansion
set "NPP_DIST_ROOT=%~dp0"
set "NPP_LAUNCH_MODE=%~1"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -Command ^
 "$ErrorActionPreference = 'Stop';" ^
 "$buildSuffix = '(?<number>[1-9][0-9]*)(?:\.(?<attempt>[1-9][0-9]*))?$';" ^
 "$productPattern = '^(?<release>.+)(?:[+.]build\.|\+)' + $buildSuffix; $folderPattern = '^(?<release>.+)\+' + $buildSuffix;" ^
 "$candidates = foreach ($folder in (Get-ChildItem -LiteralPath $env:NPP_DIST_ROOT -Directory -Attributes !ReparsePoint)) {" ^
 "  $exe = Get-Item -LiteralPath (Join-Path $folder.FullName 'NPP\NPP.exe') -ErrorAction SilentlyContinue;" ^
 "  if ($null -eq $exe -or $exe.PSIsContainer -or $exe.Length -eq 0) { continue };" ^
 "  if ($exe.VersionInfo.ProductVersion -notmatch $productPattern -and $folder.Name -notmatch $folderPattern) { continue };" ^
 "  [pscustomobject]@{" ^
 "    Number = [bigint]$Matches.number; Attempt = [bigint]('0' + $Matches.attempt); Release = $Matches.release;" ^
 "    Exe = $exe; Root = $folder.FullName; Date = $folder.LastWriteTimeUtc" ^
 "  };" ^
 "};" ^
 "$appFiles = 'NPP\NPP.dll','NPP\NPP.Routing.dll','NPP\NPP.Nodes.dll','NPP\NPP.pri','NPP\NPP.deps.json','NPP\NPP.runtimeconfig.json','NPP\hostfxr.dll';" ^
 "foreach ($build in ($candidates | Sort-Object -Property Number,Attempt,Date -Descending)) {" ^
 "  $manifest = Get-ChildItem -LiteralPath $build.Root -Filter 'assets.*.json' -File -ErrorAction SilentlyContinue | Where-Object Length -gt 0 | Select-Object -First 1;" ^
 "  if (-not $manifest) { continue };" ^
 "  $missing = $appFiles | Where-Object {" ^
 "    $file = Get-Item -LiteralPath (Join-Path $build.Root $_) -ErrorAction SilentlyContinue;" ^
 "    $null -eq $file -or $file.PSIsContainer -or $file.Length -eq 0" ^
 "  } | Select-Object -First 1;" ^
 "  if ($missing) { continue };" ^
 "  $hasPackages = $false;" ^
 "  foreach ($release in (@($build.Release, ($build.Release -split '\+', 2)[0]) | Select-Object -Unique)) {" ^
 "    $msi = Get-Item -LiteralPath (Join-Path $build.Root ('NPP-' + $release + '.msi')) -ErrorAction SilentlyContinue;" ^
 "    $zip = Get-Item -LiteralPath (Join-Path $build.Root ('NPP-' + $release + '-Portable.zip')) -ErrorAction SilentlyContinue;" ^
 "    if ($msi -and $zip -and -not $msi.PSIsContainer -and -not $zip.PSIsContainer -and $msi.Length -gt 0 -and $zip.Length -gt 0) { $hasPackages = $true; break };" ^
 "  };" ^
 "  if (-not $hasPackages) { continue };" ^
 "  if ($env:NPP_LAUNCH_MODE -eq '/check') { Write-Output $build.Exe.FullName } else { Start-Process -FilePath $build.Exe.FullName -WorkingDirectory $build.Exe.DirectoryName };" ^
 "  return;" ^
 "}; throw 'No complete NPP build was found in this directory.'"
if errorlevel 1 (
  if /i not "%~1"=="/check" pause
  exit /b 1
)
exit /b 0
