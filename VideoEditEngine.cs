// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// VideoEditEngine.cs uses FFMPEG to apply edits made by users in Video Studio.
//
// It does all the heavy lifting and exporting:
//
//   1. Probing (ProbeAsync):
//		  Peeks inside any video to learn its duration, width/height, audio codec,
//		  AND whether a smartphone recorded it sideways with a hidden rotation
//		  matrix (so display width & height are flipped).
//   2. Frame Extraction (ExtractFrameAsync):
//		  Grabs a single PNG snapshot at any timestamp whenever Windows' native
//		  MediaElement can't play a rare codec.
//   3. Even-Pixel Crop Math (ComputeEvenCropPixels):
//		  H.264/HEVC encoders refuse odd dimensions like 1081x719, so we round
//		  crop boxes neatly to even pixels.
//   4. Smart Segment Export (ExportSegmentAsync):
//		  Uses fast lossless stream copying ("-c:v copy") whenever possible,
//		  automatically falls back to AAC audio if an MP4 contains
//		  Windows-unfriendly PCM audio, and builds FFmpeg transpose/crop filter
//		  chains whenever you rotate or crop.
// =============================================================================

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

/// <summary>Technical facts FFmpeg discovered about a video file before opening Video Studio.</summary>
public sealed record VideoMetadata(
    double DurationSeconds,
    int Width,                       // Upright display width (swapped if RotationCw is 90° or 270°)
    int Height,                      // Upright display height
    int RotationCw = 0,              // Hidden clockwise phone rotation tag (0, 90, 180, or 270)
    int CodedWidth = 0,              // Raw stored sensor width before rotation
    int CodedHeight = 0,             // Raw stored sensor height before rotation
    bool HasProbedDimensions = false,
    string AudioCodec = "");         // e.g. "aac", "mp3", "pcm_s16le", "opus"

/// <summary>One start-to-end clip slice (in seconds) that will be exported as its own video file.</summary>
public sealed record VideoSegment(double StartSeconds, double EndSeconds);

/// <summary>The complete video editing recipe passed from VideoEditorWindow to ConversionService.</summary>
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
    // -------------------------------------------------------------------------
    // REGEX DETECTIVES (PATTERN FINDERS)
    // When we run "ffmpeg -i video.mp4", FFmpeg prints a summary of every track
    // to stderr. These 5 patterns pull out the exact numbers we need!
    // -------------------------------------------------------------------------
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

    /// <summary>
    /// Runs a quick hidden "ffmpeg -i" inspection to read duration, display width/height,
    /// phone rotation angle, and audio codec without touching or modifying the video.
    /// </summary>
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

        // Focus specifically on the primary video track (ignoring thumbnail cover art streams!)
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

        // If rotated 90° or 270°, swap width and height so the preview matches how the video actually looks!
        int displayW = rotationCw is 90 or 270 ? codedH : codedW;
        int displayH = rotationCw is 90 or 270 ? codedW : codedH;

        return new VideoMetadata(duration, displayW, displayH, rotationCw, codedW, codedH, hasProbedDims, audioCodec);
    }

    /// <summary>Extracts only the text lines belonging to the main Video stream (skipping embedded cover-art pictures).</summary>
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

    /// <summary>
    /// Reads rotation metadata in clockwise degrees (0, 90, 180, or 270).
    /// Note: FFmpeg's Display Matrix reports counter-clockwise angles, so we negate it ("-ccwAngle") to convert to clockwise!
    /// </summary>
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

    /// <summary>Snaps any rotation angle cleanly to the nearest 90° step (0, 90, 180, or 270).</summary>
    private static int NormalizeRightAngle(double degrees)
    {
        int snapped = ((int)Math.Round(degrees / 90.0) * 90) % 360;
        if (snapped < 0) snapped += 360;
        return snapped;
    }

    /// <summary>Grabs one fast scaled preview frame (max 960px wide) at "seconds" for FFmpeg fallback scrubbing.</summary>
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

    /// <summary>Rotates the normalized (0..1) crop box along with the video whenever the user clicks Rotate L / Rotate R.</summary>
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

    /// <summary>
    /// Converts a percentage crop box into exact pixel coordinates (X, Y, W, H), rounding Width and Height
    /// down to even numbers ("(w / 2) * 2") because H.264/yuv420p video encoders require even dimensions!
    /// </summary>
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

    /// <summary>Picks the right output file extension based on the chosen video preset and whether edits require re-encoding.</summary>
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

    /// <summary>
    /// Builds the FFmpeg "-vf" video filter chain for user rotation and/or cropping:
    ///   - 90° clockwise         -> "transpose=1"
    ///   - 180° upside down      -> "hflip,vflip"
    ///   - 270° (90° counter-cw) -> "transpose=2"
    ///   - Crop box              -> "crop=W:H:X:Y"
    /// Returns null if neither rotation nor crop is active (allowing instant Fast Copy!).
    /// </summary>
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

    /// <summary>
    /// Renders one VideoSegment to disk using FFmpeg.
    /// If Fast Copy is active and fails on an unusual audio stream, automatically retries once
    /// converting just the audio track to AAC 256k so the export still succeeds!
    /// </summary>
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

        // Probe audio codec if caller did not supply one (prevents ipcm-in-MP4 silence/errors in Windows Media Player)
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
                "-ss", startStr, // Jump right to the clip's start timestamp
                "-i", inputPath,
                "-t", durStr,    // Stop after the exact clip duration
                "-map", "0:v:0", // Keep primary video stream
                "-map", "0:a?"   // Keep audio stream if one exists ("?" means optional so silent videos don't fail)
            };

            if (vf != null)
            {
                args.AddRange(["-vf", vf]);
            }

            // Video encoder arguments
            if (canCopyVideo)
            {
                // "-avoid_negative_ts make_zero" keeps trimmed clips starting cleanly at 00:00 in all players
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

        // Automatic fallback retry with safe AAC audio if stream-copying the audio track failed
        if ((res.ExitCode != 0 || !File.Exists(outPath)) && canCopyVideo && spec.AudioEncoder == AudioEncoderId.Auto)
        {
            res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(forceAacFallback: true), settings, ct);
        }

        if (res.ExitCode != 0 || !File.Exists(outPath))
            throw new InvalidOperationException($"FFmpeg failed to export video segment (exit code {res.ExitCode}).");

        return outPath;
    }

    /// <summary>Formats seconds as a clean timecode like "01:23.45" (or "1:02:03.45" for hour-long videos).</summary>
    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }
}