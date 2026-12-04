// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// ConversionService.cs is the conversion orchastrator for Clementine!
// 
// Whenever you drop files onto a wheel slice (and finish any optional studio
// popup), App.xaml.cs hands the work order to this file. From here, it decides
// WHICH specialist tool to call and HOW to run it safely:
//
//   - Images & Collages -> ImageMagick
//   - Video & Audio     -> FFmpeg + FFprobe
//   - PDFs              -> Ghostscript, QPDF, or our own built-in text-to-PDF writer
//   - Documents         -> Pandoc (with an HTML bridge for plain .txt -> .docx)
//   - Subtitles         -> Pure C# (SRT <-> VTT <-> TXT with zero external tools!)
//   - Archives          -> 7-Zip (with smart 2-step handling for .tar.gz / .tgz)
//   - QR Codes          -> QrReaderService (ZXing.Net)
//   - Creative Studios  -> PhotoEditProcessor, VideoEditProcessor, AudioEditProcessor,
//                          and MetadataProcessor
//
// It also makes sure we NEVER accidentally overwrite an existing file (adding
// " (1)", " (2)" automatically) and neatly organizes multi-file jobs into
// timestamped "Batch - ..." subfolders when enabled in Settings.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

/// <summary>
/// A carrying tray that holds extra choices you made in a popup or Creative Studio
/// (like your target compression size, video speed, collage layout, or trim cuts).
/// Every field is optional ("= null") because each tool only fills in the ones it needs!
/// </summary>
public sealed record ToolOptions(
    long? TargetBytes = null,
    double? SpeedMultiplier = null,
    string? ChannelMode = null,
    string? CollageLayout = null,
    string[]? OrderedFiles = null,
    IReadOnlyList<PdfPageSpec>? PdfPages = null,
    IReadOnlyList<IReadOnlyList<PdfPageSpec>>? PdfSplitGroups = null,
    PhotoEditSpec? PhotoEdit = null,
    VideoEditSpec? VideoEdit = null,
    AudioEditSpec? AudioEdit = null,
    MetadataEditSpec? MetadataEdit = null);

/// <summary>
/// A live progress snapshot sent to ProgressWindow so the corner bar updates smoothly.
/// When Percent is null, the progress bar sweeps back and forth ("busy" mode).
/// </summary>
public sealed record JobProgress(
    string StatusText,
    int CurrentIndex,
    int TotalFiles,
    double? Percent);

/// <summary>
/// The final report handed back to App.xaml.cs once a job finishes, fails, or is canceled.
/// </summary>
public sealed record ConversionSummary(
    IReadOnlyList<string> OutputPaths,
    string SummaryMessage,
    string? ErrorMessage = null,
    string? QrResultText = null,
    string? QrFirstUrl = null,
    string? BatchFolderPath = null,
    string? FullDetails = null);

public sealed class ConversionService
{
    /// <summary>
    /// Custom error wrapper used when an external engine (like FFmpeg or 7-Zip) fails.
    /// Keeps a short, readable message for the corner toast AND the full console output
    /// (STDERR/STDOUT) for the expandable error drawer in Recent Jobs!
    /// </summary>
    private sealed class EngineProcessException(string shortMessage, string fullDetails) : Exception(shortMessage)
    {
        public string FullDetails { get; } = fullDetails;
    }

    private readonly AppSettings _settings;

    public ConversionService(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// The main front door for EVERY job in Clementine.
    /// First checks special multi-file / studio workflows (like Collage, PDF Merge, Video/Audio
    /// multi-segment splits, Video Join, and Archive packing), then falls through to a tidy
    /// loop that processes each dropped file one by one.
    /// </summary>
    public async Task<ConversionSummary> ExecuteAsync(
        WheelMode mode,
        WheelSlice slice,
        string[] files,
        Action<JobProgress> onProgress,
        CancellationToken ct,
        ToolOptions? options = null)
    {
        options ??= new ToolOptions();
        var outputs = new List<string>();
        string? batchDir = null;

        try
        {
            // Special Job 1: QR Scanner (returns decoded text instead of creating files)
            if (slice.Id == "qr")
            {
                return await ScanQrCodesAsync(files, onProgress, ct);
            }

            // Special Job 2: Photo Collage (combines multiple images into 1 grid PNG)
            if (slice.Id == "collage")
            {
                var ordered = options.OrderedFiles is { Length: > 0 } ? options.OrderedFiles : files;
                onProgress(new JobProgress($"Building collage from {ordered.Length} images...", 1, ordered.Length, null));
                outputs.Add(await BuildCollageAsync(ordered, options.CollageLayout ?? "auto", ct));
                return new ConversionSummary(outputs, $"Saved collage -> {Path.GetFileName(outputs[0])}");
            }

            // Special Job 3: PDF Merge (combines multiple PDFs/pages into 1 PDF)
            if (slice.Id == "pdf-merge")
            {
                int count = options.PdfPages?.Count ?? files.Length;
                onProgress(new JobProgress($"Merging {count} page(s)...", 1, count, null));
                outputs.Add(await MergePdfsAsync(files, options.PdfPages, ct));
                return new ConversionSummary(outputs, $"Merged PDF -> {Path.GetFileName(outputs[0])}");
            }

            // Special Job 4: PDF Split / Organize (exports 1 or more page groups into separate PDFs)
            if (slice.Id is "pdf-split" or "split" or "pdf-organize" or "organize" && WheelCatalog.DetectCategory(files[0]) == FileCategory.Pdf)
            {
                var groups = options.PdfSplitGroups;
                if (groups == null || groups.Count == 0)
                    return new ConversionSummary([], "No pages selected", "No pages were selected to export.");

                if (groups.Count > 1 && _settings.UseBatchSubfolders)
                    batchDir = CreateBatchDirectory(files[0], "PDF Split");

                for (int g = 0; g < groups.Count; g++)
                {
                    ct.ThrowIfCancellationRequested();
                    onProgress(new JobProgress($"Exporting PDF part {g + 1}/{groups.Count}...", g + 1, groups.Count, (double)g / groups.Count * 100.0));
                    string suffix = groups.Count == 1 ? "_organized" : $"_part{g + 1}";
                    outputs.Add(await MergePdfsAsync([files[0]], groups[g], ct, suffix, batchDir));
                }

                string pdfMsg = batchDir != null
                    ? $"Exported {outputs.Count} PDF(s) -> {Path.GetFileName(batchDir)}"
                    : outputs.Count == 1
                        ? $"Saved {Path.GetFileName(outputs[0])}"
                        : $"Exported {outputs.Count} PDF(s)";
                return new ConversionSummary(outputs, pdfMsg, BatchFolderPath: batchDir);
            }

            // Special Job 5: Video Studio export (Trim, Multi-Split clips, and/or Crop)
            if (options.VideoEdit != null && WheelCatalog.DetectCategory(files[0]) == FileCategory.Video)
            {
                var spec = options.VideoEdit;
                if (spec.Segments.Count > 1 && _settings.UseBatchSubfolders)
                    batchDir = CreateBatchDirectory(files[0], "Video Split");

                for (int i = 0; i < spec.Segments.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    onProgress(new JobProgress(
                        $"Exporting video clip {i + 1}/{spec.Segments.Count}...",
                        i + 1,
                        spec.Segments.Count,
                        (double)i / spec.Segments.Count * 100.0));

                    string suffix = spec.Segments.Count > 1 ? $"_part{i + 1}" : spec.OutputSuffix;
                    outputs.Add(await ExportVideoSegmentAsync(files[0], spec, spec.Segments[i], suffix, batchDir, ct));
                }

                string vidMsg = batchDir != null
                    ? $"Exported {outputs.Count} video clip(s) -> {Path.GetFileName(batchDir)}"
                    : outputs.Count == 1
                        ? $"Saved {Path.GetFileName(outputs[0])}"
                        : $"Exported {outputs.Count} video clip(s)";
                return new ConversionSummary(outputs, vidMsg, BatchFolderPath: batchDir);
            }

            // Special Job 6: Audio Studio export (Trim, Multi-Split clips, and/or Bleep/Censor tones)
            if (options.AudioEdit != null && WheelCatalog.DetectCategory(files[0]) == FileCategory.Audio)
            {
                var spec = options.AudioEdit;
                if (spec.Segments.Count > 1 && _settings.UseBatchSubfolders)
                    batchDir = CreateBatchDirectory(files[0], "Audio Split");

                for (int i = 0; i < spec.Segments.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    onProgress(new JobProgress(
                        $"Exporting audio clip {i + 1}/{spec.Segments.Count}...",
                        i + 1,
                        spec.Segments.Count,
                        (double)i / spec.Segments.Count * 100.0));

                    string suffix = spec.Segments.Count > 1 ? $"_part{i + 1}" : spec.OutputSuffix;
                    outputs.Add(await ExportAudioSegmentAsync(files[0], spec, spec.Segments[i], suffix, batchDir, ct));
                }

                string audMsg = batchDir != null
                    ? $"Exported {outputs.Count} audio clip(s) -> {Path.GetFileName(batchDir)}"
                    : outputs.Count == 1
                        ? $"Saved {Path.GetFileName(outputs[0])}"
                        : $"Exported {outputs.Count} audio clip(s)";
                return new ConversionSummary(outputs, audMsg, BatchFolderPath: batchDir);
            }

            // Special Job 7: Multiple Images -> 1 multi-page PDF
            if (slice.Id == "to-pdf" && files.Length > 1)
            {
                var ordered = options.OrderedFiles is { Length: > 0 } ? options.OrderedFiles : files;
                onProgress(new JobProgress($"Building PDF from {ordered.Length} images...", 1, ordered.Length, null));
                outputs.Add(await ImagesToPdfAsync(ordered, null, ct));
                return new ConversionSummary(outputs, $"Built PDF -> {Path.GetFileName(outputs[0])}");
            }

            // Special Job 8: Join multiple matching videos end-to-end
            if (slice.Id == "join" && files.Length > 1)
            {
                onProgress(new JobProgress($"Joining {files.Length} videos...", 1, files.Length, null));
                outputs.Add(await JoinVideosAsync(files, ct));
                return new ConversionSummary(outputs, $"Joined {files.Length} videos -> {Path.GetFileName(outputs[0])}");
            }

            // Special Job 9: Pack multiple items into ONE archive — UNLESS every dropped file is already
            // an archive in Convert mode (e.g. dropping 3 .7z files onto ZIP means "convert each .7z into its own .zip"!)
            bool isBatchArchiveRepack = mode == WheelMode.Convert
                && files.All(f => !Directory.Exists(f) && WheelCatalog.DetectCategory(f) == FileCategory.Archive);

            if ((slice.Id == "zip" || slice.Id == "tar" || slice.Id == "tar.gz") && files.Length > 1 && !isBatchArchiveRepack)
            {
                onProgress(new JobProgress($"Packing {files.Length} items to {slice.Label}...", 1, files.Length, null));
                outputs.Add(await PackArchiveAsync(files, slice.Id, null, ct));
                return new ConversionSummary(outputs, $"Packed {files.Length} items -> {Path.GetFileName(outputs[0])}");
            }

            // -----------------------------------------------------------------
            // STANDARD PER-FILE LOOP
            // Everything else runs cleanly one file at a time, sharing progress evenly
            // across all files in the batch.
            // -----------------------------------------------------------------
            if (files.Length > 1 && _settings.UseBatchSubfolders)
            {
                batchDir = CreateBatchDirectory(files[0], ResolveBatchActionLabel(mode, slice, options));
            }

            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[i];
                var fileName = Path.GetFileName(file);
                double basePct = (double)i / files.Length * 100.0;
                double sliceWeight = 100.0 / files.Length; // Each file gets an equal share of the 0..100% progress bar

                // In a mixed-file Batch Metadata run, quietly skip files that don't support metadata scrubbing (like .txt)
                if (options.MetadataEdit != null && files.Length > 1 && !WheelCatalog.SupportsMetadataScrub(file))
                {
                    continue;
                }

                onProgress(new JobProgress(
                    $"{fileName} -> {slice.Label}",
                    i + 1,
                    files.Length,
                    files.Length > 1 ? basePct : null));

                var generated = await ProcessSingleFileAsync(
                    mode,
                    slice,
                    file,
                    options,
                    batchDir,
                    subPct =>
                    {
                        // Blend this single file's 0..1 progress into the overall batch's 0..100% bar
                        double totalPct = Math.Clamp(basePct + subPct * sliceWeight, 0, 100);
                        onProgress(new JobProgress($"{fileName} -> {slice.Label} ({totalPct:F0}%)", i + 1, files.Length, totalPct));
                    },
                    ct);

                outputs.AddRange(generated);
            }

            // Capture batch directory if a single-file multi-output action (e.g. PDF -> PNG pages) created one
            if (batchDir == null && outputs.Count > 1)
            {
                var firstOutDir = Path.GetDirectoryName(outputs[0]);
                var baseTargetDir = _settings.ResolveOutputDirectory(files[0]);
                if (!string.IsNullOrEmpty(firstOutDir) && !string.Equals(firstOutDir, baseTargetDir, StringComparison.OrdinalIgnoreCase))
                    batchDir = firstOutDir;
            }

            string msg = batchDir != null
                ? $"Created {outputs.Count} file(s) -> {Path.GetFileName(batchDir)}"
                : outputs.Count == 1
                    ? $"Saved {Path.GetFileName(outputs[0])}"
                    : $"Created {outputs.Count} file(s)";

            return new ConversionSummary(outputs, msg, BatchFolderPath: batchDir);
        }
        catch (OperationCanceledException)
        {
            CleanupEmptyBatchDirectory(batchDir);
            return new ConversionSummary(outputs, "Cancelled", "Cancelled by user.", BatchFolderPath: batchDir, FullDetails: "Operation cancelled by user.");
        }
        catch (EngineProcessException ex)
        {
            CleanupEmptyBatchDirectory(batchDir);
            return new ConversionSummary(outputs, "Failed", ex.Message, BatchFolderPath: batchDir, FullDetails: ex.FullDetails);
        }
        catch (Exception ex)
        {
            CleanupEmptyBatchDirectory(batchDir);
            return new ConversionSummary(outputs, "Failed", ex.Message, BatchFolderPath: batchDir, FullDetails: ex.ToString());
        }
    }

