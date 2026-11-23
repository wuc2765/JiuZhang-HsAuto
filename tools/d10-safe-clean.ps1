[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$Force,
    [string]$Root = (Join-Path $env:LOCALAPPDATA 'HsAuto'),
    [string]$QuarantineRoot = 'D:\AutoHS\archive\d10-safe'
)

$ErrorActionPreference = 'Stop'

$targets = @(
    @{ Name = 'Ai2';                    Path = (Join-Path $Root 'Ai2');                    Reason = 'removed Frida/AI2 residue' },
    @{ Name = 'Ai3';                    Path = (Join-Path $Root 'Ai3');                    Reason = 'removed AI3 residue' },
    @{ Name = 'Backups';                Path = (Join-Path $Root 'Backups');                Reason = 'official 0.9.74 package backup; removes rollback copy' },
    @{ Name = 'Updater';                Path = (Join-Path $Root 'Updater');                Reason = 'removed official updater state' },
    @{ Name = 'UpdateCache';            Path = (Join-Path $Root 'UpdateCache');            Reason = 'removed official update cache' },
    @{ Name = 'UpdateWork';             Path = (Join-Path $Root 'UpdateWork');             Reason = 'removed official update work directory' },
    @{ Name = 'RuntimeImages';          Path = (Join-Path $Root 'RuntimeImages');          Reason = 'stale randomized-runtime records; close client first' },
    @{ Name = 'license-auth.bin';       Path = (Join-Path $Root 'license-auth.bin');       Reason = 'disabled license credential file' },
    @{ Name = 'remote-control.bin';     Path = (Join-Path $Root 'remote-control.bin');     Reason = 'disabled web-remote credential file' }
)

$kept = @(
    @{ Name = 'login-credential.bin';   Reason = 'account database + DPAPI token (D8 keep-and-declare)' },
    @{ Name = 'botsettings.json';       Reason = 'global runtime settings' },
    @{ Name = 'constructed-decks.json'; Reason = 'constructed deck cache' },
    @{ Name = 'account-details-cache.json(.bak)'; Reason = 'account detail snapshots' },
    @{ Name = 'Bai';                    Reason = 'WebView2 profile; deleting logs out embedded web login' },
    @{ Name = 'studio-sync.bin / gold-studio.bin'; Reason = 'GoldStudio device binding, if present' },
    @{ Name = '%APPDATA%\HSAng';        Reason = 'external NetEase Box config; D4 keeps HSAng' },
    @{ Name = '%PROGRAMDATA%\HsAuto\Concurrency'; Reason = 'device concurrency records; auto-rebuilt' }
)

function Get-PathSize {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer) {
        $sum = (Get-ChildItem -LiteralPath $Path -Recurse -File -Force -ErrorAction SilentlyContinue |
                Measure-Object -Property Length -Sum).Sum
        if ($null -eq $sum) { return 0 }
        return [int64]$sum
    }
    return [int64]$item.Length
}

function Format-Size {
    param([Nullable[int64]]$Bytes)
    if ($null -eq $Bytes) { return '-' }
    if ($Bytes -ge 1GB) { return ('{0:N2} GB' -f ($Bytes / 1GB)) }
    if ($Bytes -ge 1MB) { return ('{0:N1} MB' -f ($Bytes / 1MB)) }
    if ($Bytes -ge 1KB) { return ('{0:N1} KB' -f ($Bytes / 1KB)) }
    return ('{0} B' -f $Bytes)
}

if (-not (Test-Path -LiteralPath $Root)) {
    Write-Host "HsAuto runtime root not found: $Root"
    exit 0
}

$running = @(Get-Process -Name HsAuto -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Host ("WARNING: HsAuto is running (PID: {0}). Close it before -Apply." -f (($running | ForEach-Object { $_.Id }) -join ', '))
    if ($Apply -and -not $Force) {
        Write-Host 'Refusing to apply while the client is running. Re-run with -Force only if you are sure.'
        exit 2
    }
}

Write-Host "D10 safe-cleanup target root: $Root"
Write-Host ("Mode: {0}" -f $(if ($Apply) { 'APPLY (move to quarantine)' } else { 'DRY RUN (nothing will be changed)' }))
Write-Host ''
Write-Host ('{0,-24} {1,12}  {2}' -f 'TARGET', 'SIZE', 'STATUS / REASON')

$total = [int64]0
$present = 0
$plan = @()

foreach ($t in $targets) {
    $size = Get-PathSize -Path $t.Path
    if ($null -eq $size) {
        Write-Host ('{0,-24} {1,12}  absent' -f $t.Name, '-')
        continue
    }
    $present++
    $total += $size
    $plan += [pscustomobject]@{ Name = $t.Name; Path = $t.Path; Size = $size; Reason = $t.Reason }
    Write-Host ('{0,-24} {1,12}  WOULD DELETE - {2}' -f $t.Name, (Format-Size $size), $t.Reason)
}

Write-Host ''
Write-Host ("Reclaimable: {0} across {1} target(s)." -f (Format-Size $total), $present)
Write-Host ''
Write-Host 'Kept (not touched):'
foreach ($k in $kept) {
    Write-Host ('  {0,-38} {1}' -f $k.Name, $k.Reason)
}

if (-not $Apply) {
    Write-Host ''
    Write-Host 'DRY RUN ONLY: no files were moved or deleted.'
    exit 0
}

if ($plan.Count -eq 0) {
    Write-Host 'Nothing to clean.'
    exit 0
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$destinationRoot = Join-Path $QuarantineRoot $stamp
New-Item -ItemType Directory -Force -Path $destinationRoot | Out-Null
$moved = @()
$failed = @()

foreach ($item in $plan) {
    $destination = Join-Path $destinationRoot $item.Name
    try {
        Move-Item -LiteralPath $item.Path -Destination $destination -Force
        $moved += [pscustomobject]@{ Name = $item.Name; OriginalPath = $item.Path; QuarantinePath = $destination; Size = $item.Size; Reason = $item.Reason }
        Write-Host ("MOVED  {0} -> {1}" -f $item.Name, $destination)
    }
    catch {
        $failed += [pscustomobject]@{ Name = $item.Name; OriginalPath = $item.Path; Error = $_.Exception.Message }
        Write-Warning ("FAILED {0}: {1}" -f $item.Name, $_.Exception.Message)
    }
}

$manifestPath = Join-Path $destinationRoot 'd10-safe-manifest.json'
[pscustomobject]@{
    CreatedAt = (Get-Date).ToString('o')
    Root = $Root
    QuarantineRoot = $destinationRoot
    Moved = $moved
    Failed = $failed
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Write-Host ''
Write-Host ("Quarantine: {0}" -f $destinationRoot)
Write-Host ("Manifest:   {0}" -f $manifestPath)
Write-Host ("Moved: {0}; failed: {1}." -f $moved.Count, $failed.Count)
if ($failed.Count -gt 0) { exit 1 }
exit 0
