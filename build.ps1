param(
    [switch]$SelfContained,
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"

# 1. Generate a crisp multi-size RGBA clementine.ico (16, 32, 48, 64, 256 px PNG-in-ICO)
Add-Type -AssemblyName System.Drawing

function Add-ClementinePngFrame {
    param(
        [int]$Size,
        [System.Collections.Generic.List[byte[]]]$TargetList
    )

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $s = [float]$Size

        # Clementine fruit body (slightly wider than tall)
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

        # Soft upper-left specular highlight
        $hlRect = New-Object System.Drawing.RectangleF([float]($s * 0.23), [float]($s * 0.29), [float]($s * 0.30), [float]($s * 0.21))
        $hlBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(88, 255, 236, 196))
        $g.FillEllipse($hlBrush, $hlRect)
        $hlBrush.Dispose()

        # Subtle outline for crisp edges on both light and dark taskbars
        $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(95, 138, 44, 4), [float]([Math]::Max(1.0, $s * 0.028)))
        $g.DrawEllipse($rimPen, $bodyRect)
        $rimPen.Dispose()

        # Small brown stem at top center
        $stemPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 108, 66, 26), [float]([Math]::Max(1.2, $s * 0.055)))
        $stemPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $stemPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($stemPen, [float]($s * 0.50), [float]($s * 0.24), [float]($s * 0.47), [float]($s * 0.10))
        $stemPen.Dispose()

        # Tilted green leaf to the upper-right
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

$icoMs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($icoMs)
try {
    # ICONDIR (6 bytes)
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$iconSizes.Count)

    # ICONDIRENTRY (16 bytes per image)
    $offset = 6 + (16 * $iconSizes.Count)
    for ($i = 0; $i -lt $iconSizes.Count; $i++) {
        $sz = $iconSizes[$i]
        [byte[]]$bytes = $pngPayloads[$i]
        $dimByte = if ($sz -ge 256) { [Byte]0 } else { [Byte]$sz }
        $bw.Write($dimByte)
        $bw.Write($dimByte)
        $bw.Write([Byte]0)
        $bw.Write([Byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$bytes.Length)
        $bw.Write([UInt32]$offset)
        $offset += $bytes.Length
    }

    $bw.Flush()

    # Write exact raw PNG bytes directly to MemoryStream (avoids BinaryWriter.Write(string) coercion)
    for ($i = 0; $i -lt $pngPayloads.Count; $i++) {
        [byte[]]$bytes = $pngPayloads[$i]
        $icoMs.Write($bytes, 0, $bytes.Length)
    }

    if ($icoMs.Length -ne $offset) {
        throw "Generated clementine.ico size mismatch (expected $offset bytes, got $($icoMs.Length) bytes)."
    }

    [System.IO.File]::WriteAllBytes($iconPath, $icoMs.ToArray())
}
finally {
    $bw.Dispose()
    $icoMs.Dispose()
}

# 2. Publish single-file executable into dist\Clementine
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

# 3. Create portable engines folder skeleton & copy notices/portable marker
$engines = @("ffmpeg", "imagemagick", "qpdf", "ghostscript", "exiftool", "pandoc", "7zip")
foreach ($e in $engines) {
    New-Item -ItemType Directory -Force -Path (Join-Path $outDir "engines\$e") | Out-Null
}

$noticesSrc = Join-Path $PSScriptRoot "THIRD_PARTY_NOTICES.txt"
if (Test-Path $noticesSrc) {
    Copy-Item $noticesSrc (Join-Path $outDir "THIRD_PARTY_NOTICES.txt") -Force
}

Set-Content -Path (Join-Path $outDir "portable.txt") -Value "Portable mode enabled: settings, history, and logs are stored in this folder." -Encoding UTF8

$exe = Get-Item (Join-Path $outDir "Clementine.exe")
$sizeMb = [Math]::Round($exe.Length / 1MB, 2)
Write-Host ""
Write-Host "Build complete! (v$Version | Self-Contained: $scFlag)" -ForegroundColor Green
Write-Host "Executable : $($exe.FullName) ($sizeMb MB)"
Write-Host "Package Dir: $outDir"