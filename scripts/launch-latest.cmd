@echo off
setlocal DisableDelayedExpansion
set "NPP_DIST_ROOT=%~dp0"
set "NPP_LAUNCH_MODE=%~1"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -Command ^
 "$ErrorActionPreference = 'Stop';" ^
 "$folderPattern = '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?\+(?<number>[1-9][0-9]*)$';" ^
 "$candidates = foreach ($folder in (Get-ChildItem -LiteralPath $env:NPP_DIST_ROOT -Directory -Attributes !ReparsePoint)) {" ^
 "  if ($folder.Name -notmatch $folderPattern) { continue };" ^
 "  $number = [bigint]$Matches.number;" ^
 "  $exe = Get-Item -LiteralPath (Join-Path $folder.FullName 'NPP\NPP.exe') -ErrorAction SilentlyContinue;" ^
 "  if ($null -eq $exe -or $exe.PSIsContainer -or $exe.Length -eq 0) { continue };" ^
 "  if ($exe.VersionInfo.ProductVersion -and $exe.VersionInfo.ProductVersion -ne $folder.Name) { continue };" ^
 "  [pscustomobject]@{" ^
 "    Number = $number;" ^
 "    Exe = $exe; Root = $folder.FullName; Date = $folder.LastWriteTimeUtc" ^
 "  };" ^
 "};" ^
 "$appFiles = 'NPP\NPP.dll','NPP\NPP.Routing.dll','NPP\NPP.Nodes.dll','NPP\NPP.pri','NPP\NPP.deps.json','NPP\NPP.runtimeconfig.json','NPP\hostfxr.dll';" ^
 "foreach ($build in ($candidates | Sort-Object -Property Number,Date -Descending)) {" ^
 "  $missing = $appFiles | Where-Object {" ^
 "    $file = Get-Item -LiteralPath (Join-Path $build.Root $_) -ErrorAction SilentlyContinue;" ^
 "    $null -eq $file -or $file.PSIsContainer -or $file.Length -eq 0" ^
 "  } | Select-Object -First 1;" ^
 "  if ($missing) { continue };" ^
 "  $package = Get-Item -LiteralPath (Join-Path $build.Root 'NPP-x64.msi') -ErrorAction SilentlyContinue;" ^
 "  if (-not $package -or $package.PSIsContainer -or $package.Length -le 0 -or -not (Test-Path -LiteralPath (Join-Path $build.Root '.portable') -PathType Leaf)) { continue };" ^
 "  if ($env:NPP_LAUNCH_MODE -eq '/check') { Write-Output $build.Exe.FullName } else { Start-Process -FilePath $build.Exe.FullName -WorkingDirectory $build.Exe.DirectoryName };" ^
 "  return;" ^
 "}; throw 'No complete NPP build was found in this directory.'"
if errorlevel 1 (
  if /i not "%~1"=="/check" pause
  exit /b 1
)
exit /b 0
