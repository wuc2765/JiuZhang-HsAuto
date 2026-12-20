param(
    [string]$CleanRoot = (Join-Path $PSScriptRoot ".."),
    [string]$OutDir = (Join-Path $PSScriptRoot "..\out\release"),
    [string]$DistDir = (Join-Path $PSScriptRoot "..\dist"),
    [string]$Tag = 'd16',
    [string]$Version = '0.9.75',
    [string]$ReleaseNotesSource = '',
    [string]$Python = (Get-Command python -CommandType Application | Select-Object -First 1 -ExpandProperty Source),
    [switch]$Rebuild
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

function Step($n, $t) { Write-Host ("`n== [" + $n + "] " + $t) -ForegroundColor Cyan }
function Die($m) { Write-Host ("[x] " + $m) -ForegroundColor Red; exit 1 }

if (-not (Test-Path $Python)) { Die "Python not found: $Python" }

if ($Rebuild) {
    Step 1 'Build and verify clean/out/release'
    & (Join-Path $PSScriptRoot 'build-release.ps1') -CleanRoot $CleanRoot -OutDir $OutDir -Python $Python
    if ($LASTEXITCODE -ne 0) { Die 'build-release.ps1 failed' }
} else {
    Step 1 'Verify clean/out/release with strict gate'
    & (Join-Path $PSScriptRoot 'verify-release.ps1') -Release $OutDir -Python $Python
    if ($LASTEXITCODE -ne 0) { Die 'verify-release.ps1 failed; refusing to package unverified output' }
}

if ($ReleaseNotesSource -and -not (Test-Path $ReleaseNotesSource)) {
    Die "ReleaseNotesSource file not found: $ReleaseNotesSource"
}

if (-not (Test-Path $DistDir)) { New-Item -ItemType Directory -Force -Path $DistDir | Out-Null }

$tagLower = $Tag.ToLowerInvariant()
$tagUpper = $Tag.ToUpperInvariant()
$zipName = "JiuZhang-HsAuto-Package-win-x64-v$Version-$tagLower.zip"
$zipPath = Join-Path $DistDir $zipName
$shaPath = "$zipPath.sha256"
$notesZipEntry = "RELEASE-NOTES-$tagUpper.txt"

Step 2 "Package $zipName (ZIP_DEFLATED, UTF-8 names)"
$pyScript = @'
import hashlib, os, pathlib, sys, zipfile

out_dir = pathlib.Path(sys.argv[1]).resolve()
zip_path = pathlib.Path(sys.argv[2]).resolve()
sha_path = pathlib.Path(sys.argv[3]).resolve()
notes_src = sys.argv[4]
notes_entry = sys.argv[5]
root_prefix = "JiuZhang-HsAuto-Package-win-x64"

files = sorted(
    (p for p in out_dir.rglob("*") if p.is_file()),
    key=lambda p: p.relative_to(out_dir).as_posix().lower(),
)
if not files:
    raise SystemExit("No files found in release output directory.")

sums_lines = []
tmp_zip = zip_path.with_suffix(".zip.tmp")
if tmp_zip.exists():
    tmp_zip.unlink()

with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for p in files:
        rel = p.relative_to(out_dir).as_posix()
        h = hashlib.sha256()
        with p.open("rb") as fh:
            for chunk in iter(lambda: fh.read(1 << 20), b""):
                h.update(chunk)
        sums_lines.append(f"{h.hexdigest()}  {rel}")
        zf.write(p, f"{root_prefix}/{rel}")

    sums_bytes = ("\n".join(sums_lines) + "\n").encode("utf-8")
    zf.writestr(f"{root_prefix}/SHA256SUMS.txt", sums_bytes)

    if notes_src and os.path.isfile(notes_src):
        notes_text = pathlib.Path(notes_src).read_text(encoding="utf-8")
        zf.writestr(f"{root_prefix}/{notes_entry}", notes_text.encode("utf-8"))

with zipfile.ZipFile(tmp_zip, "r") as zf:
    bad = zf.testzip()
    if bad is not None:
        raise SystemExit(f"Corrupt zip entry detected: {bad}")
    entry_count = len([n for n in zf.namelist() if not n.endswith("/")])

if zip_path.exists():
    zip_path.unlink()
tmp_zip.replace(zip_path)

zh = hashlib.sha256()
with zip_path.open("rb") as fh:
    for chunk in iter(lambda: fh.read(1 << 20), b""):
        zh.update(chunk)
zip_sha = zh.hexdigest()
sha_path.write_text(f"{zip_sha}  {zip_path.name}\n", encoding="utf-8", newline="\n")

size_mb = zip_path.stat().st_size / (1024 * 1024)
print(f"[OK] zip:    {zip_path}")
print(f"[OK] size:   {size_mb:.2f} MiB ({zip_path.stat().st_size} bytes)")
print(f"[OK] files:  {entry_count} ({len(files)} verified release + metadata)")
print(f"[OK] sha256: {zip_sha}")
print(f"[OK] digest: {sha_path}")
'@

$pyScript | & $Python - $OutDir $zipPath $shaPath $ReleaseNotesSource $notesZipEntry
if ($LASTEXITCODE -ne 0) { Die 'Packaging failed' }
