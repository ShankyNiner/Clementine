# =============================================================================
# Clementine — Radial drag-and-drop media converter and creative studio
# Copyright (c) 2026 CARBERITE LLC
# Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
#
# WHAT THIS FILE DOES:
# build.ps1 is Clementine's assembly line.
#
# Whenever you run it, it performs 3 automated steps in order:
#
#   Step 1: 
#     Draws Clementine's orange fruit icon from scratch using math & GDI+
#     in 5 sizes (16, 32, 48, 64, and 256 px) and packs them into a single 
#     Windows icon file (clementine.ico).
#   Step 2: 
#     Runs "dotnet publish" to compile all our C# & XAML files into a
#     single-file Windows executable at dist\Clementine\Clementine.exe.
#   Step 3: 
#     Sets up the empty "engines\" subfolder skeleton, copies third-party
#     license notices, and drops in "portable.txt" so local test runs stay
#     self-contained inside dist\Clementine.
# =============================================================================

# Optional switches you can pass on the command line:
#   -SelfContained : Bundles the entire .NET 10 runtime inside Clementine.exe (no .NET install needed!)
#   -Version 1.0.0 : Stamps the release version into the compiled .exe metadata
param(
    [switch]$SelfContained,
    [string]$Version = "1.0.0"
)

# Stop immediately if any command hits an error instead of silently continuing with a broken build
$ErrorActionPreference = "Stop"

# -----------------------------------------------------------------------------
# STEP 1: GENERATE A CRISP MULTI-SIZE RGBA clementine.ico (16, 32, 48, 64, 256 px)
# Windows taskbars, desktop shortcuts, and installers all prefer different icon
# sizes. Storing 5 PNG frames inside one .ico keeps the icon sharp at every zoom!
# -----------------------------------------------------------------------------
Add-Type -AssemblyName System.Drawing

# Helper function that paints ONE square clementine fruit image at a given pixel size
# and appends its raw PNG bytes directly into $TargetList.
function Add-ClementinePngFrame {
    param(
        [int]$Size,
        [System.Collections.Generic.List[byte[]]]$TargetList
    )

    # Create a transparent 32-bit RGBA canvas (Red, Green, Blue + Alpha transparency)
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        # Turn on high-quality anti-aliasing so curves look silky smooth instead of jagged
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $s = [float]$Size

        # 1. Clementine fruit body (a warm orange gradient oval, slightly wider than tall)
        $bodyX = [float]($s * 0.11)
        $bodyY = [float]($s * 0.21)
        $bodyW = [float]($s * 0.78)
        $bodyH = [float]($s * 0.71)
        $bodyRect = New-Object System.Drawing.RectangleF($bodyX, $bodyY, $bodyW, $bodyH)

        $bodyBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF([float]($s * 0.22), [float]($s * 0.20))),
            (New-Object System.Drawing.PointF([float]($s * 0.84), [float]($s * 0.92))),
            [System.Drawing.Color]::FromArgb(255, 255, 166, 62),
            [System.Drawing.Color]::FromArgb(255, 224, 92, 12)
        )
        $g.FillEllipse($bodyBrush, $bodyRect)
        $bodyBrush.Dispose()

        # 2. Soft upper-left glossy highlight to give the fruit a 3D shine
        $hlRect = New-Object System.Drawing.RectangleF([float]($s * 0.23), [float]($s * 0.29), [float]($s * 0.30), [float]($s * 0.21))
        $hlBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(88, 255, 236, 196))
        $g.FillEllipse($hlBrush, $hlRect)
        $hlBrush.Dispose()

        # 3. Subtle dark-orange rim so the icon pops cleanly on both light and dark Windows taskbars
        $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(95, 138, 44, 4), [float]([Math]::Max(1.0, $s * 0.028)))
        $g.DrawEllipse($rimPen, $bodyRect)
        $rimPen.Dispose()

        # 4. Small rounded brown stem at top center
        $stemPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 108, 66, 26), [float]([Math]::Max(1.2, $s * 0.055)))
        $stemPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $stemPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($stemPen, [float]($s * 0.50), [float]($s * 0.24), [float]($s * 0.47), [float]($s * 0.10))
        $stemPen.Dispose()

        # 5. Tilted bright-green leaf tucked to the upper-right of the stem
        $state = $g.Save()
        $g.TranslateTransform([float]($s * 0.61), [float]($s * 0.16))
        $g.RotateTransform([float]-24.0)
        $leafRect = New-Object System.Drawing.RectangleF([float](-$s * 0.17), [float](-$s * 0.08), [float]($s * 0.34), [float]($s * 0.16))
        $leafBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF([float](-$s * 0.17), [float](-$s * 0.08))),
            (New-Object System.Drawing.PointF([float]($s * 0.17), [float]($s * 0.08))),
            [System.Drawing.Color]::FromArgb(255, 110, 212, 92),
            [System.Drawing.Color]::FromArgb(255, 42, 148, 60)
        )
        $g.FillEllipse($leafBrush, $leafRect)
        $leafBrush.Dispose()
        $g.Restore($state)

        # Save the finished drawing as PNG bytes in memory and add it to our strongly typed list
        # (Passing $TargetList avoids PowerShell 5.1 unrolling byte arrays into object arrays!)
        $pngMs = New-Object System.IO.MemoryStream
        try {
            $bmp.Save($pngMs, [System.Drawing.Imaging.ImageFormat]::Png)
            [byte[]]$raw = $pngMs.ToArray()
            [void]$TargetList.Add($raw)
        }
        finally {
            $pngMs.Dispose()
        }
    }
    finally {
        $g.Dispose()
        $bmp.Dispose()
    }
}

