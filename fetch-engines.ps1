$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$enginesRoot = Join-Path $PSScriptRoot "dist\Clementine\engines"
$tempRoot = Join-Path $env:TEMP "clementine-engines-tmp"
New-Item -ItemType Directory -Force -Path $enginesRoot, $tempRoot | Out-Null

$ghHeaders = @{ "User-Agent" = "Clementine-Engine-Fetcher" }

function Get-GitHubAssetUrl($repo, $pattern, $tag = "latest") {
    $uri = if ($tag -eq "latest") {
        "https://api.github.com/repos/$repo/releases/latest"
    } else {
        "https://api.github.com/repos/$repo/releases/tags/$tag"
    }
    $rel = Invoke-RestMethod -Uri $uri -Headers $ghHeaders
    $asset = $rel.assets | Where-Object { $_.name -match $pattern } | Select-Object -First 1
    if (-not $asset) { throw "No asset matching '$pattern' found in $repo ($tag)" }
    return @{ Url = $asset.browser_download_url; Name = $asset.name }
}

function Download-File($url, $dest, $userAgent = "Clementine-Engine-Fetcher") {
    Write-Host "  Downloading $url" -ForegroundColor DarkGray
    Invoke-WebRequest -Uri $url -OutFile $dest -UseBasicParsing -Headers @{ "User-Agent" = $userAgent }
}

# 1. 7-Zip (downloaded first so we can also unpack Ghostscript cleanly without running an installer)
$sevenZipDir = Join-Path $enginesRoot "7zip"
$sevenZipExe = Join-Path $sevenZipDir "7z.exe"
if (-not (Test-Path $sevenZipExe)) {
    Write-Host "[1/7] Fetching 7-Zip..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $sevenZipDir | Out-Null
        $zr = Get-GitHubAssetUrl "ip7z/7zip" "^7zr\.exe$"
        $full = Get-GitHubAssetUrl "ip7z/7zip" "^7z\d+-x64\.exe$"
        $zrPath = Join-Path $tempRoot "7zr.exe"
        $fullPath = Join-Path $tempRoot $full.Name
        Download-File $zr.Url $zrPath
        Download-File $full.Url $fullPath
        $extractDir = Join-Path $tempRoot "7z-extract"
        & $zrPath x $fullPath "-o$extractDir" -y | Out-Null
        Copy-Item (Join-Path $extractDir "7z.exe") $sevenZipDir -Force
        Copy-Item (Join-Path $extractDir "7z.dll") $sevenZipDir -Force
        Write-Host "  OK -> engines\7zip\7z.exe" -ForegroundColor Green
    } catch { Write-Warning "7-Zip failed: $_" }
} else { Write-Host "[1/7] 7-Zip already present." -ForegroundColor DarkGreen }

# 2. FFmpeg + FFprobe (Static GPL Win64)
$ffmpegDir = Join-Path $enginesRoot "ffmpeg"
if (-not (Test-Path (Join-Path $ffmpegDir "ffmpeg.exe"))) {
    Write-Host "[2/7] Fetching FFmpeg (static win64)..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $ffmpegDir | Out-Null
        $ff = Get-GitHubAssetUrl "BtbN/FFmpeg-Builds" "ffmpeg-master-latest-win64-gpl\.zip$" "latest"
        $zipPath = Join-Path $tempRoot $ff.Name
        Download-File $ff.Url $zipPath
        $extractDir = Join-Path $tempRoot "ffmpeg-extract"
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
        Get-ChildItem -Path $extractDir -Recurse -Include "ffmpeg.exe", "ffprobe.exe" | ForEach-Object {
            Copy-Item $_.FullName $ffmpegDir -Force
        }
        Write-Host "  OK -> engines\ffmpeg\ffmpeg.exe + ffprobe.exe" -ForegroundColor Green
    } catch { Write-Warning "FFmpeg failed: $_" }
} else { Write-Host "[2/7] FFmpeg already present." -ForegroundColor DarkGreen }

# 3. ImageMagick (Portable Q16-HDRI x64)
$imDir = Join-Path $enginesRoot "imagemagick"
if (-not (Test-Path (Join-Path $imDir "magick.exe"))) {
    Write-Host "[3/7] Fetching ImageMagick (portable x64)..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $imDir | Out-Null
        $im = Get-GitHubAssetUrl "ImageMagick/ImageMagick" "ImageMagick-.*-portable-Q16-HDRI-x64\.zip$"
        $zipPath = Join-Path $tempRoot $im.Name
        Download-File $im.Url $zipPath
        Expand-Archive -Path $zipPath -DestinationPath $imDir -Force
        Write-Host "  OK -> engines\imagemagick\magick.exe" -ForegroundColor Green
    } catch { Write-Warning "ImageMagick failed: $_" }
} else { Write-Host "[3/7] ImageMagick already present." -ForegroundColor DarkGreen }

# 4. qpdf (MSVC x64)
$qpdfDir = Join-Path $enginesRoot "qpdf"
if (-not (Test-Path (Join-Path $qpdfDir "qpdf.exe"))) {
    Write-Host "[4/7] Fetching qpdf..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $qpdfDir | Out-Null
        $qp = Get-GitHubAssetUrl "qpdf/qpdf" "qpdf-.*-msvc64\.zip$"
        $zipPath = Join-Path $tempRoot $qp.Name
        Download-File $qp.Url $zipPath
        $extractDir = Join-Path $tempRoot "qpdf-extract"
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
        $binDir = Get-ChildItem -Path $extractDir -Recurse -Directory -Filter "bin" | Select-Object -First 1
        Copy-Item (Join-Path $binDir.FullName "*") $qpdfDir -Force
        Write-Host "  OK -> engines\qpdf\qpdf.exe" -ForegroundColor Green
    } catch { Write-Warning "qpdf failed: $_" }
} else { Write-Host "[4/7] qpdf already present." -ForegroundColor DarkGreen }

