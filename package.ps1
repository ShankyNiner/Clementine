# =============================================================================
# Clementine — Radial drag-and-drop media converter and creative studio
# Copyright (c) 2026 CARBERITE LLC
# Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
#
# WHAT THIS FILE DOES:
# package.ps1 is Clementine's release pipeline orchestrator.
#
# One single command runs the entire end-to-end release pipeline:
#
#   Step 1: 
#	  Closes any running Clementine instance and runs build.ps1 to compile
#     a fresh self-contained Clementine.exe.
#   Step 2: 
#	  Double-checks that all required bundled engines (FFmpeg, ImageMagick,
#     Ghostscript, QPDF, 7-Zip, Pandoc) are present before zipping!
#   Step 3: 
#	  Builds a clean Portable ZIP (copying README.md + LICENSE, and
#     stripping out your personal settings.json, history.json, & logs!).
#   Step 4: 
#	  Compiles the Windows Installer (.exe) using Inno Setup (Clementine.iss).
#   Step 5:
#	  Calculates official SHA-256 tamper-proof fingerprints for both files
#     and writes them into dist\releases\SHA256SUMS.txt!
# =============================================================================

param(
    [string]$Version = "1.0.0",
    # Pass -FrameworkDependent for a tiny test build that uses your PC's installed .NET 10 runtime
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

# Make sure Clementine isn't currently running (otherwise Windows locks Clementine.exe during rebuild)
Stop-Process -Name Clementine -Force -ErrorAction SilentlyContinue

# -----------------------------------------------------------------------------
# STEP 1: BUILD SELF-CONTAINED RELEASE BINARY VIA build.ps1
# "@buildParams" is PowerShell "splatting" — it cleanly unpacks the hashtable
# into named parameters (-Version 1.0.0 -SelfContained).
# -----------------------------------------------------------------------------
$buildParams = @{
    Version = $Version
}
if (-not $FrameworkDependent) {
    $buildParams.SelfContained = $true
}

Write-Host "Building Clementine v$Version..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "build.ps1") @buildParams

$distDir = Join-Path $PSScriptRoot "dist\Clementine"
$releaseDir = Join-Path $PSScriptRoot "dist\releases"
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

# -----------------------------------------------------------------------------
# STEP 2: VERIFY ALL BUNDLED ENGINES ARE PRESENT BEFORE PACKAGING
# -----------------------------------------------------------------------------
$requiredEngines = @(
    "engines\ffmpeg\ffmpeg.exe",
    "engines\ffmpeg\ffprobe.exe",
    "engines\imagemagick\magick.exe",
    "engines\ghostscript\gswin64c.exe",
    "engines\qpdf\qpdf.exe",
    "engines\7zip\7z.exe",
    "engines\pandoc\pandoc.exe"
)
$missing = $requiredEngines | Where-Object { -not (Test-Path (Join-Path $distDir $_)) }
if ($missing.Count -gt 0) {
    Write-Warning "Some engines are missing from dist\Clementine:"
    $missing | ForEach-Object { Write-Warning "  - $_" }
}

$releaseArtifacts = New-Object System.Collections.Generic.List[string]

# -----------------------------------------------------------------------------
# STEP 3: CREATE CLEAN PORTABLE ZIP
# Stages into a fresh temp folder so we can include README.md + LICENSE and
# delete local developer settings/history/logs without touching dist\Clementine!
# -----------------------------------------------------------------------------
$portableStage = Join-Path $env:TEMP ("clementine_portable_" + [Guid]::NewGuid().ToString("N"))
$portableInner = Join-Path $portableStage "Clementine"
New-Item -ItemType Directory -Force -Path $portableInner | Out-Null

try {
    Copy-Item (Join-Path $distDir "*") $portableInner -Recurse -Force
    foreach ($devFile in @("settings.json", "history.json", "clementine.log", "clementine.log.old")) {
        Remove-Item (Join-Path $portableInner $devFile) -Force -ErrorAction SilentlyContinue
    }

    $readmeSrc = Join-Path $PSScriptRoot "README.md"
    if (Test-Path $readmeSrc) {
        Copy-Item $readmeSrc (Join-Path $portableInner "README.md") -Force
    }

    $licenseSrc = Join-Path $PSScriptRoot "LICENSE"
    if (Test-Path $licenseSrc) {
        Copy-Item $licenseSrc (Join-Path $portableInner "LICENSE") -Force
    }

    $zipPath = Join-Path $releaseDir "Clementine-v$Version-win-x64-portable.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    Compress-Archive -Path $portableInner -DestinationPath $zipPath -CompressionLevel Optimal
    $zipMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host "Portable ZIP : $zipPath ($zipMb MB)" -ForegroundColor Green
    $releaseArtifacts.Add($zipPath)
}
finally {
    Remove-Item $portableStage -Recurse -Force -ErrorAction SilentlyContinue
}

# -----------------------------------------------------------------------------
# STEP 4: BUILD WINDOWS INSTALLER VIA INNO SETUP (ISCC.exe)
# Searches the standard Inno Setup 6 install folders plus Windows' PATH.
# -----------------------------------------------------------------------------
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "${env:LocalAppData}\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}

if ($iscc) {
    Write-Host "Compiling Windows Installer via Inno Setup..." -ForegroundColor Cyan
    & $iscc "/DAppVersion=$Version" (Join-Path $PSScriptRoot "Clementine.iss")
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE"
    }
    $setupPath = Join-Path $releaseDir "Clementine-v$Version-win-x64-Setup.exe"
    $setupMb = [Math]::Round((Get-Item $setupPath).Length / 1MB, 2)
    Write-Host "Installer    : $setupPath ($setupMb MB)" -ForegroundColor Green
    $releaseArtifacts.Add($setupPath)
} else {
    Write-Host ""
    Write-Warning "Inno Setup 6 (ISCC.exe) was not found - Portable ZIP is ready, installer skipped."
    Write-Host "Install Inno Setup once with:" -ForegroundColor Yellow
    Write-Host "  winget install JRSoftware.InnoSetup" -ForegroundColor White
    Write-Host "Then re-run: powershell -ExecutionPolicy Bypass -File .\package.ps1 -Version $Version" -ForegroundColor White
}

# -----------------------------------------------------------------------------
# STEP 5: AUTO-GENERATE SHA256SUMS.txt BESIDE THE RELEASE ARTIFACTS
# SHA-256 creates a unique 64-character mathematical fingerprint for each binary
# so users can verify their download was never corrupted or tampered with.
# -----------------------------------------------------------------------------
$hashLines = New-Object System.Collections.Generic.List[string]
foreach ($artifact in $releaseArtifacts) {
    if (Test-Path $artifact) {
        $h = Get-FileHash -Path $artifact -Algorithm SHA256
        $leaf = Split-Path $artifact -Leaf
        $hashLines.Add("$($h.Hash)  $leaf")
    }
}

$sumsPath = Join-Path $releaseDir "SHA256SUMS.txt"
Set-Content -Path $sumsPath -Value $hashLines -Encoding ASCII

Write-Host ""
Write-Host "Checksums    : $sumsPath" -ForegroundColor Green
foreach ($line in $hashLines) {
    Write-Host "  $line" -ForegroundColor Gray
}