$iconPath = Join-Path $PSScriptRoot "clementine.ico"
$iconSizes = @(16, 32, 48, 64, 256)
$pngPayloads = New-Object 'System.Collections.Generic.List[byte[]]'
foreach ($sz in $iconSizes) {
    Add-ClementinePngFrame -Size $sz -TargetList $pngPayloads
}

# Pack all 5 PNGs into the official Windows .ICO binary format:
#   - 6-byte ICONDIR header (says "this is an icon file with 5 images inside")
#   - Five 16-byte ICONDIRENTRY table rows (each lists width, height, byte length, & byte offset)
#   - All 5 raw PNG images glued back-to-back right after the table!
$icoMs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($icoMs)
try {
    # ICONDIR (6 bytes): Reserved=0, Type=1 (Icon), Count=5
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$iconSizes.Count)

    # ICONDIRENTRY (16 bytes per image)
    $offset = 6 + (16 * $iconSizes.Count)
    for ($i = 0; $i -lt $iconSizes.Count; $i++) {
        $sz = $iconSizes[$i]
        [byte[]]$bytes = $pngPayloads[$i]
        # In the ICO spec, a dimension of 256 px is written as byte 0
        $dimByte = if ($sz -ge 256) { [Byte]0 } else { [Byte]$sz }
        $bw.Write($dimByte)              # Width
        $bw.Write($dimByte)              # Height
        $bw.Write([Byte]0)               # Color palette count (0 = full color)
        $bw.Write([Byte]0)               # Reserved
        $bw.Write([UInt16]1)             # Color planes
        $bw.Write([UInt16]32)            # Bits per pixel (32-bit RGBA)
        $bw.Write([UInt32]$bytes.Length) # Exact size of this PNG payload in bytes
        $bw.Write([UInt32]$offset)       # Byte position where this PNG begins in the .ico file
        $offset += $bytes.Length
    }

    $bw.Flush()

    # Write exact raw PNG bytes directly to MemoryStream (avoids BinaryWriter.Write(string) coercion)
    for ($i = 0; $i -lt $pngPayloads.Count; $i++) {
        [byte[]]$bytes = $pngPayloads[$i]
        $icoMs.Write($bytes, 0, $bytes.Length)
    }

    # Sanity check: make sure the total file length matches the last calculated offset to the exact byte!
    if ($icoMs.Length -ne $offset) {
        throw "Generated clementine.ico size mismatch (expected $offset bytes, got $($icoMs.Length) bytes)."
    }

    [System.IO.File]::WriteAllBytes($iconPath, $icoMs.ToArray())
}
finally {
    $bw.Dispose()
    $icoMs.Dispose()
}

# -----------------------------------------------------------------------------
# STEP 2: COMPILE & PUBLISH SINGLE-FILE EXECUTABLE INTO dist\Clementine
# -----------------------------------------------------------------------------
$outDir = Join-Path $PSScriptRoot "dist\Clementine"
if (Test-Path $outDir) { Remove-Item (Join-Path $outDir "Clementine.exe") -ErrorAction SilentlyContinue }

$scFlag = if ($SelfContained) { "true" } else { "false" }

dotnet publish (Join-Path $PSScriptRoot "Clementine.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -p:Version=$Version `
    -p:AssemblyVersion="$Version.0" `
    -p:FileVersion="$Version.0" `
    -o $outDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# -----------------------------------------------------------------------------
# STEP 3: CREATE PORTABLE ENGINES SKELETON & COPY NOTICES / PORTABLE MARKER
# -----------------------------------------------------------------------------
$engines = @("ffmpeg", "imagemagick", "qpdf", "ghostscript", "exiftool", "pandoc", "7zip")
foreach ($e in $engines) {
    New-Item -ItemType Directory -Force -Path (Join-Path $outDir "engines\$e") | Out-Null
}

$noticesSrc = Join-Path $PSScriptRoot "THIRD_PARTY_NOTICES.txt"
if (Test-Path $noticesSrc) {
    Copy-Item $noticesSrc (Join-Path $outDir "THIRD_PARTY_NOTICES.txt") -Force
}

# Dropping portable.txt here tells DiagnosticsService.cs to store settings/history/logs right in dist\Clementine
Set-Content -Path (Join-Path $outDir "portable.txt") -Value "Portable mode enabled: settings, history, and logs are stored in this folder." -Encoding UTF8

$exe = Get-Item (Join-Path $outDir "Clementine.exe")
$sizeMb = [Math]::Round($exe.Length / 1MB, 2)
Write-Host ""
Write-Host "Build complete! (v$Version | Self-Contained: $scFlag)" -ForegroundColor Green
Write-Host "Executable : $($exe.FullName) ($sizeMb MB)"
Write-Host "Package Dir: $outDir"