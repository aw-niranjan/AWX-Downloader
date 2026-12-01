# Builds AWX Downloader and its browser helper into dist\app, side by side.
# Usage:  .\build.ps1            (add -SkipTests to leave the test run out)

param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'dist\app'

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'tests\AWXDownloader.Tests') --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was published.' }
}

# A copy left running (it may be in the notification area) would lock the files being replaced.
$running = Join-Path $out 'AWXDownloader.exe'
if ((Test-Path $running) -and (Get-Process AWXDownloader -ErrorAction SilentlyContinue)) {
    Write-Host 'Closing the running AWX Downloader so it can be replaced...'
    Start-Process $running -ArgumentList '--exit' -Wait
    for ($i = 0; $i -lt 40 -and (Get-Process AWXDownloader -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    if (Get-Process AWXDownloader -ErrorAction SilentlyContinue) { throw 'AWX Downloader is still running. Exit it from its tray icon and run this again.' }
}

dotnet publish (Join-Path $root 'src\AWXDownloader.App') -c Release -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }

dotnet publish (Join-Path $root 'src\AWXDownloader.NativeHost') -c Release -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Publishing the browser helper failed.' }

Write-Host ""
Write-Host "Built: $out\AWXDownloader.exe"
Write-Host "Next:  .\install-browser-integration.ps1   (only needed for the browser extension)"
