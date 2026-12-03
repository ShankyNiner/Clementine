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
    public static async Task<string?> DecodeFileAsync(string imagePath, AppSettings settings, CancellationToken ct)
    {
        var direct = TryDecodeNative(imagePath);
        if (direct != null) return direct;

        // Fallback via ImageMagick for HEIC / WebP / SVG
        var magick = EngineLocator.Find(EngineKind.ImageMagick);
        if (magick == null) return null;

        var tempPng = Path.Combine(Path.GetTempPath(), $"clementine_qr_{Guid.NewGuid():N}.png");
        try
        {
            var res = await ProcessRunner.RunAsync(magick, [imagePath, "-auto-orient", tempPng], settings, ct);
            if (res.ExitCode == 0 && File.Exists(tempPng))
            {
                return TryDecodeNative(tempPng);
            }
            return null;
        }
        finally
        {
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }

    private static string? TryDecodeNative(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);

            var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
            var reader = new BarcodeReaderGeneric
            {
                AutoRotate = true,
                Options = new DecodingOptions
                {
                    TryHarder = true,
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