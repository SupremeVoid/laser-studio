# Prepares a release: sets the version in Directory.Build.props, turns the "Unreleased" changelog section into
# "## [x.y.z] - date", runs the tests and commits. Pushing (or merging) that commit to main makes
# .github/workflows/build.yml build, test and publish the GitHub release with that changelog section as its text.
#   powershell -ExecutionPolicy Bypass -File tools/release.ps1 -Version 1.1.0
param([Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
if (git status --porcelain) { throw 'Working tree is not clean - commit or stash first.' }
if (git tag -l "v$Version") { throw "v$Version is already tagged." }

$changelog = Get-Content CHANGELOG.md -Raw -Encoding UTF8
if ($changelog -match "(?m)^## \[$([regex]::Escape($Version))\]") { throw "CHANGELOG.md already has a section for $Version." }
$m = [regex]::Match($changelog, '(?ms)^## \[Unreleased\]\s*(.*?)(?=^## \[|\z)')
if (-not $m.Success -or -not $m.Groups[1].Value.Trim()) { throw 'CHANGELOG.md has no entries under "## [Unreleased]".' }
$date = Get-Date -Format 'yyyy-MM-dd'
$changelog = $changelog.Substring(0, $m.Index) + "## [Unreleased]`n`n## [$Version] - $date`n`n" + $m.Groups[1].Value.TrimEnd() + "`n`n" + $changelog.Substring($m.Index + $m.Length)
[IO.File]::WriteAllText((Join-Path $root 'CHANGELOG.md'), $changelog, (New-Object System.Text.UTF8Encoding $false))

$props = Get-Content Directory.Build.props -Raw -Encoding UTF8
$props = [regex]::Replace($props, '<VersionPrefix>[^<]*</VersionPrefix>', "<VersionPrefix>$Version</VersionPrefix>")
[IO.File]::WriteAllText((Join-Path $root 'Directory.Build.props'), $props)

dotnet test tests/LaserStudio.Tests -c Release
if ($LASTEXITCODE) { throw 'Tests failed - release not committed (CHANGELOG.md and Directory.Build.props are changed).' }
git add CHANGELOG.md Directory.Build.props
git commit -m "Release $Version"
"Committed release $Version. Push (or merge) to main to publish it:  git push"
