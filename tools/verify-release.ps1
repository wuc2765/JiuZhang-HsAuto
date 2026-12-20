param(
    [string]$Release = (Join-Path $PSScriptRoot "..\out\release"),
    [string]$Manifest = (Join-Path $PSScriptRoot "..\release-manifest.json"),
    [string]$Official = $env:HSAUTO_OFFICIAL_PACKAGE,
    [string]$Python = (Get-Command python -CommandType Application | Select-Object -First 1 -ExpandProperty Source),
    [string]$BundleExe = '',
    [string]$GameDir = '',
    [switch]$Audit
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$argsList = @(
    '-I', (Join-Path $PSScriptRoot 'verify_release.py'),
    '--release', $Release,
    '--manifest', $Manifest,
    '--official', $Official,
    '--python', $Python,
    '--hsbundle', (Join-Path $PSScriptRoot 'hsbundle.py'),
    '--extract-dir', (Join-Path $root 'out\_verify_release')
)
$declFile = Join-Path $PSScriptRoot 'antidetection-declarations.json'
if (Test-Path $declFile) { $argsList += @('--declarations', $declFile) }
if ($BundleExe) { $argsList += @('--bundle-exe', $BundleExe) }
if ($GameDir) { $argsList += @('--game-dir', $GameDir) }
if ($Audit) { $argsList += '--audit' }
& $Python @argsList
exit $LASTEXITCODE
