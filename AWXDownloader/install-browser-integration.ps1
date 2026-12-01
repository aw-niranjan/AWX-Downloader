# Connects Chrome and Edge to the copy of AWX Downloader in dist\app, for the current Windows user.
# This is the same thing as Settings > Behaviour > Browser extension > Connect inside the app.
# Undo with:  .\install-browser-integration.ps1 -Uninstall

param(
    [string]$AppDir = (Join-Path $PSScriptRoot 'dist\app'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$app = Join-Path $AppDir 'AWXDownloader.exe'
if (-not (Test-Path $app)) { throw "AWXDownloader.exe was not found in $AppDir. Run .\build.ps1 first." }

$action = if ($Uninstall) { '--unregister-browsers' } else { '--register-browsers' }
$process = Start-Process $app -ArgumentList $action -Wait -PassThru
if ($process.ExitCode -ne 0) { throw 'AWX Downloader could not change the browser connection.' }

if ($Uninstall) {
    Write-Host 'Browser connection removed. You can also remove the extension from the browser.'
} else {
    Write-Host 'Chrome and Edge are connected to this copy of AWX Downloader.'
    Write-Host 'Now load the extension:'
    Write-Host '  1. Open chrome://extensions (or edge://extensions) and turn on Developer mode.'
    Write-Host "  2. Choose 'Load unpacked' and pick:  $(Join-Path $AppDir 'extension')"
    Write-Host '  3. Restart the browser if it was already open.'
}
