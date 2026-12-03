using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Path = System.IO.Path;

namespace Clementine;

public enum VideoEditTab { TrimSplit, Crop }

public sealed record VideoMetadata(
    double DurationSeconds,
    int Width,
    int Height,
    int RotationCw = 0,
    int CodedWidth = 0,
    int CodedHeight = 0,
    bool HasProbedDimensions = false,
    string AudioCodec = "");

public sealed record VideoSegment(double StartSeconds, double EndSeconds);

public sealed record VideoEditSpec(
    IReadOnlyList<VideoSegment> Segments,
    Rect NormalizedCrop,
    bool HasCrop,
    bool FastStreamCopy,
    int SourceWidth,
    int SourceHeight,
    string OutputSuffix = "_trimmed",
    int UserRotationCw = 0,
    VideoExportPresetId VideoPreset = VideoExportPresetId.FastCopy,
    AudioEncoderId AudioEncoder = AudioEncoderId.Auto,
    string SourceAudioCodec = "")
{
    public bool HasRotation => ((UserRotationCw % 360) + 360) % 360 != 0;
}

public static class VideoEditProcessor
{
    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled);

    private static readonly Regex ResolutionRegex = new(
        @"Video:.*?,\s*(\d{2,5})x(\d{2,5})(?:\s|,|\[|$)",
        RegexOptions.Compiled);

    private static readonly Regex AudioCodecRegex = new(
        @"Audio:\s*([a-zA-Z0-9_]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Matches both FFmpeg 7+ ("Display Matrix:") and older ("displaymatrix:")
    private static readonly Regex DisplayMatrixRegex = new(
        @"display\s*matrix:\s*rotation\s+of\s+([+-]?\d+(?:\.\d+)?)\s+degrees",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LegacyRotateRegex = new(
        @"^\s*rotate\s*:\s*([+-]?\d+(?:\.\d+)?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    public static async Task<VideoMetadata> ProbeAsync(string videoPath, CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Find(EngineKind.Ffmpeg);
        if (ffmpeg == null) return new VideoMetadata(0, 1280, 720, 0, 1280, 720, false, "");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);

        using var proc = Process.Start(psi);
        if (proc == null) return new VideoMetadata(0, 1280, 720, 0, 1280, 720, false, "");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        try { await proc.WaitForExitAsync(ct); } catch { }
        await Task.WhenAll(outTask, errTask);
        string stderr = errTask.Result;

        double duration = 0;
        var durMatch = DurationRegex.Match(stderr);
        if (durMatch.Success)
        {
            double h = double.Parse(durMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            double m = double.Parse(durMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            double s = double.Parse(durMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            duration = h * 3600.0 + m * 60.0 + s;
        }

        string videoBlock = ExtractPrimaryVideoStreamBlock(stderr);
        string parseTarget = string.IsNullOrEmpty(videoBlock) ? stderr : videoBlock;

        int codedW = 1280, codedH = 720;
        bool hasProbedDims = false;
        var resMatch = ResolutionRegex.Match(parseTarget);
        if (resMatch.Success &&
            int.TryParse(resMatch.Groups[1].Value, out int parsedW) &&
            int.TryParse(resMatch.Groups[2].Value, out int parsedH) &&
            parsedW > 0 && parsedH > 0)
        {
            codedW = parsedW;
            codedH = parsedH;
            hasProbedDims = true;
        }

        int rotationCw = ParseRotationCw(parseTarget);
        if (rotationCw == 0 && !ReferenceEquals(parseTarget, stderr))
        {
            rotationCw = ParseRotationCw(stderr);
        }

        string audioCodec = string.Empty;
        var audioMatch = AudioCodecRegex.Match(stderr);
        if (audioMatch.Success)
        {
            audioCodec = audioMatch.Groups[1].Value.Trim().ToLowerInvariant();
        }

        codedW = Math.Max(2, codedW);
        codedH = Math.Max(2, codedH);

        int displayW = rotationCw is 90 or 270 ? codedH : codedW;
        int displayH = rotationCw is 90 or 270 ? codedW : codedH;

        return new VideoMetadata(duration, displayW, displayH, rotationCw, codedW, codedH, hasProbedDims, audioCodec);
    }

    private static string ExtractPrimaryVideoStreamBlock(string stderr)
    {
        var matches = Regex.Matches(stderr, @"(?m)^\s*Stream #\d+:\d+.*$");
        for (int i = 0; i < matches.Count; i++)
        {
            string header = matches[i].Value;
            if (!header.Contains("Video:", StringComparison.OrdinalIgnoreCase)) continue;
            if (header.Contains("(attached pic)", StringComparison.OrdinalIgnoreCase)) continue;

            int start = matches[i].Index;
            int end = i + 1 < matches.Count ? matches[i + 1].Index : stderr.Length;
            return stderr.Substring(start, end - start);
        }
        return string.Empty;
    }

    private static int ParseRotationCw(string text)
    {
        var dmMatch = DisplayMatrixRegex.Match(text);
        if (dmMatch.Success && double.TryParse(dmMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ccwAngle))
        {
            return NormalizeRightAngle(-ccwAngle);
        }

        var legMatch = LegacyRotateRegex.Match(text);
        if (legMatch.Success && double.TryParse(legMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double cwAngle))
        {
            return NormalizeRightAngle(cwAngle);
        }

        return 0;
    }

    private static int NormalizeRightAngle(double degrees)
    {
        int snapped = ((int)Math.Round(degrees / 90.0) * 90) % 360;
        if (snapped < 0) snapped += 360;
        return snapped;
    }

    public static async Task<BitmapImage?> ExtractFrameAsync(
        string videoPath,
        double seconds,
        AppSettings settings,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Find(EngineKind.Ffmpeg);
        if (ffmpeg == null) return null;

        string tempPng = Path.Combine(Path.GetTempPath(), $"clementine_vframe_{Guid.NewGuid():N}.png");
        try
        {
            string ts = Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture);
            var args = new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-ss", ts,
                "-i", videoPath,
                "-frames:v", "1",
                "-vf", "scale='min(960,iw)':-2",
                tempPng
            };

            var res = await ProcessRunner.RunAsync(ffmpeg, args, settings, ct);
            if (res.ExitCode != 0 || !File.Exists(tempPng)) return null;

            var bytes = await File.ReadAllBytesAsync(tempPng, ct);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    public static Rect TransformNormalizedCrop(Rect r, int deltaCw)
    {
        int step = ((deltaCw % 360) + 360) % 360;
        if (step == 0) return r;

        Point TransformPt(Point p) => step switch
        {
            90  => new Point(1.0 - p.Y, p.X),
            180 => new Point(1.0 - p.X, 1.0 - p.Y),
            270 => new Point(p.Y, 1.0 - p.X),
            _   => p
        };

        var p1 = TransformPt(new Point(r.Left, r.Top));
        var p2 = TransformPt(new Point(r.Right, r.Bottom));
        double minX = Math.Clamp(Math.Min(p1.X, p2.X), 0, 1);
        double minY = Math.Clamp(Math.Min(p1.Y, p2.Y), 0, 1);
        double maxX = Math.Clamp(Math.Max(p1.X, p2.X), 0, 1);
        double maxY = Math.Clamp(Math.Max(p1.Y, p2.Y), 0, 1);
        return new Rect(minX, minY, Math.Max(0.01, maxX - minX), Math.Max(0.01, maxY - minY));
    }

    public static (int X, int Y, int W, int H) ComputeEvenCropPixels(Rect normCrop, int srcW, int srcH)
    {
        int x = Math.Clamp((int)Math.Round(normCrop.X * srcW), 0, Math.Max(0, srcW - 2));
        int y = Math.Clamp((int)Math.Round(normCrop.Y * srcH), 0, Math.Max(0, srcH - 2));
        int w = Math.Clamp((int)Math.Round(normCrop.Width * srcW), 2, srcW - x);
        int h = Math.Clamp((int)Math.Round(normCrop.Height * srcH), 2, srcH - y);

        w = Math.Max(2, (w / 2) * 2);
        h = Math.Max(2, (h / 2) * 2);
        if (x + w > srcW) x = Math.Max(0, srcW - w);
        if (y + h > srcH) y = Math.Max(0, srcH - h);

        return (x, y, w, h);
    }

    public static string ResolveOutputExtension(string inputPath, VideoEditSpec spec)
    {
        var preset = MediaExportPresets.GetVideoPreset(spec.VideoPreset);
        if (!string.IsNullOrEmpty(preset.FixedExtension))
            return preset.FixedExtension;

        var rawExt = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        if (spec.HasCrop || spec.HasRotation)
            return rawExt is "mp4" or "mov" or "mkv" ? rawExt : "mp4";

        return string.IsNullOrWhiteSpace(rawExt) ? "mp4" : rawExt;
    }

    public static string? BuildVideoFilter(VideoEditSpec spec)
    {
        var filters = new List<string>();
        int rot = ((spec.UserRotationCw % 360) + 360) % 360;

        if (rot == 90)
            filters.Add("transpose=1");
        else if (rot == 180)
            filters.Add("hflip,vflip");
        else if (rot == 270)
            filters.Add("transpose=2");

        if (spec.HasCrop)
        {
            var (cx, cy, cw, ch) = ComputeEvenCropPixels(spec.NormalizedCrop, spec.SourceWidth, spec.SourceHeight);
            filters.Add($"crop={cw}:{ch}:{cx}:{cy}");
        }

        return filters.Count > 0 ? string.Join(",", filters) : null;
    }

    public static async Task<string> ExportSegmentAsync(
        string inputPath,
        string outPath,
        VideoEditSpec spec,
        VideoSegment seg,
        AppSettings settings,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var outExt = Path.GetExtension(outPath).TrimStart('.').ToLowerInvariant();

        string startStr = Math.Max(0, seg.StartSeconds).ToString("0.###", CultureInfo.InvariantCulture);
        string durStr = Math.Max(0.05, seg.EndSeconds - seg.StartSeconds).ToString("0.###", CultureInfo.InvariantCulture);

        string? vf = BuildVideoFilter(spec);
        bool canCopyVideo = spec.VideoPreset == VideoExportPresetId.FastCopy && vf == null;
        var effectiveVideoPreset = canCopyVideo
            ? MediaExportPresets.GetVideoPreset(VideoExportPresetId.FastCopy)
            : (spec.VideoPreset == VideoExportPresetId.FastCopy
                ? MediaExportPresets.GetVideoPreset(VideoExportPresetId.Mp4H264)
                : MediaExportPresets.GetVideoPreset(spec.VideoPreset));

        // Probe audio codec if caller did not supply one (prevents ipcm-in-MP4 on WMP)
        string srcAudioCodec = spec.SourceAudioCodec;
        if (string.IsNullOrEmpty(srcAudioCodec) && canCopyVideo && spec.AudioEncoder == AudioEncoderId.Auto)
        {
            srcAudioCodec = (await ProbeAsync(inputPath, ct)).AudioCodec;
        }

        List<string> BuildArgs(bool forceAacFallback)
        {
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-ss", startStr,
                "-i", inputPath,
                "-t", durStr,
                "-map", "0:v:0",
                "-map", "0:a?"
            };

            if (vf != null)
            {
                args.AddRange(["-vf", vf]);
            }

            // Video encoder arguments
            if (canCopyVideo)
            {
                args.AddRange(["-c:v", "copy", "-avoid_negative_ts", "make_zero"]);
            }
            else
            {
                args.AddRange(effectiveVideoPreset.VideoArgs);
            }

            // Audio encoder arguments
            if (forceAacFallback)
            {
                args.AddRange(["-c:a", "aac", "-b:a", "256k"]);
            }
            else if (spec.AudioEncoder != AudioEncoderId.Auto)
            {
                args.AddRange(MediaExportPresets.GetAudioEncoderArgs(spec.AudioEncoder, outExt));
            }
            else if (canCopyVideo)
            {
                // Auto under FastCopy: copy audio unless MP4 + PCM/incompatible codec (prevents ipcm error in WMP)
                bool needsSafeMp4Audio = outExt is "mp4" or "m4v" && MediaExportPresets.IsMp4IncompatibleAudio(srcAudioCodec);
                if (needsSafeMp4Audio)
                    args.AddRange(["-c:a", "aac", "-b:a", "256k"]);
                else
                    args.AddRange(["-c:a", "copy"]);
            }
            else
            {
                args.AddRange(MediaExportPresets.GetAudioEncoderArgs(effectiveVideoPreset.DefaultAudioEncoder, outExt));
            }

            if (outExt is "mp4" or "mov" or "m4v" && (!canCopyVideo || effectiveVideoPreset.UseFastStart))
            {
                args.AddRange(["-movflags", "+faststart"]);
            }

            args.Add(outPath);
            return args;
        }

        var res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(forceAacFallback: false), settings, ct);

        if ((res.ExitCode != 0 || !File.Exists(outPath)) && canCopyVideo && spec.AudioEncoder == AudioEncoderId.Auto)
        {
            res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(forceAacFallback: true), settings, ct);
        }

        if (res.ExitCode != 0 || !File.Exists(outPath))
            throw new InvalidOperationException($"FFmpeg failed to export video segment (exit code {res.ExitCode}).");

        return outPath;
    }

    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }
}