    /// <summary>
    /// Routes ONE file to the exact engine method that handles its category and chosen slice.
    /// </summary>
    private async Task<List<string>> ProcessSingleFileAsync(
        WheelMode mode,
        WheelSlice slice,
        string inputPath,
        ToolOptions options,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var category = WheelCatalog.DetectCategory(inputPath);

        // Tools Mode routing (Compress, Speed, Channels, Normalize, Snapshot, Photo Studio, Metadata Studio...)
        if (mode == WheelMode.Tools)
        {
            return slice.Id switch
            {
                "compress"  => [await CompressToTargetAsync(inputPath, category, options.TargetBytes ?? 1_048_576, outputDir, onSubProgress, ct)],
                "speed"     => [await ChangeVideoSpeedAsync(inputPath, options.SpeedMultiplier ?? 2.0, outputDir, onSubProgress, ct)],
                "channels"  => [await ChangeAudioChannelsAsync(inputPath, options.ChannelMode ?? "mono", outputDir, onSubProgress, ct)],
                "to-pdf"    => [await ImagesToPdfAsync([inputPath], outputDir, ct)],
                "snapshot"  => [await VideoSnapshotAsync(inputPath, outputDir, ct)],
                "normalize" => [await NormalizeAudioAsync(inputPath, outputDir, onSubProgress, ct)],
                "zip" or "tar" or "tar.gz" => [await PackArchiveAsync([inputPath], slice.Id, outputDir, ct)],
                _ when options.PhotoEdit != null && category == FileCategory.Image =>
                    [await EditPhotoAsync(inputPath, options.PhotoEdit, outputDir, ct)],
                _ when options.MetadataEdit != null =>
                    [await EditMetadataAsync(inputPath, category, options.MetadataEdit, outputDir, ct)],
                _ => throw new NotSupportedException($"Tool '{slice.Label}' is not supported for {category} files.")
            };
        }

        // Convert Mode: Extract an archive into a clean folder
        if (slice.Id == "extract")
            return [await ExtractArchiveAsync(inputPath, outputDir, ct)];

        // Convert Mode: Repack existing archive files (e.g. .7z -> .zip), or pack folders/regular files directly
        if (slice.Id is "zip" or "tar" or "tar.gz")
        {
            if (category == FileCategory.Archive && !Directory.Exists(inputPath))
                return [await ConvertArchiveAsync(inputPath, slice.Id, outputDir, ct)];

            return [await PackArchiveAsync([inputPath], slice.Id, outputDir, ct)];
        }

        // Convert Mode: Standard category-based conversion
        return category switch
        {
            FileCategory.Image    => [await ConvertImageAsync(inputPath, slice.Id, outputDir, ct)],
            FileCategory.Video    => [await ConvertMediaWithFfmpegAsync(inputPath, slice.Id, isVideoSource: true, outputDir, onSubProgress, ct)],
            FileCategory.Audio    => [await ConvertMediaWithFfmpegAsync(inputPath, slice.Id, isVideoSource: false, outputDir, onSubProgress, ct)],
            FileCategory.Pdf      => await ConvertPdfAsync(inputPath, slice.Id, outputDir, ct),
            FileCategory.Document => [await ConvertDocumentAsync(inputPath, slice.Id, outputDir, ct)],
            FileCategory.Subtitle => [ConvertSubtitleNative(inputPath, slice.Id, outputDir)],
            FileCategory.Archive  => [await ConvertArchiveAsync(inputPath, slice.Id, outputDir, ct)],
            _                     => [await PackArchiveAsync([inputPath], "zip", outputDir, ct)]
        };
    }

    // =========================================================================
    // BATCH FOLDER HELPERS
    // Creates neat folders like "Batch - Convert to JPEG - 2026-12-04 14-30-05"
    // and deletes empty ones if the user cancels before any files finish.
    // =========================================================================
    private static string ResolveBatchActionLabel(WheelMode mode, WheelSlice slice, ToolOptions options)
    {
        if (mode == WheelMode.Convert)
        {
            if (slice.Id == "extract") return "Extract Archives";
            return $"Convert to {slice.Label}";
        }

        if (options.MetadataEdit != null)
        {
            if (options.MetadataEdit.ScrubAll) return "Scrub Metadata";
            if (options.MetadataEdit.StripSensitiveTags) return "Strip Sensitive Metadata";
            return "Edit Metadata";
        }

        return slice.Id switch
        {
            "compress"  => "Compress",
            "normalize" => "Normalize Audio",
            "channels"  => $"Audio Channels ({options.ChannelMode ?? "mono"})",
            "speed"     => "Video Speed",
            _           => slice.Label
        };
    }

