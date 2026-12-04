// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// PhotoEditEngine.cs is the "darkroom" behind Photo Studio.
//
// While PhotoEditorWindow.xaml.cs handles your mouse clicks and sliders, this
// file does all the real pixel math. Both for the fast live preview AND for
// rendering your final full-resolution saved image:
//
//   1. Loading & EXIF Auto-Rotation: 
//		  Opens PNG/JPG/BMP/TIFF natively (and asks ImageMagick for help on
//        HEIC/WebP/SVG), automatically spinning sideways phone photos upright
//        using hidden EXIF tag #274.
//   2. Color & Tone Math:
//        Adjusts Brightness, Contrast, Saturation, Gamma (using a fast 256-entry
//        cheat sheet), Warmth, and Grayscale pixel-by-pixel.
//   3. Permanent Pixel-Level Redactions:
//        Truly overwrites the hidden pixels with solid black, mosaic pixel blocks,
//        or a 2-pass blur so sensitive info can NEVER be undone!
//   4. Full-Resolution Export:
//        Replays Transforms -> Color/Redactions -> vector Annotations -> Crop 
//        onto the full-size image and saves cleanly.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Path = System.IO.Path;

namespace Clementine;

// Simple multiple-choice lists for Photo Studio's tabs, transforms, drawing tools, and redaction styles
public enum PhotoEditTab { Crop, Adjust, Annotate, Redact }
public enum ImageTransformOp { Rotate90Cw, Rotate90Ccw, FlipH, FlipV }
public enum AnnotationKind { Pen, Arrow, Rect, Text }
public enum RedactionKind { Blackout, Pixelate, Blur }

/// <summary>Holds the 6 color/tone slider positions from the Adjust tab.</summary>
public sealed record PhotoAdjustments(
    double Brightness = 0,   // -100 .. +100
    double Contrast = 0,     // -100 .. +100
    double Saturation = 0,   // -100 .. +100
    double Gamma = 1.0,      // 0.30 .. 2.50 (1.0 = unchanged)
    double Warmth = 0,       // -100 (cool blue) .. +100 (warm orange)
    bool Grayscale = false)
{
    /// <summary>True when every slider is sitting at neutral—lets us skip pixel math completely for speed!</summary>
    public bool IsIdentity =>
        Math.Abs(Brightness) < 0.01 &&
        Math.Abs(Contrast) < 0.01 &&
        Math.Abs(Saturation) < 0.01 &&
        Math.Abs(Gamma - 1.0) < 0.01 &&
        Math.Abs(Warmth) < 0.01 &&
        !Grayscale;
}

/// <summary>One drawn markup (Pen line, Arrow, Box, or Text label) saved in 0.0..1.0 percentage coordinates.</summary>
public sealed record PhotoAnnotation(
    AnnotationKind Kind,
    string ColorHex,
    double RelativeSize,
    IReadOnlyList<Point> NormalizedPoints,
    string? Text = null);

/// <summary>One permanent privacy redaction box (Blackout, Pixelate, or Blur) in 0.0..1.0 percentage coordinates.</summary>
public sealed record PhotoRedaction(
    RedactionKind Kind,
    Rect NormalizedRect,
    double Strength = 0.025);

/// <summary>The complete "recipe card" returned by PhotoEditorWindow and executed at full resolution on save.</summary>
public sealed record PhotoEditSpec(
    IReadOnlyList<ImageTransformOp> Transforms,
    Rect NormalizedCrop,
    PhotoAdjustments Adjustments,
    IReadOnlyList<PhotoAnnotation> Annotations,
    IReadOnlyList<PhotoRedaction> Redactions,
    string OutputSuffix = "_edited");

