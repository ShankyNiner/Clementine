param(
    [string]$Version = "1.0.0",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

Stop-Process -Name Clementine -Force -ErrorAction SilentlyContinue

# 1. Build self-contained release binary using hashtable splatting for named/switch params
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

# 2. Verify bundled engines before packaging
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

# 3. Create clean Portable ZIP (includes portable.txt + README.md, excludes personal settings/history/log)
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

# 4. Build Windows Installer via Inno Setup (ISCC.exe)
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

# 5. Auto-generate SHA256SUMS.txt beside the release artifacts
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