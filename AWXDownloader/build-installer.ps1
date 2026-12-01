# Builds the installer: dist\AWXDownloader-Setup-<version>.exe
#
# Needs Inno Setup (free): winget install JRSoftware.InnoSetup
# The installer contains a self-contained build, so the PCs it is installed on need nothing else.
#
#   .\build-installer.ps1                 tests, publish, compile
#   .\build-installer.ps1 -SkipTests
#   .\build-installer.ps1 -Iscc <path>    use this ISCC.exe instead of looking for one

param(
    [switch]$SkipTests,
    [string]$Iscc
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if (-not $Iscc) {
    $Iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
    if (-not $Iscc) {
        $Iscc = @(
            "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe", "${env:ProgramFiles}\Inno Setup 7\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles}\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
}
if (-not $Iscc -or -not (Test-Path $Iscc)) {
    throw 'Inno Setup was not found. Install it with "winget install JRSoftware.InnoSetup", or pass -Iscc with the path to ISCC.exe.'
}

# The version comes from one place, so the app and its installer always agree.
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = $props.Project.PropertyGroup.Version

$staging = Join-Path $root 'dist\installer-staging'
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force -Confirm:$false }
$buildArgs = @{ SelfContained = $true; Output = $staging }
if ($SkipTests) { $buildArgs.SkipTests = $true }
& (Join-Path $root 'build.ps1') @buildArgs

& $Iscc "/DAppVersion=$version" "/DSourceDir=$staging" (Join-Path $root 'installer\AWXDownloader.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup could not compile the installer.' }

$setup = Join-Path $root "dist\AWXDownloader-Setup-$version.exe"
Write-Host ""
Write-Host "Installer: $setup  ($([math]::Round((Get-Item $setup).Length / 1MB)) MB)"
Write-Host "It is not code-signed, so Windows will warn people who run it until you sign it with a certificate."