# 5. Ghostscript (Extracted cleanly via portable 7z.exe)
$gsDir = Join-Path $enginesRoot "ghostscript"
if (-not (Test-Path (Join-Path $gsDir "gswin64c.exe"))) {
    Write-Host "[5/7] Fetching Ghostscript..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $gsDir | Out-Null
        $gs = Get-GitHubAssetUrl "ArtifexSoftware/ghostpdl-downloads" "gs\d+w64\.exe$"
        $gsInst = Join-Path $tempRoot $gs.Name
        Download-File $gs.Url $gsInst
        $extractDir = Join-Path $tempRoot "gs-extract"
        & $sevenZipExe x $gsInst "-o$extractDir" -y | Out-Null
        $gsBin = Get-ChildItem -Path $extractDir -Recurse -Filter "gswin64c.exe" | Select-Object -First 1
        $gsRoot = Split-Path (Split-Path $gsBin.FullName -Parent) -Parent
        Copy-Item (Join-Path $gsRoot "bin\*") $gsDir -Force
        if (Test-Path (Join-Path $gsRoot "lib")) {
            Copy-Item (Join-Path $gsRoot "lib") (Join-Path $gsDir "lib") -Recurse -Force
        }
        Write-Host "  OK -> engines\ghostscript\gswin64c.exe" -ForegroundColor Green
    } catch { Write-Warning "Ghostscript failed: $_" }
} else { Write-Host "[5/7] Ghostscript already present." -ForegroundColor DarkGreen }

# 6. ExifTool (Windows 64-bit portable via SourceForge)
$exifDir = Join-Path $enginesRoot "exiftool"
if (-not (Test-Path (Join-Path $exifDir "exiftool.exe"))) {
    Write-Host "[6/7] Fetching ExifTool..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $exifDir | Out-Null
        $page = (Invoke-WebRequest -Uri "https://exiftool.org/" -UseBasicParsing).Content
        if ($page -notmatch '(exiftool-[0-9\.]+_64\.zip)') {
            throw "Could not locate Windows 64-bit zip link on exiftool.org"
        }
        $zipName = $Matches[1]
        $zipPath = Join-Path $tempRoot $zipName
        $urls = @(
            "https://sourceforge.net/projects/exiftool/files/$zipName/download",
            "https://exiftool.org/$zipName"
        )
        $downloaded = $false
        foreach ($u in $urls) {
            & curl.exe -fsSL -A "curl/8.0" -o $zipPath $u
            if ($LASTEXITCODE -eq 0 -and (Test-Path $zipPath)) {
                $sig = [System.IO.File]::ReadAllBytes($zipPath)[0..1]
                if ($sig[0] -eq 0x50 -and $sig[1] -eq 0x4B) { $downloaded = $true; break }
            }
        }
        if (-not $downloaded) { throw "Failed to download valid ExifTool ZIP." }

        $extractDir = Join-Path $tempRoot "exif-extract"
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
        $exifExe = Get-ChildItem -Path $extractDir -Recurse -Filter "exiftool(-k).exe" | Select-Object -First 1
        Copy-Item $exifExe.FullName (Join-Path $exifDir "exiftool.exe") -Force
        $srcFiles = Join-Path $exifExe.DirectoryName "exiftool_files"
        $dstFiles = Join-Path $exifDir "exiftool_files"
        if (Test-Path $dstFiles) { Remove-Item $dstFiles -Recurse -Force }
        if (Test-Path $srcFiles) { Copy-Item $srcFiles $dstFiles -Recurse -Force }
        Write-Host "  OK -> engines\exiftool\exiftool.exe" -ForegroundColor Green
    } catch { Write-Warning "ExifTool failed: $_" }
} else { Write-Host "[6/7] ExifTool already present." -ForegroundColor DarkGreen }

# 7. Pandoc (Windows x86_64)
$pandocDir = Join-Path $enginesRoot "pandoc"
if (-not (Test-Path (Join-Path $pandocDir "pandoc.exe"))) {
    Write-Host "[7/7] Fetching Pandoc..." -ForegroundColor Cyan
    try {
        New-Item -ItemType Directory -Force -Path $pandocDir | Out-Null
        $pd = Get-GitHubAssetUrl "jgm/pandoc" "pandoc-.*-windows-x86_64\.zip$"
        $zipPath = Join-Path $tempRoot $pd.Name
        Download-File $pd.Url $zipPath
        $extractDir = Join-Path $tempRoot "pandoc-extract"
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
        $pdExe = Get-ChildItem -Path $extractDir -Recurse -Filter "pandoc.exe" | Select-Object -First 1
        Copy-Item $pdExe.FullName $pandocDir -Force
        Write-Host "  OK -> engines\pandoc\pandoc.exe" -ForegroundColor Green
    } catch { Write-Warning "Pandoc failed: $_" }
} else { Write-Host "[7/7] Pandoc already present." -ForegroundColor DarkGreen }

# Cleanup temp downloads
Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ""
Write-Host "Portable engine setup complete! Click Refresh in Clementine to verify all [OK]." -ForegroundColor Green