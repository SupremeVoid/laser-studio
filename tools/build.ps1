# Local release build: runs the tests (simulator only) and writes the single self-contained LaserStudio.exe to build/.
#   powershell -ExecutionPolicy Bypass -File tools/build.ps1 [-SkipTests]
# The settings for the single-file exe live in src/LaserStudio.App/LaserStudio.App.csproj (Release configuration).
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if (-not $SkipTests) {
    dotnet test tests/LaserStudio.Tests -c Release
    if ($LASTEXITCODE) { throw 'Tests failed - no build written.' }
}

$out = Join-Path $root 'build'
# Keep build/data (settings, profiles, library of a local test run); replace everything else.
if (Test-Path $out) { Get-ChildItem $out -Exclude data | Remove-Item -Recurse -Force }
dotnet publish src/LaserStudio.App -c Release -o $out
if ($LASTEXITCODE) { throw 'Publish failed.' }

$exe = Join-Path $out 'LaserStudio.exe'
$v = (Get-Item $exe).VersionInfo.ProductVersion
"Built $exe ($v, $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
