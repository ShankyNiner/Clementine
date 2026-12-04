// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// QRReaderService.cs is Clementine's built-in barcode/QR scanner.
//
// When you drag an image onto the "Read QR" slice in Tools Mode:
//
//   1. First, it tries reading the image directly in memory using Windows' native
//      image decoder + ZXing.Net (super fast for PNG, JPG, BMP, GIF, TIFF).
//   2. If Windows doesn't understand the file format (like Apple HEIC, WebP, or SVG),
//      it quietly asks ImageMagick to convert a quick temporary PNG copy, scans
//      that copy, and deletes the temporary file right afterward.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;

namespace Clementine;

public static class QrReaderService
{
    /// <summary>
    /// Scans an image file for a QR code and returns the hidden text/URL inside it
    /// (or null if no QR code was found).
    /// </summary>
    public static async Task<string?> DecodeFileAsync(string imagePath, AppSettings settings, CancellationToken ct)
    {
        // Fast path: try decoding directly with Windows' built-in image reader
        var direct = TryDecodeNative(imagePath);
        if (direct != null) return direct;

        // Fallback via ImageMagick for modern/vector formats Windows can't always open natively (HEIC / WebP / SVG)
        var magick = EngineLocator.Find(EngineKind.ImageMagick);
        if (magick == null) return null;

        var tempPng = Path.Combine(Path.GetTempPath(), $"clementine_qr_{Guid.NewGuid():N}.png");
        try
        {
            // "-auto-orient" fixes sideways phone photos before scanning
            var res = await ProcessRunner.RunAsync(magick, [imagePath, "-auto-orient", tempPng], settings, ct);
            if (res.ExitCode == 0 && File.Exists(tempPng))
            {
                return TryDecodeNative(tempPng);
            }
            return null;
        }
        finally
        {
            // Always clean up our temporary PNG file—even if scanning threw an error or was canceled
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }

    /// <summary>
    /// Opens an image, converts every pixel into a simple grid of Blue-Green-Red-Alpha bytes (BGRA32),
    /// and hands that pixel grid to ZXing.Net to locate and read any QR code (even rotated ones!).
    /// </summary>
    private static string? TryDecodeNative(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            // Standardize the image to 4 bytes per pixel (Blue, Green, Red, Alpha) so ZXing always knows how to read it
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4; // Number of bytes in one horizontal row of pixels (width * 4 bytes/pixel)
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);

            // Feed the raw pixel array into ZXing's QR scanner
            var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
            var reader = new BarcodeReaderGeneric
            {
                AutoRotate = true, // Automatically try 90° / 180° / 270° rotations if the QR code is sideways
                Options = new DecodingOptions
                {
                    TryHarder = true, // Spend a few extra milliseconds to decode blurry or low-contrast QR codes
                    PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE }
                }
            };

            return reader.Decode(source)?.Text;
        }
        catch
        {
            return null;
        }
    }
}