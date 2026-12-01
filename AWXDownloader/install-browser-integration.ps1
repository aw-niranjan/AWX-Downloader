# Registers the AWX Downloader browser helper for Chrome and Edge, for the current Windows user only.
# It writes one small JSON file next to the app and two registry values under HKCU.
# Undo with:  .\install-browser-integration.ps1 -Uninstall

param(
    [string]$AppDir = (Join-Path $PSScriptRoot 'dist\app'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$hostName = 'com.analyticaworks.awxdownloader'
$registryKeys = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName"
)

if ($Uninstall) {
    foreach ($key in $registryKeys) {
        if (Test-Path $key) { Remove-Item $key -Confirm:$false; Write-Host "Removed $key" }
    }
    $manifest = Join-Path $AppDir "$hostName.json"
    if (Test-Path $manifest) { Remove-Item $manifest -Confirm:$false; Write-Host "Removed $manifest" }
    Write-Host 'Browser integration removed. You can also remove the extension from the browser.'
    return
}

$helper = Join-Path $AppDir 'AWXDownloader.NativeHost.exe'
if (-not (Test-Path $helper)) { throw "AWXDownloader.NativeHost.exe was not found in $AppDir. Run .\build.ps1 first." }

# The extension's ID is derived from the public key in its manifest, the same way the browser does it.
$extensionManifest = Get-Content (Join-Path $PSScriptRoot 'extension\manifest.json') -Raw | ConvertFrom-Json
$keyBytes = [Convert]::FromBase64String($extensionManifest.key)
$hash = [System.Security.Cryptography.SHA256]::Create().ComputeHash($keyBytes)
$extensionId = -join ($hash[0..15] | ForEach-Object { [char](97 + ($_ -shr 4)); [char](97 + ($_ -band 15)) })

$manifestPath = Join-Path $AppDir "$hostName.json"
$manifest = [ordered]@{
    name            = $hostName
    description     = 'AWX Downloader browser helper'
    path            = (Resolve-Path $helper).Path
    type            = 'stdio'
    allowed_origins = @("chrome-extension://$extensionId/")
}
# Written without a byte-order mark: browsers reject a manifest that starts with one.
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))

foreach ($key in $registryKeys) {
    New-Item -Path $key -Force | Out-Null
    Set-ItemProperty -Path $key -Name '(Default)' -Value $manifestPath
    Write-Host "Registered $key"
}

Write-Host ""
Write-Host "Helper registered for extension $extensionId."
Write-Host "Now load the extension:"
Write-Host "  1. Open chrome://extensions (or edge://extensions) and turn on Developer mode."
Write-Host "  2. Choose 'Load unpacked' and pick:  $(Join-Path $PSScriptRoot 'extension')"
Write-Host "  3. Restart the browser if it was already open."