    private string CreateBatchDirectory(string referenceInputPath, string actionLabel)
    {
        var parentDir = _settings.ResolveOutputDirectory(referenceInputPath);
        string cleanAction = SanitizeFolderSegment(actionLabel);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        string folderName = $"Batch - {cleanAction} - {stamp}";
        string fullPath = GetUniqueDirectoryPath(Path.Combine(parentDir, folderName));
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    /// <summary>Strips characters Windows forbids in folder names (like / \ : * ? " &lt; &gt; |).</summary>
    private static string SanitizeFolderSegment(string raw)
    {
        string cleaned = raw.Replace('/', ' ').Replace('\\', ' ').Replace(':', '-');
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (!invalid.Contains(c)) sb.Append(c);
        }
        string result = Regex.Replace(sb.ToString().Trim(), @"\s{2,}", " ");
        return string.IsNullOrWhiteSpace(result) ? "Edit" : result;
    }

    /// <summary>Deletes a newly created Batch folder ONLY if it ended up completely empty (e.g. after Cancel).</summary>
    private static void CleanupEmptyBatchDirectory(string? batchDir)
    {
        if (string.IsNullOrEmpty(batchDir)) return;
        try
        {
            if (Directory.Exists(batchDir) && !Directory.EnumerateFileSystemEntries(batchDir).Any())
                Directory.Delete(batchDir);
        }
        catch { }
    }

    // =========================================================================
    // TOOLS: EXACT SIZE COMPRESSION, QR, COLLAGE, SPEED, CHANNELS
    // =========================================================================
    private async Task<string> CompressToTargetAsync(
        string inputPath,
        FileCategory category,
        long targetBytes,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        return category switch
        {
            FileCategory.Image => await CompressImageToTargetAsync(inputPath, targetBytes, outputDir, onSubProgress, ct),
            FileCategory.Video => await CompressVideoToTargetAsync(inputPath, targetBytes, outputDir, onSubProgress, ct),
            FileCategory.Audio => await CompressAudioToTargetAsync(inputPath, targetBytes, outputDir, onSubProgress, ct),
            FileCategory.Pdf   => await CompressPdfToTargetAsync(inputPath, targetBytes, outputDir, onSubProgress, ct),
            _                  => throw new NotSupportedException($"Compression is not supported for {category} files.")
        };
    }

    /// <summary>
    /// Shrinks an image to hit your target KB/MB size using a "guessing game" called Binary Search!
    ///   - Phase 1: Tries up to 6 JPEG/WebP quality guesses between 15 and 92, always jumping to the
    ///     middle so it finds the HIGHEST quality that still fits under your target byte limit.
    ///   - Phase 2: If even quality 15 is still too big (for example, a huge 6000px photo targeting 50 KB),
    ///     steps down the physical dimensions (80% -> 65% -> 50% -> 35% -> 25%) until it fits!
    /// </summary>
    private async Task<string> CompressImageToTargetAsync(
        string inputPath,
        long targetBytes,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var magick = EngineLocator.Require(EngineKind.ImageMagick, "ImageMagick");
        var srcExt = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        string outExt = srcExt is "jpg" or "jpeg" or "webp" or "heic" ? srcExt : "jpg";
        var outPath = GetUniqueOutputPath(inputPath, outExt, "_compressed", outputDir);
        // "[0]" grabs just the first frame if the source is an animated GIF
        string srcArg = srcExt == "gif" ? $"{inputPath}[0]" : inputPath;

        int low = 15, high = 92;
        string? bestPath = null;
        long bestSize = long.MaxValue;
        var tempFiles = new List<string>();

        try
        {
            // Phase 1: Binary search on image quality (15..92)
            for (int iter = 0; iter < 6 && low <= high; iter++)
            {
                ct.ThrowIfCancellationRequested();
                onSubProgress((iter + 1) / 8.0);
                int mid = (low + high) / 2;
                var trial = Path.Combine(Path.GetTempPath(), $"clementine_img_{Guid.NewGuid():N}.{outExt}");
                tempFiles.Add(trial);

                var args = new List<string> { srcArg, "-auto-orient", "-strip" };
                // JPEGs don't support transparency, so flatten transparent areas onto clean white
                if (outExt is "jpg" or "jpeg")
                    args.AddRange(["-background", "white", "-alpha", "remove", "-alpha", "off"]);
                args.AddRange(["-quality", mid.ToString(), trial]);

                var res = await ProcessRunner.RunAsync(magick, args, _settings, ct);
                EnsureSuccess(res, "ImageMagick");

                long size = new FileInfo(trial).Length;
                if (size <= targetBytes)
                {
                    // Fits! Save this as our current winner, then try slightly HIGHER quality
                    bestPath = trial;
                    bestSize = size;
                    low = mid + 1;
                }
                else
                {
                    // Still too big -> try LOWER quality next round
                    if (bestPath == null && size < bestSize)
                    {
                        bestPath = trial;
                        bestSize = size;
                    }
                    high = mid - 1;
                }
            }

            // Phase 2: If quality alone couldn't reach the target, gently scale down image resolution
            int[] scales = [80, 65, 50, 35, 25];
            foreach (int scale in scales)
            {
                if (bestSize <= targetBytes) break;
                ct.ThrowIfCancellationRequested();
                var trial = Path.Combine(Path.GetTempPath(), $"clementine_img_{Guid.NewGuid():N}.{outExt}");
                tempFiles.Add(trial);

                var args = new List<string> { srcArg, "-auto-orient", "-strip", "-resize", $"{scale}%" };
                if (outExt is "jpg" or "jpeg")
                    args.AddRange(["-background", "white", "-alpha", "remove", "-alpha", "off"]);
                args.AddRange(["-quality", "72", trial]);

                var res = await ProcessRunner.RunAsync(magick, args, _settings, ct);
                EnsureSuccess(res, "ImageMagick");

                long size = new FileInfo(trial).Length;
                if (size < bestSize)
                {
                    bestPath = trial;
                    bestSize = size;
                }
            }

            File.Copy(bestPath!, outPath, overwrite: true);
            onSubProgress(1.0);
            return outPath;
        }
        finally
        {
            // Clean up every temporary trial image we generated in %TEMP%
            foreach (var f in tempFiles)
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    /// <summary>
    /// Shrinks a video to hit your target MB size using "2-Pass Encoding":
    ///   - Bitrate Math: (targetBytes * 8 bits) / videoDuration tells us the exact kbps budget
    ///     (leaving a 6% safety margin for MP4 container overhead).
    ///   - Pass 1 (0% -> 45%): FFmpeg watches the whole video and takes notes on which scenes have
    ///     fast action vs. still backgrounds, throwing away dummy output to Windows' "NUL" trash can.
    ///   - Pass 2 (45% -> 99%): FFmpeg encodes the real MP4 using Pass 1's notes—giving extra data
    ///     to action scenes so the video looks sharp AND lands right on your target file size!
    /// </summary>
    private async Task<string> CompressVideoToTargetAsync(
        string inputPath,
        long targetBytes,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);
        if (durationSec <= 0.1) throw new InvalidOperationException("Could not determine video duration for target bitrate.");

        bool hasAudio = await HasAudioStreamAsync(inputPath, ct);
        double totalKbps = (targetBytes * 8.0 * 0.94) / durationSec / 1000.0;
        int audioKbps = !hasAudio ? 0 : totalKbps > 650 ? 128 : totalKbps > 300 ? 96 : 64;
        int videoKbps = Math.Max(100, (int)Math.Floor(totalKbps - audioKbps));

        var outPath = GetUniqueOutputPath(inputPath, "mp4", "_compressed", outputDir);
        var passLog = Path.Combine(Path.GetTempPath(), $"clementine_2pass_{Guid.NewGuid():N}");
        string threads = _settings.GetMaxWorkerThreads().ToString();

        try
        {
            // Pass 1: Analyze motion & complexity ("scale=trunc(iw/2)*2..." guarantees even pixel dimensions required by H.264)
            var p1Args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
                "-threads", threads, "-i", inputPath,
                "-map", "0:v:0", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "libx264", "-b:v", $"{videoKbps}k", "-pix_fmt", "yuv420p",
                "-pass", "1", "-passlogfile", passLog,
                "-an", "-sn", "-f", "mp4", "NUL"
            };
            var res1 = await ProcessRunner.RunAsync(ffmpeg, p1Args, _settings, ct, onStdOutLine: line =>
            {
                // FFmpeg reports live time in microseconds ("out_time_us="); divide by 1,000,000 for seconds
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out long us))
                    onSubProgress(Math.Clamp((us / 1_000_000.0) / durationSec, 0, 1) * 0.45);
            });
            EnsureSuccess(res1, "FFmpeg (Pass 1)");