public static class PhotoEditProcessor
{
    /// <summary>
    /// Loads a photo into memory (optionally scaled down to maxDecodeDimension for snappy previews).
    /// Tries Windows' built-in decoder first, then falls back to ImageMagick for HEIC / WebP / SVG.
    /// </summary>
    public static async Task<BitmapSource?> LoadBitmapAsync(
        string imagePath,
        int? maxDecodeDimension,
        AppSettings settings,
        CancellationToken ct)
    {
        var native = TryLoadNative(imagePath, maxDecodeDimension);
        if (native != null) return native;

        var magick = EngineLocator.Find(EngineKind.ImageMagick);
        if (magick == null) return null;

        string tempPng = Path.Combine(Path.GetTempPath(), $"clementine_photo_{Guid.NewGuid():N}.png");
        try
        {
            var args = new List<string> { imagePath, "-auto-orient" };
            if (maxDecodeDimension.HasValue)
            {
                // The ">" tells ImageMagick: "Only shrink if bigger than maxDecodeDimension; never enlarge small images!"
                args.AddRange(["-thumbnail", $"{maxDecodeDimension.Value}x{maxDecodeDimension.Value}>"]);
            }
            args.Add(tempPng);

            var res = await ProcessRunner.RunAsync(magick, args, settings, ct);
            if (res.ExitCode == 0 && File.Exists(tempPng))
            {
                return TryLoadNative(tempPng, maxDecodeDimension);
            }
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    /// <summary>
    /// Reads an image straight into a clean, locked 96-DPI BGRA32 pixel grid
    /// (4 bytes per pixel: Blue, Green, Red, Alpha) so every downstream filter works identically.
    /// Reading all bytes into a MemoryStream also prevents Windows from locking the file on disk!
    /// </summary>
    public static BitmapSource? TryLoadNative(string path, int? maxDecodeDimension)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            BitmapSource source = ApplyExifOrientation(frame);
            if (maxDecodeDimension.HasValue)
            {
                int maxSide = Math.Max(source.PixelWidth, source.PixelHeight);
                if (maxSide > maxDecodeDimension.Value)
                {
                    double scale = (double)maxDecodeDimension.Value / maxSide;
                    source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                }
            }

            var normalized = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = normalized.PixelWidth;
            int h = normalized.PixelHeight;
            int stride = w * 4;
            var pixels = new byte[stride * h];
            normalized.CopyPixels(pixels, stride, 0);

            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze(); // Freezing makes the image safe to share across background and UI threads!
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Smartphones often save portrait photos sideways and jot down a secret "Orientation" note
    /// (EXIF Tag #274, numbers 1 through 8). This reads that tag and spins/flips the image right-side up!
    /// </summary>
    public static BitmapSource ApplyExifOrientation(BitmapFrame frame)
    {
        ushort orientation = 1;
        try
        {
            if (frame.Metadata is BitmapMetadata meta)
            {
                object? raw = null;
                if (meta.ContainsQuery("/app1/ifd/{ushort=274}"))
                    raw = meta.GetQuery("/app1/ifd/{ushort=274}");
                else if (meta.ContainsQuery("/ifd/{ushort=274}"))
                    raw = meta.GetQuery("/ifd/{ushort=274}");

                if (raw != null)
                    orientation = Convert.ToUInt16(raw);
            }
        }
        catch { }

        Transform? tx = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = [new ScaleTransform(-1, 1), new RotateTransform(270)] },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = [new ScaleTransform(-1, 1), new RotateTransform(90)] },
            8 => new RotateTransform(270),
            _ => null
        };

        if (tx == null) return frame;

