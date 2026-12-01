# Builds AWX Downloader, its browser helper and the browser extension into one folder.
#
#   .\build.ps1                      tests, then publishes to dist\app (needs the .NET 10 runtime to run)
#   .\build.ps1 -SkipTests           publish without running the tests
#   .\build.ps1 -SelfContained       include the .NET runtime, so the result runs on any Windows PC
#   .\build.ps1 -Output <folder>     publish somewhere else

param(
    [switch]$SkipTests,
    [switch]$SelfContained,
    [string]$Output
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = if ($Output) { [System.IO.Path]::GetFullPath($Output) } else { Join-Path $root 'dist\app' }

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'tests\AWXDownloader.Tests') --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was published.' }
}

# A copy running from the output folder (it may be in the notification area) locks the files being replaced.
function Get-RunningFromOutput {
    Get-Process AWXDownloader -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($out, [System.StringComparison]::OrdinalIgnoreCase) }
}
if (Get-RunningFromOutput) {
    # "--exit" reaches whichever copy owns the normal profile, which is not necessarily the one in
    # the output folder. With another copy running elsewhere, sending it could close the wrong one.
    $elsewhere = Get-Process AWXDownloader -ErrorAction SilentlyContinue | Where-Object { $_.Path -and -not $_.Path.StartsWith($out, [System.StringComparison]::OrdinalIgnoreCase) }
    if ($elsewhere) { throw "A copy of AWX Downloader is running from $out and another is running from elsewhere. Exit the one in $out yourself (tray icon > Exit), then run this again." }
    Write-Host 'Closing the running AWX Downloader so it can be replaced...'
    Start-Process (Join-Path $out 'AWXDownloader.exe') -ArgumentList '--exit' -Wait
    for ($i = 0; $i -lt 40 -and (Get-RunningFromOutput); $i++) { Start-Sleep -Milliseconds 250 }
    if (Get-RunningFromOutput) { throw 'AWX Downloader is still running. Exit it from its tray icon and run this again.' }
}

$publishOptions = @('-c', 'Release', '-o', $out, '--nologo', '-v', 'q')
if ($SelfContained) { $publishOptions += @('-r', 'win-x64', '--self-contained', 'true') }

dotnet publish (Join-Path $root 'src\AWXDownloader.App') @publishOptions
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }

dotnet publish (Join-Path $root 'src\AWXDownloader.NativeHost') @publishOptions
if ($LASTEXITCODE -ne 0) { throw 'Publishing the browser helper failed.' }

# The browser extension travels with the app, so the app can show people where to load it from.
$extension = Join-Path $out 'extension'
if (Test-Path $extension) { Remove-Item $extension -Recurse -Force -Confirm:$false }
Copy-Item (Join-Path $root 'extension') $extension -Recurse

Write-Host ""
Write-Host "Built: $out\AWXDownloader.exe"
Write-Host "Browser setup: open the app, then Settings > Behaviour > Browser extension."