            // Pass 2: Encode the real MP4 file with audio & "+faststart" web streaming support
            var p2Args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
                "-threads", threads, "-i", inputPath,
                "-map", "0:v:0", "-map", "0:a?", "-sn",
                "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "libx264", "-b:v", $"{videoKbps}k", "-pix_fmt", "yuv420p",
                "-pass", "2", "-passlogfile", passLog, "-movflags", "+faststart"
            };
            if (hasAudio)
                p2Args.AddRange(["-c:a", "aac", "-b:a", $"{audioKbps}k"]);
            else
                p2Args.Add("-an");
            p2Args.Add(outPath);

            var res2 = await ProcessRunner.RunAsync(ffmpeg, p2Args, _settings, ct, onStdOutLine: line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out long us))
                    onSubProgress(0.45 + Math.Clamp((us / 1_000_000.0) / durationSec, 0, 1) * 0.54);
            });
            EnsureSuccess(res2, "FFmpeg (Pass 2)");
            return outPath;
        }
        finally
        {
            // Delete FFmpeg's temporary 2-pass log files
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(passLog) + "*"))
                try { File.Delete(f); } catch { }
        }
    }

    /// <summary>
    /// Shrinks an audio file to your target size by calculating the exact kilobits-per-second
    /// bitrate needed (clamped safely between 32k and 320k so audio stays listenable).
    /// </summary>
    private async Task<string> CompressAudioToTargetAsync(
        string inputPath,
        long targetBytes,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);
        if (durationSec <= 0.1) throw new InvalidOperationException("Could not determine audio duration.");

        int kbps = Math.Clamp((int)Math.Floor((targetBytes * 8.0 * 0.96) / durationSec / 1000.0), 32, 320);
        var srcExt = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        string outExt = srcExt is "mp3" or "m4a" or "ogg" or "opus" ? srcExt : "mp3";
        string codec = outExt switch
        {
            "m4a" => "aac",
            "ogg" => "libvorbis",
            "opus" => "libopus",
            _ => "libmp3lame"
        };

        var outPath = GetUniqueOutputPath(inputPath, outExt, "_compressed", outputDir);
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
            "-probesize", "50M", "-analyzeduration", "50M",
            "-threads", _settings.GetMaxWorkerThreads().ToString(),
            "-i", inputPath, "-map", "0:a:0", "-vn" // "-vn" strips album cover art so encoders never choke
        };
        if (outExt == "mp3") args.AddRange(["-af", "aformat=channel_layouts=mono|stereo"]);
        if (outExt == "opus") args.AddRange(["-ar", "48000"]);
        args.AddRange(["-c:a", codec, "-b:a", $"{kbps}k", outPath]);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct, onStdOutLine: line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out long us))
                onSubProgress(Math.Clamp((us / 1_000_000.0) / durationSec, 0, 0.99));
        });
        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    /// <summary>
    /// Shrinks a PDF by stepping through up to 4 Ghostscript image-downsampling levels
    /// (from crisp 150 DPI eBook quality down to ultra-small 40 DPI) and stopping the moment
    /// the PDF fits under your target byte limit!
    /// </summary>
    private async Task<string> CompressPdfToTargetAsync(
        string inputPath,
        long targetBytes,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var gs = EngineLocator.Require(EngineKind.Ghostscript, "Ghostscript");
        var outPath = GetUniqueOutputPath(inputPath, "pdf", "_compressed", outputDir);
        var tempFiles = new List<string>();

        var tiers = new (string Preset, int Dpi)[]
        {
            ("/ebook", 150),
            ("/screen", 72),
            ("/screen", 55),
            ("/screen", 40)
        };

        string? bestPath = null;
        long bestSize = long.MaxValue;

        try
        {
            for (int i = 0; i < tiers.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                onSubProgress((i + 1) / (double)tiers.Length);
                var (preset, dpi) = tiers[i];
                var trial = Path.Combine(Path.GetTempPath(), $"clementine_pdf_{Guid.NewGuid():N}.pdf");
                tempFiles.Add(trial);

                var args = new[]
                {
                    "-q", "-dNOPAUSE", "-dBATCH", "-dSAFER",
                    "-sDEVICE=pdfwrite",
                    "-dCompatibilityLevel=1.4",
                    $"-dPDFSETTINGS={preset}",
                    "-dDownsampleColorImages=true",
                    "-dDownsampleGrayImages=true",
                    $"-dColorImageResolution={dpi}",
                    $"-dGrayImageResolution={dpi}",
                    $"-sOutputFile={trial}",
                    inputPath
                };

                var res = await ProcessRunner.RunAsync(gs, args, _settings, ct);
                EnsureSuccess(res, "Ghostscript");

                long size = new FileInfo(trial).Length;
                if (size < bestSize)
                {
                    bestPath = trial;
                    bestSize = size;
                }
                if (size <= targetBytes) break; // Reached target size—no need to compress further!
            }

            File.Copy(bestPath!, outPath, overwrite: true);
            return outPath;
        }
        finally
        {
            foreach (var f in tempFiles)
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    /// <summary>
    /// Scans one or more images for QR codes, combines any decoded results, and notes
    /// the first clickable http/https web link so QuickToolDialog can offer an "Open Link" button.
    /// </summary>
    private async Task<ConversionSummary> ScanQrCodesAsync(
        string[] files,
        Action<JobProgress> onProgress,
        CancellationToken ct)
    {
        var results = new List<string>();
        string? firstUrl = null;

        for (int i = 0; i < files.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            onProgress(new JobProgress($"Scanning {Path.GetFileName(files[i])}...", i + 1, files.Length, (double)(i + 1) / files.Length * 100.0));
            var decoded = await QrReaderService.DecodeFileAsync(files[i], _settings, ct);
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                results.Add(files.Length > 1 ? $"{Path.GetFileName(files[i])}: {decoded}" : decoded);
                if (firstUrl == null &&
                    (decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    firstUrl = decoded.Trim();
                }
            }
        }

        if (results.Count == 0)
            return new ConversionSummary([], "No QR code found", "No readable QR code was detected in the selected image(s).");

        var combined = string.Join(Environment.NewLine + Environment.NewLine, results);
        return new ConversionSummary([], $"Decoded {results.Count} QR code(s)", null, combined, firstUrl);
    }

    /// <summary>
    /// Uses ImageMagick's "montage" command to stitch multiple photos into a clean, evenly spaced
    /// grid collage (640x640 cells with 16px white padding) in the exact order chosen in Collage Studio.
    /// </summary>
    private async Task<string> BuildCollageAsync(string[] inputs, string layout, CancellationToken ct)
    {
        var magick = EngineLocator.Require(EngineKind.ImageMagick, "ImageMagick");
        var outPath = GetUniqueOutputPath(inputs[0], "png", "_collage");

        // For "auto" layout, take the square root of the photo count (e.g. 9 photos -> 3x3 grid!)
        int autoCols = (int)Math.Ceiling(Math.Sqrt(inputs.Length));
        string tile = layout switch
        {
            "horizontal" => $"{inputs.Length}x1",
            "vertical"   => $"1x{inputs.Length}",
            "cols2"      => "2x",
            "cols3"      => "3x",
            _            => $"{autoCols}x"
        };

        var args = new List<string> { "montage" };
        foreach (var inp in inputs)
            args.Add(Path.GetExtension(inp).Equals(".gif", StringComparison.OrdinalIgnoreCase) ? $"{inp}[0]" : inp);
        args.AddRange([
            "-auto-orient",
            "-tile", tile,
            "-geometry", "640x640+16+16",
            "-background", "#FFFFFF",
            outPath
        ]);

        var res = await ProcessRunner.RunAsync(magick, args, _settings, ct);
        EnsureSuccess(res, "ImageMagick Montage");
        return outPath;
    }

    /// <summary>
    /// Speeds up or slows down a video (0.25x slow-motion up to 4.0x timelapse) while keeping
    /// the audio smoothly time-stretched and in sync!
    /// "setpts=(1/speed)*PTS" stretches or squishes every video frame's timestamp.
    /// </summary>
    private async Task<string> ChangeVideoSpeedAsync(
        string inputPath,
        double speed,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);
        bool hasAudio = await HasAudioStreamAsync(inputPath, ct);
        double expectedOutSec = durationSec > 0 ? durationSec / speed : 0;

        string speedTag = speed.ToString("0.##", CultureInfo.InvariantCulture).Replace('.', '_') + "x";
        var outPath = GetUniqueOutputPath(inputPath, "mp4", $"_{speedTag}", outputDir);
        string vFilter = $"setpts={(1.0 / speed).ToString("F4", CultureInfo.InvariantCulture)}*PTS,scale=trunc(iw/2)*2:trunc(ih/2)*2";

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
            "-threads", _settings.GetMaxWorkerThreads().ToString(),
            "-i", inputPath,
            "-map", "0:v:0", "-map", "0:a?", "-sn",
            "-vf", vFilter,
            "-c:v", "libx264", "-preset", "medium", "-crf", "21", "-pix_fmt", "yuv420p"
        };

        if (hasAudio)
        {
            args.AddRange(["-af", BuildAtempoChain(speed), "-c:a", "aac", "-b:a", "192k"]);
        }
        else
        {
            args.Add("-an");
        }

        args.AddRange(["-movflags", "+faststart", outPath]);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct, onStdOutLine: line =>
        {
            if (expectedOutSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), out long us))
            {
                onSubProgress(Math.Clamp((us / 1_000_000.0) / expectedOutSec, 0, 0.99));
            }
        });
        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    /// <summary>
    /// FFmpeg's "atempo" audio speed filter only accepts numbers between 0.5x and 2.0x in a single step!
    /// To achieve 4.0x or 0.25x, we chain multiple atempo filters together (e.g. "atempo=2.0,atempo=2.0" = 4x).
    /// </summary>
    private static string BuildAtempoChain(double speed)
    {
        var stages = new List<string>();
        double remaining = speed;
        while (remaining > 2.0)
        {
            stages.Add("atempo=2.0");
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            stages.Add("atempo=0.5");
            remaining /= 0.5;
        }
        stages.Add($"atempo={remaining.ToString("F4", CultureInfo.InvariantCulture)}");
        return string.Join(",", stages);
    }

    /// <summary>
    /// Remixes audio channels: downmix to Mono, upmix to Stereo, isolate only the Left or Right
    /// speaker (great for fixing 1-sided mic recordings!), or swap Left and Right.
    /// </summary>
    private async Task<string> ChangeAudioChannelsAsync(
        string inputPath,
        string mode,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);
        var ext = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = "mp3";
        var outPath = GetUniqueOutputPath(inputPath, ext, $"_{mode}", outputDir);

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
            "-probesize", "50M", "-analyzeduration", "50M",
            "-threads", _settings.GetMaxWorkerThreads().ToString(),
            "-i", inputPath, "-map", "0:a:0", "-vn"
        };

        switch (mode)
        {
            case "mono":
                args.AddRange(["-ac", "1"]);
                break;
            case "stereo":
                args.AddRange(["-ac", "2"]);
                break;
            case "left":
                args.AddRange(["-af", "pan=mono|c0=FL"]); // Copy Front-Left into a single mono track
                break;
            case "right":
                args.AddRange(["-af", "pan=mono|c0=FR"]); // Copy Front-Right into a single mono track
                break;
            case "swap":
                args.AddRange(["-af", "pan=stereo|c0=c1|c1=c0"]); // Swap channel 0 (L) and channel 1 (R)
                break;
        }

        if (ext == "opus") args.AddRange(["-ar", "48000"]);
        args.AddRange(MediaExportPresets.GetAudioCodecArgsForExtension(ext));
        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct, onStdOutLine: line =>
        {
            if (durationSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), out long us))
            {
                onSubProgress(Math.Clamp((us / 1_000_000.0) / durationSec, 0, 0.99));
            }
        });
        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    // =========================================================================
    // 1. IMAGES (ImageMagick)
    // =========================================================================
    private async Task<string> ConvertImageAsync(string inputPath, string targetExt, string? outputDir, CancellationToken ct)
    {
        var magick = EngineLocator.Require(EngineKind.ImageMagick, "ImageMagick");
        var outPath = GetUniqueOutputPath(inputPath, targetExt, null, outputDir);
        var srcExt = Path.GetExtension(inputPath).ToLowerInvariant();

        var args = new List<string>();
        // Render vector SVGs at crisp 288 DPI with a transparent background so they never look blurry
        if (srcExt == ".svg")
            args.AddRange(["-background", "none", "-density", "288"]);

        // Prevent animated GIFs from splitting into out-0.jpg, out-1.jpg when targeting single-frame image formats
        bool extractFirstFrame = srcExt == ".gif" && targetExt is "jpg" or "jpeg" or "png" or "bmp" or "heic";
        args.Add(extractFirstFrame ? $"{inputPath}[0]" : inputPath);
        args.Add("-auto-orient"); // Fixes sideways smartphone photos automatically

        // Formats without transparency (JPG/BMP) flatten transparent pixels onto white instead of turning black
        if (targetExt is "jpg" or "jpeg" or "bmp")
            args.AddRange(["-background", "white", "-alpha", "remove", "-alpha", "off"]);

        if (targetExt is "jpg" or "jpeg") args.AddRange(["-quality", "90"]);
        else if (targetExt == "webp") args.AddRange(["-quality", "86"]);
        else if (targetExt == "heic") args.AddRange(["-quality", "85"]);

        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(magick, args, _settings, ct);
        EnsureSuccess(res, "ImageMagick");
        return outPath;
    }

    /// <summary>Packs 1 or more images into a single PDF document (1 image per page).</summary>
    private async Task<string> ImagesToPdfAsync(string[] inputs, string? outputDir, CancellationToken ct)
    {
        var magick = EngineLocator.Require(EngineKind.ImageMagick, "ImageMagick");
        var outPath = GetUniqueOutputPath(inputs[0], "pdf", inputs.Length > 1 ? "_combined" : null, outputDir);

        var args = new List<string>();
        foreach (var inp in inputs)
            args.Add(Path.GetExtension(inp).Equals(".gif", StringComparison.OrdinalIgnoreCase) ? $"{inp}[0]" : inp);
        args.AddRange(["-auto-orient", outPath]);

        var res = await ProcessRunner.RunAsync(magick, args, _settings, ct);
        EnsureSuccess(res, "ImageMagick");
        return outPath;
    }

    // =========================================================================
    // 2. VIDEO & AUDIO (FFmpeg + FFprobe)
    // =========================================================================
    private async Task<string> ConvertMediaWithFfmpegAsync(
        string inputPath,
        string targetExt,
        bool isVideoSource,
        string? outputDir,
        Action<double> onSubProgress,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var outPath = GetUniqueOutputPath(inputPath, targetExt, null, outputDir);
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);
        string threads = _settings.GetMaxWorkerThreads().ToString();

        // "-probesize 50M -analyzeduration 50M" lets FFmpeg peek deeply into quirky recordings
        // so it never misses an audio or video stream that starts late.
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
            "-probesize", "50M", "-analyzeduration", "50M",
            "-threads", threads, "-i", inputPath
        };

        switch (targetExt)
        {
            // Video targets: explicitly map primary video ("0:v:0") + optional audio ("0:a?"), drop incompatible subtitle/data streams ("-sn")
            case "mp4":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "medium", "-crf", "21", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]);
                break;
            case "mov":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "medium", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "256k", "-movflags", "+faststart"]);
                break;
            case "mkv":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "medium", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k"]);
                break;
            case "webm":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-row-mt", "1", "-deadline", "good", "-cpu-used", "4", "-pix_fmt", "yuv420p", "-c:a", "libopus", "-b:a", "128k"]);
                break;
            case "avi":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-c:v", "mpeg4", "-q:v", "4", "-af", "aformat=channel_layouts=mono|stereo", "-c:a", "libmp3lame", "-b:a", "192k"]);
                break;
            case "wmv":
                args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-sn", "-c:v", "wmv2", "-b:v", "3000k", "-af", "aformat=channel_layouts=mono|stereo", "-ar", "44100", "-c:a", "wmav2", "-b:a", "192k"]);
                break;
            case "gif":
                // High-quality GIF recipe: caps at 15fps and 640px wide, then builds a custom 256-color palette ("palettegen" + "paletteuse")
                args.AddRange(["-map", "0:v:0", "-an", "-vf", "fps=15,scale='min(640,iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse"]);
                break;

            // Audio targets: ALWAYS map only audio ("0:a:0") and strip video / embedded cover art ("-vn")
            // so OGG/Opus/WAV/AIFF/M4A never choke on attached album cover JPEGs!
            case "mp3":
                args.AddRange(["-map", "0:a:0", "-vn", "-af", "aformat=channel_layouts=mono|stereo", "-c:a", "libmp3lame", "-q:a", "2", "-id3v2_version", "3"]);
                break;
            case "m4a":
                args.AddRange(["-map", "0:a:0", "-vn", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]);
                break;
            case "wav":
                args.AddRange(["-map", "0:a:0", "-vn", "-c:a", "pcm_s16le"]);
                break;
            case "flac":
                args.AddRange(["-map", "0:a:0", "-vn", "-c:a", "flac"]);
                break;
            case "ogg":
                args.AddRange(["-map", "0:a:0", "-vn", "-c:a", "libvorbis", "-q:a", "5"]);
                break;
            case "opus":
                args.AddRange(["-map", "0:a:0", "-vn", "-ar", "48000", "-c:a", "libopus", "-b:a", "128k"]);
                break;
            case "aiff":
                args.AddRange(["-map", "0:a:0", "-vn", "-c:a", "pcm_s16be"]);
                break;
            default:
                throw new NotSupportedException($"Target media format '.{targetExt}' is not supported.");
        }

        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct, onStdOutLine: line =>
        {
            if (durationSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), out long us))
            {
                onSubProgress(Math.Clamp((us / 1_000_000.0) / durationSec, 0.0, 0.99));
            }
        });

        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    /// <summary>Grabs 1 crisp PNG still frame from 20% into the video (skipping boring black intro frames).</summary>
    private async Task<string> VideoSnapshotAsync(string inputPath, string? outputDir, CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var outPath = GetUniqueOutputPath(inputPath, "png", "_snapshot", outputDir);
        double dur = await ProbeDurationSecondsAsync(inputPath, ct);
        double seek = dur > 2.0 ? dur * 0.2 : 0.0;

        var args = new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-ss", seek.ToString("F2", CultureInfo.InvariantCulture),
            "-i", inputPath, "-map", "0:v:0", "-frames:v", "1", outPath
        };
        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct);
        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    /// <summary>
    /// Evens out audio volume to broadcast/streaming loudness (-14 LUFS) using FFmpeg's EBU R128 loudnorm filter.
    /// </summary>
    private async Task<string> NormalizeAudioAsync(string inputPath, string? outputDir, Action<double> onSubProgress, CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var ext = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = "mp3";
        var outPath = GetUniqueOutputPath(inputPath, ext, "_normalized", outputDir);
        double durationSec = await ProbeDurationSecondsAsync(inputPath, ct);

        // loudnorm internally upsamples audio to 192 kHz! MP3/Opus can't save 192 kHz audio,
        // so we lock "-ar 48000" (48 kHz) and strip attached cover-art video streams ("-map 0:a:0 -vn").
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1",
            "-probesize", "50M", "-analyzeduration", "50M",
            "-threads", _settings.GetMaxWorkerThreads().ToString(),
            "-i", inputPath,
            "-map", "0:a:0", "-vn",
            "-af", "loudnorm=I=-14:TP=-1.5:LRA=11",
            "-ar", "48000"
        };

        if (ext == "mp3")
            args.AddRange(["-c:a", "libmp3lame", "-b:a", "192k", "-id3v2_version", "3"]);
        else
            args.AddRange(MediaExportPresets.GetAudioCodecArgsForExtension(ext));

        args.Add(outPath);

        var res = await ProcessRunner.RunAsync(ffmpeg, args, _settings, ct, onStdOutLine: line =>
        {
            if (durationSec > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), out long us))
            {
                onSubProgress(Math.Clamp((us / 1_000_000.0) / durationSec, 0, 0.99));
            }
        });
        EnsureSuccess(res, "FFmpeg");
        return outPath;
    }

    /// <summary>
    /// Stitches multiple videos back-to-back instantly using FFmpeg's "concat" list mode ("-c copy" = no re-encoding!).
    /// </summary>
    private async Task<string> JoinVideosAsync(string[] inputs, CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var ext = Path.GetExtension(inputs[0]).TrimStart('.');
        var outPath = GetUniqueOutputPath(inputs[0], string.IsNullOrEmpty(ext) ? "mp4" : ext, "_joined");
        var listFile = Path.Combine(Path.GetTempPath(), $"clementine_concat_{Guid.NewGuid():N}.txt");

        try
        {
            // Write a tiny playlist file telling FFmpeg the exact order of clips
            var sb = new StringBuilder();
            foreach (var f in inputs)
                sb.AppendLine($"file '{f.Replace("'", "'\\''")}'");
            await File.WriteAllTextAsync(listFile, sb.ToString(), ct);

            var res = await ProcessRunner.RunAsync(
                ffmpeg,
                ["-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listFile, "-c", "copy", outPath],
                _settings,
                ct);
            EnsureSuccess(res, "FFmpeg (Join requires matching codecs)");
            return outPath;
        }
        finally
        {
            if (File.Exists(listFile)) File.Delete(listFile);
        }
    }

    /// <summary>Asks FFprobe how many seconds long a video or audio file is (used for progress bars &amp; bitrate math).</summary>
    private async Task<double> ProbeDurationSecondsAsync(string inputPath, CancellationToken ct)
    {
        var ffprobe = EngineLocator.Find(EngineKind.Ffprobe);
        if (ffprobe == null) return 0;

        var res = await ProcessRunner.RunAsync(
            ffprobe,
            ["-v", "error", "-probesize", "50M", "-analyzeduration", "50M", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", inputPath],
            _settings,
            ct);

        if (res.ExitCode == 0 && double.TryParse(res.StdOut.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            return sec;
        return 0;
    }

    /// <summary>Checks with FFprobe whether a video file actually has a soundtrack (so silent screen recordings don't error).</summary>
    private async Task<bool> HasAudioStreamAsync(string inputPath, CancellationToken ct)
    {
        var ffprobe = EngineLocator.Find(EngineKind.Ffprobe);
        if (ffprobe == null) return true;

        var res = await ProcessRunner.RunAsync(
            ffprobe,
            ["-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_type", "-of", "csv=p=0", inputPath],
            _settings,
            ct);
        return res.ExitCode == 0 && res.StdOut.Contains("audio", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Hands off one trimmed/cropped Video Studio segment to VideoEditProcessor.</summary>
    private async Task<string> ExportVideoSegmentAsync(
        string inputPath,
        VideoEditSpec spec,
        VideoSegment seg,
        string suffix,
        string? outputDir,
        CancellationToken ct)
    {
        var outExt = VideoEditProcessor.ResolveOutputExtension(inputPath, spec);
        var outPath = GetUniqueOutputPath(inputPath, outExt, suffix, outputDir);
        return await VideoEditProcessor.ExportSegmentAsync(inputPath, outPath, spec, seg, _settings, ct);
    }

    /// <summary>Hands off one trimmed/bleeped Audio Studio segment to AudioEditProcessor.</summary>
    private async Task<string> ExportAudioSegmentAsync(
        string inputPath,
        AudioEditSpec spec,
        AudioSegment seg,
        string suffix,
        string? outputDir,
        CancellationToken ct)
    {
        var outExt = AudioEditProcessor.ResolveOutputExtension(inputPath, spec);
        var outPath = GetUniqueOutputPath(inputPath, outExt, suffix, outputDir);
        return await AudioEditProcessor.ExportSegmentAsync(inputPath, outPath, spec, seg, _settings, ct);
    }

    // =========================================================================
    // 3. PDFs, DOCS, SUBTITLES, ARCHIVES & METADATA
    // =========================================================================

    /// <summary>
    /// Converts a PDF into page images (PNG/JPEG at 150 DPI), plain text (TXT), or a Word document (DOCX).
    /// When a multi-page PDF produces multiple PNG/JPG images, groups them into a clean Batch folder if enabled.
    /// </summary>
    private async Task<List<string>> ConvertPdfAsync(string inputPath, string targetExt, string? outputDir, CancellationToken ct)
    {
        var gs = EngineLocator.Require(EngineKind.Ghostscript, "Ghostscript");
        var stem = Path.GetFileNameWithoutExtension(inputPath);

        if (targetExt is "png" or "jpg")
        {
            // Render into a temporary folder first so we know how many pages exist before creating a Batch folder
            var tempRenderDir = Path.Combine(Path.GetTempPath(), $"clementine_pdfpages_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRenderDir);

            try
            {
                string device = targetExt == "png" ? "png16m" : "jpeg";
                string pattern = Path.Combine(tempRenderDir, $"{stem}_page_%03d.{targetExt}");
                var args = new[]
                {
                    "-q", "-dNOPAUSE", "-dBATCH", "-dSAFER",
                    $"-sDEVICE={device}", "-r150",
                    $"-sOutputFile={pattern}", inputPath
                };
                var res = await ProcessRunner.RunAsync(gs, args, _settings, ct);
                EnsureSuccess(res, "Ghostscript");

                var rendered = Directory.GetFiles(tempRenderDir, $"{stem}_page_*.{targetExt}").OrderBy(p => p).ToList();
                if (rendered.Count == 0) throw new InvalidOperationException("No PDF pages were rendered.");

                string targetDir = outputDir
                    ?? (rendered.Count > 1 && _settings.UseBatchSubfolders
                        ? CreateBatchDirectory(inputPath, $"PDF to {targetExt.ToUpperInvariant()}")
                        : _settings.ResolveOutputDirectory(inputPath));

                var finalPaths = new List<string>(rendered.Count);
                foreach (var srcPage in rendered)
                {
                    string pageStem = Path.GetFileNameWithoutExtension(srcPage);
                    string dest = GetUniqueFilePathInDirectory(targetDir, pageStem, targetExt);
                    File.Move(srcPage, dest);
                    finalPaths.Add(dest);
                }

                return finalPaths;
            }
            finally
            {
                try { if (Directory.Exists(tempRenderDir)) Directory.Delete(tempRenderDir, recursive: true); } catch { }
            }
        }

        if (targetExt == "txt")
        {
            var outPath = GetUniqueOutputPath(inputPath, "txt", null, outputDir);
            var res = await ProcessRunner.RunAsync(
                gs, ["-q", "-dNOPAUSE", "-dBATCH", "-dSAFER", "-sDEVICE=txtwrite", $"-sOutputFile={outPath}", inputPath],
                _settings, ct);
            EnsureSuccess(res, "Ghostscript");
            return [outPath];
        }

        if (targetExt == "docx")
        {
            // Two-step bridge: Ghostscript extracts clean text -> our HTML-to-Pandoc helper builds a valid .docx!
            var tempTxt = Path.Combine(Path.GetTempPath(), $"clementine_pdf_{Guid.NewGuid():N}.txt");
            try
            {
                EnsureSuccess(await ProcessRunner.RunAsync(
                    gs, ["-q", "-dNOPAUSE", "-dBATCH", "-dSAFER", "-sDEVICE=txtwrite", $"-sOutputFile={tempTxt}", inputPath],
                    _settings, ct), "Ghostscript");

                var extractedText = await File.ReadAllTextAsync(tempTxt, ct);
                var outPath = GetUniqueOutputPath(inputPath, "docx", null, outputDir);
                await ConvertPlainTextToDocxAsync(extractedText, outPath, ct);
                return [outPath];
            }
            finally { if (File.Exists(tempTxt)) File.Delete(tempTxt); }
        }

        throw new NotSupportedException($"PDF -> {targetExt} is not supported.");
    }

    /// <summary>
    /// Uses QPDF to merge, reorder, or extract specific PDF pages losslessly.
    /// Note: QPDF returns exit code 3 for harmless PDF warnings (still a valid output!), so 0 and 3 both mean success.
    /// </summary>
    private async Task<string> MergePdfsAsync(
        string[] inputs,
        IReadOnlyList<PdfPageSpec>? pages,
        CancellationToken ct,
        string suffix = "_merged",
        string? outputDir = null)
    {
        var qpdf = EngineLocator.Require(EngineKind.Qpdf, "qpdf");
        var outPath = GetUniqueOutputPath(inputs[0], "pdf", suffix, outputDir);

        var args = new List<string> { "--empty", "--pages" };
        if (pages is { Count: > 0 })
        {
            foreach (var p in pages)
            {
                args.Add(p.SourceFile);
                args.Add(p.PageNumber.ToString(CultureInfo.InvariantCulture));
            }
        }
        else
        {
            args.AddRange(inputs);
        }
        args.AddRange(["--", outPath]);

        var res = await ProcessRunner.RunAsync(qpdf, args, _settings, ct);
        if (res.ExitCode != 0 && res.ExitCode != 3) EnsureSuccess(res, "qpdf");
        return outPath;
    }

    /// <summary>
    /// Converts text/Markdown/Word/RTF documents between PDF, DOCX, and TXT offline
    /// (without requiring a giant 4 GB LaTeX installation!).
    /// </summary>
    private async Task<string> ConvertDocumentAsync(string inputPath, string targetExt, string? outputDir, CancellationToken ct)
    {
        var outPath = GetUniqueOutputPath(inputPath, targetExt, null, outputDir);
        var srcExt = Path.GetExtension(inputPath).ToLowerInvariant();

        if (targetExt == "pdf")
        {
            string plainText;
            if (srcExt is ".txt" or ".md")
                plainText = await File.ReadAllTextAsync(inputPath, ct);
            else
            {
                var pandoc = EngineLocator.Require(EngineKind.Pandoc, "Pandoc");
                var res = await ProcessRunner.RunAsync(pandoc, [inputPath, "-t", "plain"], _settings, ct);
                EnsureSuccess(res, "Pandoc");
                plainText = res.StdOut;
            }
            WriteSimpleTextPdf(plainText, outPath);
            return outPath;
        }

        // Pandoc has no "-f plain" reader; wrap plain text in escaped HTML when converting .txt -> .docx
        if (srcExt == ".txt" && targetExt == "docx")
        {
            var rawText = await File.ReadAllTextAsync(inputPath, ct);
            await ConvertPlainTextToDocxAsync(rawText, outPath, ct);
            return outPath;
        }

        if (srcExt == ".txt" && targetExt == "txt")
        {
            File.Copy(inputPath, outPath, overwrite: true);
            return outPath;
        }

        var pandocExe = EngineLocator.Require(EngineKind.Pandoc, "Pandoc");
        var pArgs = new List<string> { inputPath };
        if (targetExt == "txt") pArgs.AddRange(["-t", "plain"]);
        pArgs.AddRange(["-o", outPath]);

        EnsureSuccess(await ProcessRunner.RunAsync(pandocExe, pArgs, _settings, ct), "Pandoc");
        return outPath;
    }

    /// <summary>
    /// Wraps plain text paragraphs in safe HTML (&lt;p&gt; and &lt;br/&gt; tags) so Pandoc
    /// can cleanly turn any plain text or extracted PDF text into a real Microsoft Word (.docx) file.
    /// </summary>
    private async Task ConvertPlainTextToDocxAsync(string plainText, string outPath, CancellationToken ct)
    {
        var pandoc = EngineLocator.Require(EngineKind.Pandoc, "Pandoc");
        var tempHtml = Path.Combine(Path.GetTempPath(), $"clementine_txt_{Guid.NewGuid():N}.html");
        try
        {
            var normalized = plainText.Replace("\r\n", "\n").Replace("\r", "\n");
            var paragraphs = Regex.Split(normalized, @"\n{2,}");
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>");
            foreach (var para in paragraphs)
            {
                // HtmlEncode escapes characters like <, >, and & so they show up as normal text in Word
                var encoded = WebUtility.HtmlEncode(para).Replace("\n", "<br/>");
                sb.Append("<p>").Append(encoded).AppendLine("</p>");
            }
            sb.AppendLine("</body></html>");

            await File.WriteAllTextAsync(tempHtml, sb.ToString(), new UTF8Encoding(false), ct);
            EnsureSuccess(await ProcessRunner.RunAsync(pandoc, ["-f", "html", tempHtml, "-o", outPath], _settings, ct), "Pandoc");
        }
        finally
        {
            try { if (File.Exists(tempHtml)) File.Delete(tempHtml); } catch { }
        }
    }

    /// <summary>
    /// Converts subtitle files directly in C# (super fast—no external engine needed!):
    ///   - SRT -> VTT: adds "WEBVTT" header and swaps timestamp commas (00:01:02,500) to dots (00:01:02.500).
    ///   - VTT -> SRT: strips "WEBVTT", re-numbers blocks 1, 2, 3..., and swaps dots back to commas.
    ///   - Any -> TXT: removes timestamps and numbers, leaving just the clean spoken script!
    /// </summary>
    private string ConvertSubtitleNative(string inputPath, string targetExt, string? outputDir)
    {
        var text = File.ReadAllText(inputPath, Encoding.UTF8).Replace("\r\n", "\n").Trim();
        var srcExt = Path.GetExtension(inputPath).ToLowerInvariant();
        var outPath = GetUniqueOutputPath(inputPath, targetExt, null, outputDir);

        if (targetExt == "vtt")
        {
            var body = srcExt == ".vtt"
                ? text
                : "WEBVTT\n\n" + Regex.Replace(text, @"(\d{2}:\d{2}:\d{2}),(\d{3})", "$1.$2");
            File.WriteAllText(outPath, body + "\n", new UTF8Encoding(false));
            return outPath;
        }

        if (targetExt == "srt")
        {
            var stripped = Regex.Replace(text, @"^WEBVTT[^\n]*\n+", "", RegexOptions.IgnoreCase);
            var blocks = Regex.Split(stripped.Trim(), @"\n{2,}");
            var sb = new StringBuilder();
            int idx = 1;
            foreach (var block in blocks)
            {
                var lines = block.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                if (lines.Count == 0) continue;
                int tsLine = lines.FindIndex(l => l.Contains("-->"));
                if (tsLine < 0) continue;

                var ts = Regex.Replace(lines[tsLine], @"(\d{2}:\d{2}:\d{2})\.(\d{3})", "$1,$2");
                // VTT allows short "MM:SS.mmm" timestamps without hours; SRT requires "00:MM:SS,mmm"
                ts = Regex.Replace(ts, @"(?<!\d:)(\d{2}:\d{2})\.(\d{3})", "00:$1,$2");
                sb.AppendLine(idx++.ToString());
                sb.AppendLine(ts);
                for (int k = tsLine + 1; k < lines.Count; k++) sb.AppendLine(lines[k]);
                sb.AppendLine();
            }
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            return outPath;
        }

        // Plain TXT script extraction
        var plainLines = text.Split('\n')
            .Where(l => !l.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
                     && !l.Contains("-->")
                     && !Regex.IsMatch(l.Trim(), @"^\d+$"));
        File.WriteAllText(outPath, string.Join(Environment.NewLine, plainLines).Trim() + Environment.NewLine, Encoding.UTF8);
        return outPath;
    }

    /// <summary>Extracts an archive into a brand-new folder named after the archive.</summary>
    private async Task<string> ExtractArchiveAsync(string archivePath, string? outputDir, CancellationToken ct)
    {
        var sevenZip = EngineLocator.Require(EngineKind.SevenZip, "7-Zip");
        var dir = outputDir ?? _settings.ResolveOutputDirectory(archivePath);
        var stem = Path.GetFileNameWithoutExtension(archivePath);
        // Strip the extra ".tar" from double-extension names like "backup.tar.gz"
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            stem = Path.GetFileNameWithoutExtension(stem);

        var outDir = GetUniqueDirectoryPath(Path.Combine(dir, stem));
        Directory.CreateDirectory(outDir);

        await ExtractArchiveFullyToDirectoryAsync(sevenZip, archivePath, outDir, ct);
        return outDir;
    }

    /// <summary>
    /// Unpacks an archive completely—including the "Russian nesting doll" trick for .tar.gz / .tgz!
    /// A .tar.gz file is a .tar box wrapped inside a .gz shell, so 7-Zip unpacks the .gz shell first
    /// (revealing the inner .tar), and we automatically unpack and delete that inner .tar right away.
    /// </summary>
    private async Task ExtractArchiveFullyToDirectoryAsync(string sevenZip, string archivePath, string outDir, CancellationToken ct)
    {
        EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, ["x", archivePath, $"-o{outDir}", "-y"], _settings, ct), "7-Zip");

        // Handle two-stage .tar.gz / .tgz extraction (7-Zip strips .gz first, leaving a single .tar file)
        bool isTarGz = archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

        if (isTarGz)
        {
            var topEntries = Directory.GetFileSystemEntries(outDir);
            if (topEntries.Length == 1 && File.Exists(topEntries[0]) &&
                topEntries[0].EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                string innerTar = topEntries[0];
                EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, ["x", innerTar, $"-o{outDir}", "-y"], _settings, ct), "7-Zip");
                try { File.Delete(innerTar); } catch { }
            }
        }
    }

    /// <summary>Packs one or more files/folders into a ZIP, TAR, or two-stage TAR.GZ archive.</summary>
    private async Task<string> PackArchiveAsync(string[] inputs, string format, string? outputDir, CancellationToken ct)
    {
        var sevenZip = EngineLocator.Require(EngineKind.SevenZip, "7-Zip");
        if (format == "tar.gz")
        {
            // Step 1: Bundle files into a temporary .tar -> Step 2: Compress that .tar with gzip -> Delete temp .tar
            var tempTar = Path.Combine(Path.GetTempPath(), $"clementine_{Guid.NewGuid():N}.tar");
            try
            {
                var tarArgs = new List<string> { "a", "-ttar", tempTar };
                tarArgs.AddRange(inputs);
                EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, tarArgs, _settings, ct), "7-Zip");
                var outGz = GetUniqueOutputPath(inputs[0], "tar.gz", null, outputDir);
                EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, ["a", "-tgzip", outGz, tempTar], _settings, ct), "7-Zip");
                return outGz;
            }
            finally { if (File.Exists(tempTar)) File.Delete(tempTar); }
        }

        var outPath = GetUniqueOutputPath(inputs[0], format, null, outputDir);
        var args = new List<string> { "a", $"-t{format}", outPath };
        args.AddRange(inputs);
        EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, args, _settings, ct), "7-Zip");
        return outPath;
    }

    /// <summary>
    /// Converts one archive format into another (e.g. .rar or .7z -> .zip) by cleanly unpacking
    /// its contents into a temp folder and repacking them into the new format.
    /// </summary>
    private async Task<string> ConvertArchiveAsync(string archivePath, string targetFormat, string? outputDir, CancellationToken ct)
    {
        var tempExtract = Path.Combine(Path.GetTempPath(), $"clementine_repack_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempExtract);
        try
        {
            var sevenZip = EngineLocator.Require(EngineKind.SevenZip, "7-Zip");
            await ExtractArchiveFullyToDirectoryAsync(sevenZip, archivePath, tempExtract, ct);

            var entries = Directory.GetFileSystemEntries(tempExtract);
            if (entries.Length == 0)
                throw new InvalidOperationException("Archive is empty; nothing to repack.");

            var outPath = GetUniqueOutputPath(archivePath, targetFormat, null, outputDir);

            if (targetFormat == "tar.gz")
            {
                var tempTar = Path.Combine(Path.GetTempPath(), $"clementine_{Guid.NewGuid():N}.tar");
                try
                {
                    var tarArgs = new List<string> { "a", "-ttar", tempTar };
                    tarArgs.AddRange(entries);
                    EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, tarArgs, _settings, ct), "7-Zip");
                    EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, ["a", "-tgzip", outPath, tempTar], _settings, ct), "7-Zip");
                }
                finally { if (File.Exists(tempTar)) File.Delete(tempTar); }
            }
            else
            {
                var packArgs = new List<string> { "a", $"-t{targetFormat}", outPath };
                packArgs.AddRange(entries);
                EnsureSuccess(await ProcessRunner.RunAsync(sevenZip, packArgs, _settings, ct), "7-Zip");
            }
            return outPath;
        }
        finally { try { Directory.Delete(tempExtract, recursive: true); } catch { } }
    }

    // =========================================================================
    // SAFE FILENAME & ERROR HELPERS
    // =========================================================================

    /// <summary>
    /// Builds a guaranteed non-overwriting output path (e.g. "photo_compressed.jpg",
    /// or "photo_compressed (1).jpg" if that file already exists).
    /// </summary>
    private string GetUniqueOutputPath(
        string inputPath,
        string newExt,
        string? suffix = null,
        string? outputDirOverride = null)
    {
        var dir = !string.IsNullOrWhiteSpace(outputDirOverride)
            ? outputDirOverride
            : _settings.ResolveOutputDirectory(inputPath);

        string stem;
        if (Directory.Exists(inputPath))
        {
            var trimmed = inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            stem = Path.GetFileName(trimmed);
        }
        else
        {
            stem = Path.GetFileNameWithoutExtension(inputPath);
            if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
                stem = Path.GetFileNameWithoutExtension(stem);
        }

        var baseName = stem + (suffix ?? string.Empty);
        return GetUniqueFilePathInDirectory(dir, baseName, newExt);
    }

    private static string GetUniqueFilePathInDirectory(string dir, string baseName, string newExt)
    {
        var ext = newExt.TrimStart('.');
        var candidate = Path.Combine(dir, $"{baseName}.{ext}");

        int n = 1;
        while (File.Exists(candidate))
            candidate = Path.Combine(dir, $"{baseName} ({n++}).{ext}");
        return candidate;
    }

    private static string GetUniqueDirectoryPath(string baseDir)
    {
        var candidate = baseDir;
        int n = 1;
        while (Directory.Exists(candidate))
            candidate = $"{baseDir} ({n++})";
        return candidate;
    }

    /// <summary>
    /// Checks a command-line engine's ExitCode. If it isn't 0, throws our EngineProcessException
    /// packing both a short toast-friendly summary AND the full STDERR/STDOUT diagnostic log!
    /// </summary>
    private static void EnsureSuccess(ProcessResult res, string engineName)
    {
        if (res.ExitCode != 0)
        {
            string errTrim = res.StdErr.Trim();
            string outTrim = res.StdOut.Trim();

            var shortDetail = !string.IsNullOrWhiteSpace(errTrim) ? errTrim : outTrim;
            if (shortDetail.Length > 260) shortDetail = shortDetail[..260] + "...";
            string shortMsg = string.IsNullOrWhiteSpace(shortDetail)
                ? $"{engineName} exited with code {res.ExitCode}."
                : $"{engineName} exited with code {res.ExitCode}: {shortDetail}";

            var full = new StringBuilder();
            full.AppendLine($"Engine    : {engineName}");
            full.AppendLine($"Exit Code : {res.ExitCode}");
            if (!string.IsNullOrWhiteSpace(errTrim))
            {
                full.AppendLine();
                full.AppendLine("--- STDERR ---");
                full.AppendLine(errTrim.Length > 12000 ? errTrim[..12000] + "\n... (truncated)" : errTrim);
            }
            if (!string.IsNullOrWhiteSpace(outTrim))
            {
                full.AppendLine();
                full.AppendLine("--- STDOUT ---");
                full.AppendLine(outTrim.Length > 6000 ? outTrim[..6000] + "\n... (truncated)" : outTrim);
            }

            throw new EngineProcessException(shortMsg, full.ToString().TrimEnd());
        }
    }

    /// <summary>
    /// Clementine's own mini PDF generator written from scratch in pure C#!
    /// Why? So turning .txt, .md, .docx, or .rtf into a clean, multi-page PDF works 100% offline
    /// without needing to bundle Microsoft Word or a massive LaTeX engine.
    ///
    /// How a raw PDF file works (like a numbered book):
    ///   - Object 1 (Catalog): The book cover pointing to the table of contents (Object 2).
    ///   - Object 2 (Pages):   The table of contents listing every page object ID.
    ///   - Object 3 (Font):    Declares built-in Courier font (guaranteed on every PDF reader).
    ///   - Pairs of Objects:   Each page gets a Page definition (US Letter: 612 x 792 points)
    ///                         and a Content stream ("BT ... ET" = Begin Text ... End Text).
    ///   - Bottom "xref":      A byte-offset index telling PDF viewers exactly where each object starts!
    /// </summary>
    private static void WriteSimpleTextPdf(string text, string outPath)
    {
        const int maxCharsPerLine = 84;
        const int linesPerPage = 52;
        var wrapped = new List<string>();

        // Word-wrap long lines at 84 characters so text never runs off the right margin
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.Length == 0) { wrapped.Add(string.Empty); continue; }
            for (int pos = 0; pos < rawLine.Length; pos += maxCharsPerLine)
                wrapped.Add(rawLine.Substring(pos, Math.Min(maxCharsPerLine, rawLine.Length - pos)));
        }
        if (wrapped.Count == 0) wrapped.Add(string.Empty);

        // Slice the wrapped lines into pages of 52 lines each
        var pages = new List<List<string>>();
        for (int i = 0; i < wrapped.Count; i += linesPerPage)
            pages.Add(wrapped.GetRange(i, Math.Min(linesPerPage, wrapped.Count - i)));

        var objects = new List<string>();
        int firstPageObj = 4;
        var kids = new List<string>();
        for (int p = 0; p < pages.Count; p++)
            kids.Add($"{firstPageObj + p * 2} 0 R");

        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [{string.Join(" ", kids)}] /Count {pages.Count} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>");

        for (int p = 0; p < pages.Count; p++)
        {
            int contentObj = firstPageObj + p * 2 + 1;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObj} 0 R >>");

            var stream = new StringBuilder();
            stream.AppendLine("BT");        // Begin Text block
            stream.AppendLine("/F1 10 Tf"); // Use Font 1 (Courier) at 10pt size
            stream.AppendLine("50 742 Td"); // Start 50pt from left, 742pt from bottom (top-left margin)
            stream.AppendLine("13 TL");     // Line spacing = 13pt
            foreach (var line in pages[p])
            {
                // Escape PDF special characters (\, (, )) and replace non-ASCII symbols with spaces
                var safe = new StringBuilder();
                foreach (char ch in line)
                {
                    if (ch is '\\' or '(' or ')') { safe.Append('\\'); safe.Append(ch); }
                    else if (ch >= 32 && ch <= 126) safe.Append(ch);
                    else safe.Append(' ');
                }
                stream.AppendLine($"({safe}) Tj T*"); // "Tj" prints the line, "T*" moves down to the next line
            }
            stream.AppendLine("ET");        // End Text block
            var streamStr = stream.ToString();
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(streamStr)} >>\nstream\n{streamStr}endstream");
        }

        // Write the complete PDF bytes into memory, recording each object's exact byte offset for the xref table
        using var ms = new MemoryStream();
        void WriteAscii(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }

        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            WriteAscii($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        long xrefPos = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var off in offsets) WriteAscii($"{off:D10} 00000 n \n");

        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        File.WriteAllBytes(outPath, ms.ToArray());
    }

    /// <summary>Hands off a Photo Studio edit (crop, adjust, annotate, redact) to PhotoEditProcessor.</summary>
    private async Task<string> EditPhotoAsync(string inputPath, PhotoEditSpec spec, string? outputDir, CancellationToken ct)
    {
        var ext = Path.GetExtension(inputPath).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "png";
        var outPath = GetUniqueOutputPath(inputPath, ext, spec.OutputSuffix, outputDir);
        return await PhotoEditProcessor.RenderAndSaveAsync(inputPath, outPath, spec, _settings, ct);
    }

    /// <summary>Hands off a Metadata Studio edit or privacy scrub to MetadataProcessor.</summary>
    private async Task<string> EditMetadataAsync(
        string inputPath,
        FileCategory category,
        MetadataEditSpec spec,
        string? outputDir,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(inputPath).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "bin";
        var outPath = GetUniqueOutputPath(inputPath, ext, spec.OutputSuffix, outputDir);
        return await MetadataProcessor.ApplyAsync(inputPath, outPath, category, spec, _settings, ct);
    }
}