        var rotated = new TransformedBitmap(frame, tx);
        rotated.Freeze();
        return rotated;
    }

    /// <summary>Applies all user Rotate/Flip clicks in order and bakes them into a fresh 96-DPI BGRA32 bitmap.</summary>
    public static BitmapSource ApplyTransforms(BitmapSource source, IReadOnlyList<ImageTransformOp> ops)
    {
        if (ops.Count == 0) return source;

        BitmapSource current = source;
        foreach (var op in ops)
        {
            Transform tx = op switch
            {
                ImageTransformOp.Rotate90Cw  => new RotateTransform(90),
                ImageTransformOp.Rotate90Ccw => new RotateTransform(-90),
                ImageTransformOp.FlipH       => new ScaleTransform(-1, 1),
                ImageTransformOp.FlipV       => new ScaleTransform(1, -1),
                _                            => Transform.Identity
            };
            var transformed = new TransformedBitmap(current, tx);
            transformed.Freeze();
            current = transformed;
        }

        // Normalize into clean 96-DPI BGRA32 buffer
        var conv = new FormatConvertedBitmap(current, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth;
        int h = conv.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        conv.CopyPixels(pixels, stride, 0);

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    /// <summary>Copies pixels into a flat byte array, applies color sliders + permanent redactions, and wraps it back into a BitmapSource.</summary>
    public static BitmapSource ApplyAdjustmentsAndRedactions(
        BitmapSource orientedSource,
        PhotoAdjustments adjustments,
        IReadOnlyList<PhotoRedaction> redactions)
    {
        if (adjustments.IsIdentity && redactions.Count == 0)
            return orientedSource;

        int w = orientedSource.PixelWidth;
        int h = orientedSource.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        orientedSource.CopyPixels(pixels, stride, 0);

        if (!adjustments.IsIdentity)
        {
            ApplyColorAdjustmentsInPlace(pixels, adjustments);
        }

        foreach (var redaction in redactions)
        {
            ApplyRedactionInPlace(pixels, w, h, stride, redaction);
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    /// <summary>Moves a normalized (0..1) point to its new location after a 90° rotation or mirror flip.</summary>
    public static Point TransformNormalizedPoint(Point p, ImageTransformOp op) => op switch
    {
        ImageTransformOp.Rotate90Cw  => new Point(1.0 - p.Y, p.X),
        ImageTransformOp.Rotate90Ccw => new Point(p.Y, 1.0 - p.X),
        ImageTransformOp.FlipH       => new Point(1.0 - p.X, p.Y),
        ImageTransformOp.FlipV       => new Point(p.X, 1.0 - p.Y),
        _                            => p
    };

    /// <summary>Rotates or flips a normalized (0..1) rectangle by transforming its opposite corners.</summary>
    public static Rect TransformNormalizedRect(Rect r, ImageTransformOp op)
    {
        var p1 = TransformNormalizedPoint(new Point(r.Left, r.Top), op);
        var p2 = TransformNormalizedPoint(new Point(r.Right, r.Bottom), op);
        double minX = Math.Clamp(Math.Min(p1.X, p2.X), 0, 1);
        double minY = Math.Clamp(Math.Min(p1.Y, p2.Y), 0, 1);
        double maxX = Math.Clamp(Math.Max(p1.X, p2.X), 0, 1);
        double maxY = Math.Clamp(Math.Max(p1.Y, p2.Y), 0, 1);
        return new Rect(minX, minY, Math.Max(0.01, maxX - minX), Math.Max(0.01, maxY - minY));
    }

    /// <summary>
    /// The full-resolution export pipeline!
    /// Loads the original un-shrunk photo, replays Transforms -> Color &amp; Redactions -> Annotations -> Crop,
    /// and saves directly as PNG/JPG (or encodes WebP/HEIC/TIFF via ImageMagick).
    /// </summary>
    public static async Task<string> RenderAndSaveAsync(
        string inputPath,
        string outputPath,
        PhotoEditSpec spec,
        AppSettings settings,
        CancellationToken ct)
    {
        var fullSource = await LoadBitmapAsync(inputPath, maxDecodeDimension: null, settings, ct)
            ?? throw new InvalidOperationException($"Could not decode image: {Path.GetFileName(inputPath)}");

        ct.ThrowIfCancellationRequested();

        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        bool nativeSave = ext is "png" or "jpg" or "jpeg";
        string renderTargetPath = nativeSave
            ? outputPath
            : Path.Combine(Path.GetTempPath(), $"clementine_render_{Guid.NewGuid():N}.png");

        try
        {
            // WPF's DrawingVisual & RenderTargetBitmap require a special "STA" (Single-Threaded Apartment) thread
            await RunOnStaAsync(() =>
            {
                var oriented = ApplyTransforms(fullSource, spec.Transforms);
                var adjusted = ApplyAdjustmentsAndRedactions(oriented, spec.Adjustments, spec.Redactions);
                var annotated = RenderAnnotations(adjusted, spec.Annotations);
                var cropped = ApplyCrop(annotated, spec.NormalizedCrop);

                BitmapEncoder encoder = ext is "jpg" or "jpeg"
                    ? new JpegBitmapEncoder { QualityLevel = 92 }
                    : new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(cropped));

                using var fs = File.Create(renderTargetPath);
                encoder.Save(fs);
                return true;
            });

            ct.ThrowIfCancellationRequested();

            // For non-native formats like WebP or HEIC, let ImageMagick encode our temporary PNG into the final file
            if (!nativeSave)
            {
                var magick = EngineLocator.Find(EngineKind.ImageMagick);
                if (magick != null)
                {
                    var args = new List<string> { renderTargetPath };
                    if (ext == "webp") args.AddRange(["-quality", "88"]);
                    else if (ext == "heic") args.AddRange(["-quality", "86"]);
                    args.Add(outputPath);

                    var res = await ProcessRunner.RunAsync(magick, args, settings, ct);
                    if (res.ExitCode == 0 && File.Exists(outputPath))
                    {
                        return outputPath;
                    }
                }

                // Fallback to PNG beside the original if ImageMagick could not encode target format
                string pngFallback = Path.ChangeExtension(outputPath, ".png");
                File.Copy(renderTargetPath, pngFallback, overwrite: true);
                return pngFallback;
            }

            return outputPath;
        }
        finally
        {
            if (!nativeSave)
            {
                try { if (File.Exists(renderTargetPath)) File.Delete(renderTargetPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Stamps every Pen line, Box, Arrow, and Text badge cleanly onto the full-resolution photo
    /// using WPF's DrawingVisual vector renderer so lines stay razor-sharp at any resolution!
    /// </summary>
    private static BitmapSource RenderAnnotations(BitmapSource baseBitmap, IReadOnlyList<PhotoAnnotation> annotations)
    {
        if (annotations.Count == 0) return baseBitmap;

        int w = baseBitmap.PixelWidth;
        int h = baseBitmap.PixelHeight;
        double minDim = Math.Min(w, h);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(baseBitmap, new Rect(0, 0, w, h));

            foreach (var ann in annotations)
            {
                var color = (Color)ColorConverter.ConvertFromString(ann.ColorHex);
                var brush = new SolidColorBrush(color);
                brush.Freeze();

                double thickness = Math.Max(2.0, ann.RelativeSize * minDim);
                var pen = new Pen(brush, thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                pen.Freeze();

                if (ann.Kind == AnnotationKind.Pen && ann.NormalizedPoints.Count >= 2)
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        var first = ann.NormalizedPoints[0];
                        ctx.BeginFigure(new Point(first.X * w, first.Y * h), isFilled: false, isClosed: false);
                        for (int i = 1; i < ann.NormalizedPoints.Count; i++)
                        {
                            var pt = ann.NormalizedPoints[i];
                            ctx.LineTo(new Point(pt.X * w, pt.Y * h), isStroked: true, isSmoothJoin: true);
                        }
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, pen, geo);
                }
                else if (ann.Kind == AnnotationKind.Rect && ann.NormalizedPoints.Count >= 2)
                {
                    var a = ann.NormalizedPoints[0];
                    var b = ann.NormalizedPoints[^1];
                    var rect = new Rect(
                        new Point(a.X * w, a.Y * h),
                        new Point(b.X * w, b.Y * h));
                    dc.DrawRectangle(null, pen, rect);
                }
                else if (ann.Kind == AnnotationKind.Arrow && ann.NormalizedPoints.Count >= 2)
                {
                    var p1 = new Point(ann.NormalizedPoints[0].X * w, ann.NormalizedPoints[0].Y * h);
                    var p2 = new Point(ann.NormalizedPoints[^1].X * w, ann.NormalizedPoints[^1].Y * h);
                    dc.DrawLine(pen, p1, p2);

                    var vec = p2 - p1;
                    if (vec.Length > 1.0)
                    {
                        vec.Normalize();
                        double headLen = Math.Max(14.0, thickness * 4.2);
                        double angle = Math.PI / 6.5;
                        Vector left = RotateVec(-vec, angle) * headLen;
                        Vector right = RotateVec(-vec, -angle) * headLen;

                        dc.DrawLine(pen, p2, p2 + left);
                        dc.DrawLine(pen, p2, p2 + right);
                    }
                }
                else if (ann.Kind == AnnotationKind.Text && ann.NormalizedPoints.Count >= 1 && !string.IsNullOrWhiteSpace(ann.Text))
                {
                    var pt = new Point(ann.NormalizedPoints[0].X * w, ann.NormalizedPoints[0].Y * h);
                    double fontSize = Math.Max(16.0, ann.RelativeSize * minDim * 4.5);

                    var ft = new FormattedText(
                        ann.Text,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                        fontSize,
                        brush,
                        pixelsPerDip: 1.0);

                    double padX = fontSize * 0.35;
                    double padY = fontSize * 0.18;
                    var bgBrush = new SolidColorBrush(Color.FromArgb(190, 14, 17, 23));
                    bgBrush.Freeze();

                    var bgRect = new Rect(pt.X - padX, pt.Y - padY, ft.Width + padX * 2, ft.Height + padY * 2);
                    dc.DrawRoundedRectangle(bgBrush, null, bgRect, fontSize * 0.2, fontSize * 0.2);
                    dc.DrawText(ft, pt);
                }
            }
        }

        // Flatten our vector drawing + photo into a finished bitmap
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>Slices out the selected normalized rectangle from the bitmap (skipped if crop is still 100% full frame).</summary>
    private static BitmapSource ApplyCrop(BitmapSource source, Rect normalizedCrop)
    {
        if (normalizedCrop.X <= 0.001 && normalizedCrop.Y <= 0.001 &&
            normalizedCrop.Width >= 0.999 && normalizedCrop.Height >= 0.999)
        {
            return source;
        }

        int w = source.PixelWidth;
        int h = source.PixelHeight;
        int cx = Math.Clamp((int)Math.Round(normalizedCrop.X * w), 0, Math.Max(0, w - 1));
        int cy = Math.Clamp((int)Math.Round(normalizedCrop.Y * h), 0, Math.Max(0, h - 1));
        int cw = Math.Clamp((int)Math.Round(normalizedCrop.Width * w), 1, w - cx);
        int ch = Math.Clamp((int)Math.Round(normalizedCrop.Height * h), 1, h - cy);

        var cropped = new CroppedBitmap(source, new Int32Rect(cx, cy, cw, ch));
        cropped.Freeze();
        return cropped;
    }

    /// <summary>
    /// Walks through every pixel (4 bytes at a time: Blue, Green, Red, Alpha) and tweaks its colors:
    ///   - Gamma LUT: Pre-calculates all 256 possible power-curve answers once so we never call slow Math.Pow millions of times!
    ///   - Contrast &amp; Brightness: Stretches colors away from middle gray (128) and shifts them brighter/darker.
    ///   - Warmth: Boosts Red while cooling Blue (or vice versa for cool tones).
    ///   - Saturation / Grayscale: Uses human-eye luminance weights (29.9% Red, 58.7% Green, 11.4% Blue).
    /// </summary>
    private static void ApplyColorAdjustmentsInPlace(byte[] pixels, PhotoAdjustments adj)
    {
        double brightnessAdd = adj.Brightness * 1.5;
        double cVal = Math.Clamp(adj.Contrast * 2.55, -250.0, 250.0);
        double contrastFactor = (259.0 * (cVal + 255.0)) / (255.0 * (259.0 - cVal));
        double satFactor = 1.0 + adj.Saturation / 100.0;
        double warmShift = adj.Warmth * 0.55;
        bool useGamma = Math.Abs(adj.Gamma - 1.0) >= 0.01;
        double invGamma = 1.0 / Math.Clamp(adj.Gamma, 0.25, 3.0);

        byte[]? gammaLut = null;
        if (useGamma)
        {
            gammaLut = new byte[256];
            for (int i = 0; i < 256; i++)
                gammaLut[i] = (byte)Math.Clamp((int)Math.Round(255.0 * Math.Pow(i / 255.0, invGamma)), 0, 255);
        }

        for (int i = 0; i < pixels.Length; i += 4)
        {
            double b = pixels[i];
            double g = pixels[i + 1];
            double r = pixels[i + 2];

            if (gammaLut != null)
            {
                b = gammaLut[(int)b];
                g = gammaLut[(int)g];
                r = gammaLut[(int)r];
            }

            // Brightness, contrast & warmth
            r = (r - 128.0) * contrastFactor + 128.0 + brightnessAdd + warmShift;
            g = (g - 128.0) * contrastFactor + 128.0 + brightnessAdd;
            b = (b - 128.0) * contrastFactor + 128.0 + brightnessAdd - warmShift;

            // Saturation or Black & White Grayscale
            if (adj.Grayscale)
            {
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                r = g = b = lum;
            }
            else if (Math.Abs(adj.Saturation) >= 0.01)
            {
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                r = lum + (r - lum) * satFactor;
                g = lum + (g - lum) * satFactor;
                b = lum + (b - lum) * satFactor;
            }

            pixels[i]     = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
            pixels[i + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
            pixels[i + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
        }
    }

    /// <summary>
    /// Permanently destroys sensitive image pixels inside a redaction box:
    ///   - Blackout: Paints every pixel solid black (0, 0, 0, 255).
    ///   - Pixelate: Divides the box into chunky square tiles and fills each tile with its average color.
    ///   - Blur:     Runs a fast 2-pass "separable box blur" (averages left-to-right, then top-to-bottom, twice!)
    ///               which smears pixels smoothly without taking forever on large photos.
    /// </summary>
    private static void ApplyRedactionInPlace(byte[] pixels, int w, int h, int stride, PhotoRedaction redaction)
    {
        int x0 = Math.Clamp((int)Math.Floor(redaction.NormalizedRect.Left * w), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Floor(redaction.NormalizedRect.Top * h), 0, h - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(redaction.NormalizedRect.Right * w), x0 + 1, w);
        int y1 = Math.Clamp((int)Math.Ceiling(redaction.NormalizedRect.Bottom * h), y0 + 1, h);

        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        // Style 1: Solid Blackout
        if (redaction.Kind == RedactionKind.Blackout)
        {
            for (int y = y0; y < y1; y++)
            {
                int row = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int idx = row + x * 4;
                    pixels[idx] = 0;
                    pixels[idx + 1] = 0;
                    pixels[idx + 2] = 0;
                    pixels[idx + 3] = 255;
                }
            }
            return;
        }

        // Style 2: Pixelate / Mosaic
        if (redaction.Kind == RedactionKind.Pixelate)
        {
            int block = Math.Max(8, (int)Math.Round(Math.Min(w, h) * redaction.Strength));
            for (int by = y0; by < y1; by += block)
            {
                int byEnd = Math.Min(by + block, y1);
                for (int bx = x0; bx < x1; bx += block)
                {
                    int bxEnd = Math.Min(bx + block, x1);
                    long sumB = 0, sumG = 0, sumR = 0, count = 0;

                    for (int y = by; y < byEnd; y++)
                    {
                        int row = y * stride;
                        for (int x = bx; x < bxEnd; x++)
                        {
                            int idx = row + x * 4;
                            sumB += pixels[idx];
                            sumG += pixels[idx + 1];
                            sumR += pixels[idx + 2];
                            count++;
                        }
                    }

                    byte avgB = (byte)(sumB / count);
                    byte avgG = (byte)(sumG / count);
                    byte avgR = (byte)(sumR / count);

                    for (int y = by; y < byEnd; y++)
                    {
                        int row = y * stride;
                        for (int x = bx; x < bxEnd; x++)
                        {
                            int idx = row + x * 4;
                            pixels[idx] = avgB;
                            pixels[idx + 1] = avgG;
                            pixels[idx + 2] = avgR;
                        }
                    }
                }
            }
            return;
        }

        // Style 3: Heavy Blur (fast 2-pass separable box blur on just the selected rectangle)
        int radius = Math.Max(6, (int)Math.Round(Math.Min(w, h) * redaction.Strength * 0.8));
        var region = new byte[rw * rh * 4];
        var temp = new byte[rw * rh * 4];

        // Copy out just the redacted box so we can blur it quickly in isolation
        for (int y = 0; y < rh; y++)
            Buffer.BlockCopy(pixels, (y0 + y) * stride + x0 * 4, region, y * rw * 4, rw * 4);

        for (int pass = 0; pass < 2; pass++)
        {
            // Horizontal pass (smears neighbors left & right)
            for (int y = 0; y < rh; y++)
            {
                int rowOff = y * rw * 4;
                for (int x = 0; x < rw; x++)
                {
                    int k0 = Math.Max(0, x - radius);
                    int k1 = Math.Min(rw - 1, x + radius);
                    int cnt = k1 - k0 + 1;
                    int sB = 0, sG = 0, sR = 0;
                    for (int k = k0; k <= k1; k++)
                    {
                        int idx = rowOff + k * 4;
                        sB += region[idx];
                        sG += region[idx + 1];
                        sR += region[idx + 2];
                    }
                    int dst = rowOff + x * 4;
                    temp[dst] = (byte)(sB / cnt);
                    temp[dst + 1] = (byte)(sG / cnt);
                    temp[dst + 2] = (byte)(sR / cnt);
                    temp[dst + 3] = region[dst + 3];
                }
            }

            // Vertical pass (smears neighbors up & down)
            for (int x = 0; x < rw; x++)
            {
                for (int y = 0; y < rh; y++)
                {
                    int k0 = Math.Max(0, y - radius);
                    int k1 = Math.Min(rh - 1, y + radius);
                    int cnt = k1 - k0 + 1;
                    int sB = 0, sG = 0, sR = 0;
                    for (int k = k0; k <= k1; k++)
                    {
                        int idx = (k * rw + x) * 4;
                        sB += temp[idx];
                        sG += temp[idx + 1];
                        sR += temp[idx + 2];
                    }
                    int dst = (y * rw + x) * 4;
                    region[dst] = (byte)(sB / cnt);
                    region[dst + 1] = (byte)(sG / cnt);
                    region[dst + 2] = (byte)(sR / cnt);
                    region[dst + 3] = temp[dst + 3];
                }
            }
        }

        // Copy the permanently blurred pixels back into the main photo buffer
        for (int y = 0; y < rh; y++)
            Buffer.BlockCopy(region, y * rw * 4, pixels, (y0 + y) * stride + x0 * 4, rw * 4);
    }

    /// <summary>Rotates a 2D direction vector by an angle in radians (used to angle the two arrowhead wings).</summary>
    private static Vector RotateVec(Vector v, double radians)
    {
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        return new Vector(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    /// <summary>
    /// Runs a piece of WPF drawing code on a dedicated background "STA" thread
    /// (Single-Threaded Apartment — required by Windows for WPF graphics rendering)
    /// so exporting a huge photo never freezes the main UI!
    /// </summary>
    private static Task<T> RunOnStaAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}