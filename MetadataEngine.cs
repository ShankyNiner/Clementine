using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Path = System.IO.Path;

namespace Clementine;

public enum MetadataEditMode
{
    ReplaceAll,
    ScrubAll,
    BatchMerge
}

public sealed record MetadataEntry(
    string Key,
    string Value,
    bool IsSensitive = false,
    string? SensitivityTag = null,
    bool IsCustom = false);

public sealed record MetadataSnapshot(
    IReadOnlyList<MetadataEntry> EditableFields,
    IReadOnlyList<MetadataEntry> RawDetails,
    bool HasGpsData,
    bool HasSensitiveData,
    bool SupportsCustomKeys,
    bool IsEditable);

public sealed record BatchMetadataPreview(
    int TotalFiles,
    int EditableCount,
    int GpsFileCount,
    int SensitiveFileCount,
    bool ContainsImages,
    IReadOnlyList<MetadataEntry> SuggestedFields,
    IReadOnlyList<MetadataEntry> FileSummaries);

public sealed record MetadataEditSpec(
    bool ScrubAll,
    bool StripHiddenExtras,
    IReadOnlyList<MetadataEntry> Fields,
    string OutputSuffix = "_meta",
    MetadataEditMode Mode = MetadataEditMode.ReplaceAll,
    bool StripSensitiveTags = false);

public static class MetadataProcessor
{
    private static readonly string[] ImageEditableKeys =
    [
        "Title", "Author", "Subject", "Comment", "Copyright", "Keywords", "Software"
    ];

    private static readonly string[] PdfEditableKeys =
    [
        "Title", "Author", "Subject", "Keywords", "Creator", "Producer"
    ];

    private static readonly string[] OfficeEditableKeys =
    [
        "Title", "Author", "Subject", "Description", "Keywords", "LastModifiedBy"
    ];

    private static readonly string[] VideoSuggestedKeys =
    [
        "title", "author", "description", "comment", "date", "copyright", "encoder"
    ];

    private static readonly string[] AudioSuggestedKeys =
    [
        "title", "artist", "album", "album_artist", "genre", "track", "date", "comment", "copyright"
    ];

    private static readonly string[] MixedBatchKeys =
    [
        "Title", "Author", "Description", "Comment", "Copyright", "Keywords"
    ];

    private static readonly byte[] XmpApp1Header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly XNamespace ClementineXmpNs = "http://clementine.app/ns/1.0/";

    public static (bool Sensitive, string? Tag) ClassifySensitivity(string key)
    {
        string k = key.ToLowerInvariant();
        if (k.Contains("gps") || k.Contains("location") || k.Contains("latitude") || k.Contains("longitude") || k.Contains("altitude"))
            return (true, "GPS");
        if (k.Contains("make") || k.Contains("model") || k.Contains("serial") || k.Contains("lens") || k.Contains("device") || k.Contains("camera"))
            return (true, "DEVICE");
        if (k.Contains("author") || k.Contains("creator") || k.Contains("artist") || k.Contains("lastmodified") || k.Contains("owner") || k.Contains("software") || k.Contains("producer") || k.Contains("encoder"))
            return (true, "PII");
        return (false, null);
    }

    public static async Task<MetadataSnapshot> ReadAsync(string filePath, FileCategory category, CancellationToken ct)
    {
        var ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

        if (category == FileCategory.Video)
            return await ReadMediaMetadataAsync(filePath, isVideo: true, ct);

        if (category == FileCategory.Audio)
            return await ReadMediaMetadataAsync(filePath, isVideo: false, ct);

        if (category == FileCategory.Image)
            return await ReadImageMetadataAsync(filePath, ct);

        if (category == FileCategory.Pdf)
            return await ReadPdfMetadataAsync(filePath, ct);

        if (ext is "docx" or "xlsx" or "pptx")
            return await Task.Run(() => ReadOfficeMetadata(filePath), ct);

        return new MetadataSnapshot([], BuildFileInfoDetails(filePath), false, false, SupportsCustomKeys: false, IsEditable: false);
    }

    public static async Task<BatchMetadataPreview> ReadBatchPreviewAsync(string[] files, CancellationToken ct)
    {
        int editableCount = 0;
        int gpsFiles = 0;
        int sensFiles = 0;
        bool hasImages = false;
        var editableCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var summaries = new List<MetadataEntry>();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            var cat = WheelCatalog.DetectCategory(file);
            bool editable = WheelCatalog.SupportsMetadataScrub(file);

            if (!editable)
            {
                summaries.Add(new MetadataEntry(name, "Read-only format (will be skipped)"));
                continue;
            }

            editableCount++;
            if (cat == FileCategory.Image) hasImages = true;
            var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
            editableCategories.Add(ext is "docx" or "xlsx" or "pptx" ? "Office" : cat.ToString());

            var snap = await ReadAsync(file, cat, ct);
            if (snap.HasGpsData) gpsFiles++;
            if (snap.HasSensitiveData) sensFiles++;

            int populated = snap.EditableFields.Count(f => !string.IsNullOrWhiteSpace(f.Value));
            string status = snap.HasGpsData
                ? $"{cat}  |  {populated} tag(s)  |  GPS detected"
                : snap.HasSensitiveData
                    ? $"{cat}  |  {populated} tag(s)  |  Device/Author tags"
                    : $"{cat}  |  {populated} tag(s)";

            string? badge = snap.HasGpsData ? "GPS" : (snap.HasSensitiveData ? "PII" : null);
            summaries.Add(new MetadataEntry(name, status, badge != null, badge));
        }

        string[] suggestedKeys = editableCategories.Count == 1
            ? editableCategories.First() switch
            {
                "Image"  => ImageEditableKeys,
                "Video"  => VideoSuggestedKeys,
                "Audio"  => AudioSuggestedKeys,
                "Pdf"    => PdfEditableKeys,
                "Office" => OfficeEditableKeys,
                _        => MixedBatchKeys
            }
            : MixedBatchKeys;

        var suggested = suggestedKeys
            .Select(k =>
            {
                var (sens, tag) = ClassifySensitivity(k);
                return new MetadataEntry(k, string.Empty, sens, tag, IsCustom: false);
            })
            .ToList();

        return new BatchMetadataPreview(
            files.Length,
            editableCount,
            gpsFiles,
            sensFiles,
            hasImages,
            suggested,
            summaries);
    }

    public static async Task<string> ApplyAsync(
        string inputPath,
        string outputPath,
        FileCategory category,
        MetadataEditSpec spec,
        AppSettings settings,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        var effectiveSpec = spec;

        if (!spec.ScrubAll && spec.Mode == MetadataEditMode.BatchMerge)
        {
            var current = await ReadAsync(inputPath, category, ct);
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var existing in current.EditableFields)
            {
                if (string.IsNullOrWhiteSpace(existing.Key) || string.IsNullOrWhiteSpace(existing.Value)) continue;
                if (spec.StripSensitiveTags && ClassifySensitivity(existing.Key).Sensitive) continue;
                merged[existing.Key] = existing.Value;
            }

            foreach (var incoming in spec.Fields)
            {
                if (string.IsNullOrWhiteSpace(incoming.Key) || string.IsNullOrWhiteSpace(incoming.Value)) continue;
                string mappedKey = MapBatchKeyForTarget(incoming.Key.Trim(), category, ext);
                merged[mappedKey] = incoming.Value;
            }

            var mergedList = merged.Select(kv => new MetadataEntry(kv.Key, kv.Value)).ToList();
            effectiveSpec = new MetadataEditSpec(
                ScrubAll: false,
                StripHiddenExtras: spec.StripHiddenExtras || spec.StripSensitiveTags,
                Fields: mergedList,
                OutputSuffix: spec.OutputSuffix,
                Mode: MetadataEditMode.ReplaceAll,
                StripSensitiveTags: spec.StripSensitiveTags);
        }

        if (category is FileCategory.Video or FileCategory.Audio)
            return await WriteMediaMetadataAsync(inputPath, outputPath, effectiveSpec, settings, ct);

        if (category == FileCategory.Image)
            return await WriteImageMetadataAsync(inputPath, outputPath, effectiveSpec, settings, ct);

        if (category == FileCategory.Pdf)
            return await WritePdfMetadataAsync(inputPath, outputPath, effectiveSpec, settings, ct);

        if (ext is "docx" or "xlsx" or "pptx")
            return await Task.Run(() => WriteOfficeMetadata(inputPath, outputPath, effectiveSpec), ct);

        throw new NotSupportedException($"Metadata editing is not supported for .{ext} files.");
    }

    private static string MapBatchKeyForTarget(string key, FileCategory category, string ext)
    {
        if (category == FileCategory.Audio && key.Equals("Author", StringComparison.OrdinalIgnoreCase))
            return "artist";
        if (category == FileCategory.Image && key.Equals("Description", StringComparison.OrdinalIgnoreCase))
            return "Subject";
        if (category == FileCategory.Pdf && key.Equals("Description", StringComparison.OrdinalIgnoreCase))
            return "Subject";
        if (category is FileCategory.Video or FileCategory.Audio)
            return key.ToLowerInvariant();
        if (ext is "docx" or "xlsx" or "pptx" && key.Equals("Comment", StringComparison.OrdinalIgnoreCase))
            return "Description";
        return key;
    }

    // =========================================================================
    // AUDIO & VIDEO (FFmpeg ffmetadata + lossless -c copy)
    // =========================================================================
    private static async Task<MetadataSnapshot> ReadMediaMetadataAsync(string filePath, bool isVideo, CancellationToken ct)
    {
        var editable = new List<MetadataEntry>();
        var raw = BuildFileInfoDetails(filePath);
        var suggestedKeys = isVideo ? VideoSuggestedKeys : AudioSuggestedKeys;
        var suggestedSet = new HashSet<string>(suggestedKeys, StringComparer.OrdinalIgnoreCase);
        var ffmpeg = EngineLocator.Find(EngineKind.Ffmpeg);

        if (ffmpeg != null)
        {
            var (stdout, stderr) = await RunCaptureAsync(ffmpeg, ["-hide_banner", "-i", filePath, "-f", "ffmetadata", "-"], ct);

            var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            bool inGlobalSection = true;
            foreach (var rawLine in lines)
            {
                if (rawLine.StartsWith(';') || rawLine.StartsWith('#')) continue;
                if (rawLine.StartsWith('[')) { inGlobalSection = false; continue; }
                if (!inGlobalSection) continue;

                int eq = FindUnescapedEquals(rawLine);
                if (eq <= 0) continue;

                string key = UnescapeFfMeta(rawLine[..eq].Trim());
                string val = UnescapeFfMeta(rawLine[(eq + 1)..].Trim());
                if (string.IsNullOrWhiteSpace(key)) continue;

                // Keep container brand internals in raw info instead of editable user tags
                if (key.Equals("major_brand", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("minor_version", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("compatible_brands", StringComparison.OrdinalIgnoreCase))
                {
                    raw.Add(new MetadataEntry(key, val));
                    continue;
                }

                var (sens, tag) = ClassifySensitivity(key);
                editable.Add(new MetadataEntry(key, val, sens, tag, IsCustom: !suggestedSet.Contains(key)));
            }

            foreach (var line in stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("Duration:") || trimmed.StartsWith("Stream #"))
                {
                    int colon = trimmed.IndexOf(':');
                    if (colon > 0)
                        raw.Add(new MetadataEntry(trimmed[..colon].Trim(), trimmed[(colon + 1)..].Trim()));
                }
            }
        }

        // Order standard suggested keys cleanly first, followed by any existing custom tags
        var ordered = new List<MetadataEntry>();
        foreach (var k in suggestedKeys)
        {
            var match = editable.FirstOrDefault(e => e.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                ordered.Add(match with { IsCustom = false });
            }
            else
            {
                var (sens, tag) = ClassifySensitivity(k);
                ordered.Add(new MetadataEntry(k, string.Empty, sens, tag, IsCustom: false));
            }
        }

        foreach (var extra in editable)
        {
            if (!ordered.Any(o => o.Key.Equals(extra.Key, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(extra with { IsCustom = true });
        }

        bool hasGps = ordered.Any(e => e.SensitivityTag == "GPS" && !string.IsNullOrWhiteSpace(e.Value));
        bool hasSens = ordered.Any(e => e.IsSensitive && !string.IsNullOrWhiteSpace(e.Value));
        return new MetadataSnapshot(ordered, raw, hasGps, hasSens, SupportsCustomKeys: true, IsEditable: true);
    }

    private static async Task<string> WriteMediaMetadataAsync(
        string inputPath,
        string outputPath,
        MetadataEditSpec spec,
        AppSettings settings,
        CancellationToken ct)
    {
        var ffmpeg = EngineLocator.Require(EngineKind.Ffmpeg, "FFmpeg");
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var category = WheelCatalog.DetectCategory(inputPath);

        int rotationCw = 0;
        if (category == FileCategory.Video)
        {
            var meta = await VideoEditProcessor.ProbeAsync(inputPath, ct);
            rotationCw = meta.RotationCw;
        }

        List<string> BuildArgs(bool useModernDisplayRotation, bool useLegacyRotateTag, bool videoAudioOnlyMap)
        {
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };

            if (useModernDisplayRotation && rotationCw != 0)
            {
                int ccw = rotationCw == 180 ? 180 : (rotationCw == 90 ? -90 : 90);
                args.AddRange(["-display_rotation:v:0", ccw.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }

            args.AddRange(["-i", inputPath]);
            if (videoAudioOnlyMap)
                args.AddRange(["-map", "0:v?", "-map", "0:a?"]);
            else
                args.AddRange(["-map", "0"]);

            args.AddRange(["-c", "copy", "-map_metadata", "-1"]);

            if (useLegacyRotateTag && rotationCw != 0)
            {
                args.AddRange(["-metadata:s:v:0", $"rotate={rotationCw}"]);
            }

            if (spec.ScrubAll)
            {
                args.AddRange(["-map_chapters", "-1"]);
            }
            else
            {
                foreach (var field in spec.Fields)
                {
                    if (string.IsNullOrWhiteSpace(field.Key) || string.IsNullOrWhiteSpace(field.Value)) continue;
                    args.Add("-metadata");
                    args.Add($"{field.Key.Trim()}={field.Value}");
                }
            }

            if (ext == "mp3")
                args.AddRange(["-id3v2_version", "3"]);
            else if (ext is "mp4" or "mov" or "m4a")
                args.AddRange(["-movflags", "+use_metadata_tags+faststart"]);

            args.Add(outputPath);
            return args;
        }

        var res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(rotationCw != 0, false, false), settings, ct);
        if ((res.ExitCode != 0 || !File.Exists(outputPath)) && rotationCw != 0)
        {
            res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(false, true, false), settings, ct);
        }
        if (res.ExitCode != 0 || !File.Exists(outputPath))
        {
            res = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(rotationCw != 0, false, true), settings, ct);
        }

        if (res.ExitCode != 0 || !File.Exists(outputPath))
            throw new InvalidOperationException($"FFmpeg failed to update metadata (exit code {res.ExitCode}).");

        return outputPath;
    }

    // =========================================================================
    // IMAGES (WPF Standard Metadata + PNG tEXt + JPEG XMP + ImageMagick EXIF)
    // =========================================================================
    private static async Task<MetadataSnapshot> ReadImageMetadataAsync(string filePath, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var customFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = BuildFileInfoDetails(filePath);
        var ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        var stdSet = new HashSet<string>(ImageEditableKeys, StringComparer.OrdinalIgnoreCase);

        byte[] fileBytes = [];
        try
        {
            fileBytes = await File.ReadAllBytesAsync(filePath, ct);
            using var ms = new MemoryStream(fileBytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            raw.Add(new MetadataEntry("Dimensions", $"{frame.PixelWidth} x {frame.PixelHeight} px"));

            if (frame.Metadata is BitmapMetadata meta)
            {
                TryStore(values, "Title", () => meta.Title);
                TryStore(values, "Author", () => meta.Author is { Count: > 0 } ? string.Join("; ", meta.Author) : null);
                TryStore(values, "Subject", () => meta.Subject);
                TryStore(values, "Comment", () => meta.Comment);
                TryStore(values, "Copyright", () => meta.Copyright);
                TryStore(values, "Keywords", () => meta.Keywords is { Count: > 0 } ? string.Join("; ", meta.Keywords) : null);
                TryStore(values, "Software", () => meta.ApplicationName);

                TryAddRaw(raw, "Camera Make", () => meta.CameraManufacturer);
                TryAddRaw(raw, "Camera Model", () => meta.CameraModel);
                TryAddRaw(raw, "Date Taken", () => meta.DateTaken);
            }
        }
        catch { }

        // Read custom PNG tEXt chunks or JPEG Clementine XMP tags
        if (fileBytes.Length > 8)
        {
            if (ext == "png")
            {
                foreach (var (k, v) in ReadPngTextChunks(fileBytes))
                {
                    if (k.Equals("Description", StringComparison.OrdinalIgnoreCase) && !values.ContainsKey("Subject"))
                        values["Subject"] = v;
                    else if (stdSet.Contains(k))
                        values.TryAdd(k, v);
                    else
                        customFields[k] = v;
                }
            }
            else if (ext is "jpg" or "jpeg")
            {
                foreach (var (k, v) in ReadJpegCustomXmpTags(fileBytes))
                {
                    if (stdSet.Contains(k))
                        values.TryAdd(k, v);
                    else
                        customFields[k] = v;
                }
            }
        }

        // ImageMagick deep EXIF / GPS / custom properties scan
        var magick = EngineLocator.Find(EngineKind.ImageMagick);
        if (magick != null)
        {
            var (stdout, _) = await RunCaptureAsync(magick, ["identify", "-format", "%[EXIF:*]\n%[comment]", filePath], ct);
            foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string k = line[..eq].Trim();
                string v = line[(eq + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(v)) continue;

                if (k.Equals("exif:Artist", StringComparison.OrdinalIgnoreCase) && !values.ContainsKey("Author"))
                    values["Author"] = v;
                else if (k.Equals("exif:Copyright", StringComparison.OrdinalIgnoreCase) && !values.ContainsKey("Copyright"))
                    values["Copyright"] = v;
                else if (k.Equals("exif:ImageDescription", StringComparison.OrdinalIgnoreCase) && !values.ContainsKey("Subject"))
                    values["Subject"] = v;
                else if (k.Equals("exif:Software", StringComparison.OrdinalIgnoreCase) && !values.ContainsKey("Software"))
                    values["Software"] = v;

                if (!raw.Any(r => r.Key.Equals(k, StringComparison.OrdinalIgnoreCase)))
                {
                    var (sens, tag) = ClassifySensitivity(k);
                    raw.Add(new MetadataEntry(k, v, sens, tag));
                }
            }
        }

        var editable = new List<MetadataEntry>();
        foreach (var key in ImageEditableKeys)
        {
            values.TryGetValue(key, out var val);
            var (sens, tag) = ClassifySensitivity(key);
            editable.Add(new MetadataEntry(key, val ?? string.Empty, sens, tag, IsCustom: false));
        }

        foreach (var kv in customFields)
        {
            var (sens, tag) = ClassifySensitivity(kv.Key);
            editable.Add(new MetadataEntry(kv.Key, kv.Value, sens, tag, IsCustom: true));
        }

        bool hasGps = raw.Any(r => r.SensitivityTag == "GPS") || editable.Any(e => e.SensitivityTag == "GPS" && !string.IsNullOrWhiteSpace(e.Value));
        bool hasSens = raw.Any(r => r.IsSensitive) || editable.Any(e => e.IsSensitive && !string.IsNullOrWhiteSpace(e.Value));
        return new MetadataSnapshot(editable, raw, hasGps, hasSens, SupportsCustomKeys: true, IsEditable: true);
    }

    private static async Task<string> WriteImageMetadataAsync(
        string inputPath,
        string outputPath,
        MetadataEditSpec spec,
        AppSettings settings,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var magick = EngineLocator.Find(EngineKind.ImageMagick);
        var stdSet = new HashSet<string>(ImageEditableKeys, StringComparer.OrdinalIgnoreCase);

        if (spec.ScrubAll || spec.Fields.All(f => string.IsNullOrWhiteSpace(f.Value)))
        {
            if (magick != null)
            {
                var args = new List<string> { inputPath, "-auto-orient", "-strip" };
                if (ext is "jpg" or "jpeg") args.AddRange(["-quality", "95"]);
                args.Add(outputPath);

                var res = await ProcessRunner.RunAsync(magick, args, settings, ct);
                if (res.ExitCode == 0 && File.Exists(outputPath))
                    return outputPath;
            }
        }

        string workingSource = inputPath;
        string? tempStripped = null;

        try
        {
            if (spec.StripHiddenExtras && magick != null && ext is "jpg" or "jpeg" or "png" or "tif" or "tiff")
            {
                tempStripped = Path.Combine(Path.GetTempPath(), $"clementine_mstrip_{Guid.NewGuid():N}.{ext}");
                var stripArgs = new List<string> { inputPath, "-auto-orient", "-strip" };
                if (ext is "jpg" or "jpeg") stripArgs.AddRange(["-quality", "95"]);
                stripArgs.Add(tempStripped);

                var res = await ProcessRunner.RunAsync(magick, stripArgs, settings, ct);
                if (res.ExitCode == 0 && File.Exists(tempStripped))
                    workingSource = tempStripped;
            }

            var customEntries = spec.ScrubAll
                ? new List<MetadataEntry>()
                : spec.Fields
                    .Where(f => !string.IsNullOrWhiteSpace(f.Key) && !string.IsNullOrWhiteSpace(f.Value) && !stdSet.Contains(f.Key.Trim()))
                    .ToList();

            if (ext is "jpg" or "jpeg" or "png" or "tif" or "tiff")
            {
                await RunOnStaAsync(() =>
                {
                    var bytes = File.ReadAllBytes(workingSource);
                    using var ms = new MemoryStream(bytes);
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames[0];
                    BitmapSource orientedFrame = PhotoEditProcessor.ApplyExifOrientation(frame);

                    string formatKey = ext is "jpg" or "jpeg" ? "jpg" : (ext is "tif" or "tiff" ? "tiff" : "png");
                    var meta = new BitmapMetadata(formatKey);
                    var dict = spec.Fields
                        .Where(f => !string.IsNullOrWhiteSpace(f.Value))
                        .ToDictionary(f => f.Key.Trim(), f => f.Value, StringComparer.OrdinalIgnoreCase);

                    if (!spec.ScrubAll)
                    {
                        if (formatKey == "png")
                        {
                            TrySetPngText(meta, "Title", dict.GetValueOrDefault("Title"));
                            TrySetPngText(meta, "Author", dict.GetValueOrDefault("Author"));
                            TrySetPngText(meta, "Description", dict.GetValueOrDefault("Subject"));
                            TrySetPngText(meta, "Comment", dict.GetValueOrDefault("Comment"));
                            TrySetPngText(meta, "Copyright", dict.GetValueOrDefault("Copyright"));
                            TrySetPngText(meta, "Keywords", dict.GetValueOrDefault("Keywords"));
                            TrySetPngText(meta, "Software", dict.GetValueOrDefault("Software"));

                            foreach (var custom in customEntries)
                                TrySetPngText(meta, custom.Key.Trim(), custom.Value);
                        }
                        else
                        {
                            TrySet(() => { if (dict.TryGetValue("Title", out var v)) meta.Title = v; });
                            TrySet(() => { if (dict.TryGetValue("Author", out var v)) meta.Author = new System.Collections.ObjectModel.ReadOnlyCollection<string>([v]); });
                            TrySet(() => { if (dict.TryGetValue("Subject", out var v)) meta.Subject = v; });
                            TrySet(() => { if (dict.TryGetValue("Comment", out var v)) meta.Comment = v; });
                            TrySet(() => { if (dict.TryGetValue("Copyright", out var v)) meta.Copyright = v; });
                            TrySet(() =>
                            {
                                if (dict.TryGetValue("Keywords", out var v))
                                {
                                    var kw = v.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                    if (kw.Length > 0) meta.Keywords = new System.Collections.ObjectModel.ReadOnlyCollection<string>(kw);
                                }
                            });
                            TrySet(() => { if (dict.TryGetValue("Software", out var v)) meta.ApplicationName = v; });
                        }
                    }

                    BitmapEncoder encoder = formatKey switch
                    {
                        "jpg"  => new JpegBitmapEncoder { QualityLevel = 95 },
                        "tiff" => new TiffBitmapEncoder(),
                        _      => new PngBitmapEncoder()
                    };

                    encoder.Frames.Add(BitmapFrame.Create(orientedFrame, null, meta, null));
                    using var fs = File.Create(outputPath);
                    encoder.Save(fs);
                    return true;
                });

                // Embed custom fields into a spec-compliant XMP APP1 packet for JPEGs
                if (ext is "jpg" or "jpeg" && customEntries.Count > 0)
                {
                    InjectJpegCustomXmpTags(outputPath, customEntries);
                }

                return outputPath;
            }

            // Fallback for WebP / HEIC / GIF via ImageMagick
            var reqMagick = EngineLocator.Require(EngineKind.ImageMagick, "ImageMagick");
            var mArgs = new List<string> { inputPath, "-auto-orient", "-strip" };
            if (!spec.ScrubAll)
            {
                foreach (var f in spec.Fields.Where(x => !string.IsNullOrWhiteSpace(x.Key) && !string.IsNullOrWhiteSpace(x.Value)))
                {
                    mArgs.Add("-set");
                    mArgs.Add(f.Key.Trim());
                    mArgs.Add(f.Value);
                }
            }
            mArgs.Add(outputPath);

            var mRes = await ProcessRunner.RunAsync(reqMagick, mArgs, settings, ct);
            if (mRes.ExitCode != 0 || !File.Exists(outputPath))
                throw new InvalidOperationException($"ImageMagick failed to write metadata (exit code {mRes.ExitCode}).");

            return outputPath;
        }
        finally
        {
            if (tempStripped != null)
            {
                try { if (File.Exists(tempStripped)) File.Delete(tempStripped); } catch { }
            }
        }
    }

    // =========================================================================
    // PDF (QPDF inspect + Ghostscript pdfmark rewrite/scrub + custom /Info keys)
    // =========================================================================
    private static async Task<MetadataSnapshot> ReadPdfMetadataAsync(string filePath, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var customValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = BuildFileInfoDetails(filePath);
        var stdSet = new HashSet<string>(PdfEditableKeys, StringComparer.OrdinalIgnoreCase);

        var qpdf = EngineLocator.Find(EngineKind.Qpdf);
        if (qpdf != null)
        {
            var (pagesOut, _) = await RunCaptureAsync(qpdf, ["--show-npages", filePath], ct);
            if (!string.IsNullOrWhiteSpace(pagesOut))
                raw.Add(new MetadataEntry("Pages", pagesOut.Trim()));

            var (trailerOut, _) = await RunCaptureAsync(qpdf, ["--show-object=trailer", filePath], ct);
            var infoRef = Regex.Match(trailerOut, @"/Info\s+(\d+)\s+\d+\s+R");
            if (infoRef.Success)
            {
                var (infoDict, _) = await RunCaptureAsync(qpdf, [$"--show-object={infoRef.Groups[1].Value}", filePath], ct);
                foreach (Match m in Regex.Matches(infoDict, @"/([A-Za-z0-9_\-\.]+)\s*\(((?:\\.|[^\\)])*)\)"))
                {
                    string key = m.Groups[1].Value;
                    string val = UnescapePdfString(m.Groups[2].Value);
                    if (key is "CreationDate" or "ModDate" or "Trapped")
                    {
                        if (!string.IsNullOrWhiteSpace(val))
                            raw.Add(new MetadataEntry(key, val));
                    }
                    else if (stdSet.Contains(key))
                    {
                        values[key] = val;
                    }
                    else if (!string.IsNullOrWhiteSpace(val))
                    {
                        customValues[key] = val;
                    }
                }
            }
        }

        var editable = new List<MetadataEntry>();
        foreach (var key in PdfEditableKeys)
        {
            values.TryGetValue(key, out var val);
            var (sens, tag) = ClassifySensitivity(key);
            editable.Add(new MetadataEntry(key, val ?? string.Empty, sens, tag, IsCustom: false));
        }
        foreach (var kv in customValues)
        {
            var (sens, tag) = ClassifySensitivity(kv.Key);
            editable.Add(new MetadataEntry(kv.Key, kv.Value, sens, tag, IsCustom: true));
        }

        bool hasSens = editable.Any(e => e.IsSensitive && !string.IsNullOrWhiteSpace(e.Value));
        return new MetadataSnapshot(editable, raw, HasGpsData: false, hasSens, SupportsCustomKeys: true, IsEditable: true);
    }

    private static async Task<string> WritePdfMetadataAsync(
        string inputPath,
        string outputPath,
        MetadataEditSpec spec,
        AppSettings settings,
        CancellationToken ct)
    {
        var gs = EngineLocator.Require(EngineKind.Ghostscript, "Ghostscript");
        string pdfmarkPath = Path.Combine(Path.GetTempPath(), $"clementine_docinfo_{Guid.NewGuid():N}.ps");

        try
        {
            var dict = spec.ScrubAll
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : spec.Fields
                    .Where(f => !string.IsNullOrWhiteSpace(f.Key))
                    .GroupBy(f => f.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Last().Value ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            var writtenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            sb.AppendLine("[");

            foreach (var key in PdfEditableKeys)
            {
                string val = dict.TryGetValue(key, out var v) ? EscapePdfString(v) : string.Empty;
                sb.AppendLine($"  /{key} ({val})");
                writtenKeys.Add(key);
            }

            if (!spec.ScrubAll)
            {
                foreach (var kv in dict)
                {
                    if (writtenKeys.Contains(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                    string safeKey = SanitizePdfName(kv.Key);
                    if (string.IsNullOrEmpty(safeKey) || writtenKeys.Contains(safeKey)) continue;
                    sb.AppendLine($"  /{safeKey} ({EscapePdfString(kv.Value)})");
                    writtenKeys.Add(safeKey);
                }
            }

            sb.AppendLine("  /DOCINFO pdfmark");
            await File.WriteAllTextAsync(pdfmarkPath, sb.ToString(), Encoding.ASCII, ct);

            var args = new[]
            {
                "-q", "-dNOPAUSE", "-dBATCH", "-dSAFER",
                "-sDEVICE=pdfwrite",
                "-dCompatibilityLevel=1.7",
                $"-sOutputFile={outputPath}",
                inputPath,
                pdfmarkPath
            };

            var res = await ProcessRunner.RunAsync(gs, args, settings, ct);
            if (res.ExitCode != 0 || !File.Exists(outputPath))
                throw new InvalidOperationException($"Ghostscript failed to update PDF metadata (exit code {res.ExitCode}).");

            return outputPath;
        }
        finally
        {
            try { if (File.Exists(pdfmarkPath)) File.Delete(pdfmarkPath); } catch { }
        }
    }

    // =========================================================================
    // OFFICE OPENXML (.docx / .xlsx / .pptx — core.xml + custom.xml)
    // =========================================================================
    private static MetadataSnapshot ReadOfficeMetadata(string filePath)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var customValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = BuildFileInfoDetails(filePath);

        try
        {
            using var zip = ZipFile.OpenRead(filePath);
            var coreEntry = zip.GetEntry("docProps/core.xml");
            if (coreEntry != null)
            {
                using var stream = coreEntry.Open();
                var doc = XDocument.Load(stream);
                XNamespace dc = "http://purl.org/dc/elements/1.1/";
                XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
                XNamespace dcterms = "http://purl.org/dc/terms/";

                var root = doc.Root;
                if (root != null)
                {
                    values["Title"]          = root.Element(dc + "title")?.Value ?? "";
                    values["Author"]         = root.Element(dc + "creator")?.Value ?? "";
                    values["Subject"]        = root.Element(dc + "subject")?.Value ?? "";
                    values["Description"]    = root.Element(dc + "description")?.Value ?? "";
                    values["Keywords"]       = root.Element(cp + "keywords")?.Value ?? "";
                    values["LastModifiedBy"] = root.Element(cp + "lastModifiedBy")?.Value ?? "";

                    var created = root.Element(dcterms + "created")?.Value;
                    var modified = root.Element(dcterms + "modified")?.Value;
                    if (!string.IsNullOrWhiteSpace(created)) raw.Add(new MetadataEntry("Created", created));
                    if (!string.IsNullOrWhiteSpace(modified)) raw.Add(new MetadataEntry("Modified", modified));
                }
            }

            var customEntry = zip.GetEntry("docProps/custom.xml");
            if (customEntry != null)
            {
                using var stream = customEntry.Open();
                var doc = XDocument.Load(stream);
                foreach (var prop in doc.Descendants().Where(e => e.Name.LocalName == "property"))
                {
                    string? name = prop.Attribute("name")?.Value?.Trim();
                    string? val = prop.Elements().FirstOrDefault()?.Value;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(val))
                        customValues[name] = val;
                }
            }
        }
        catch { }

        var editable = new List<MetadataEntry>();
        foreach (var key in OfficeEditableKeys)
        {
            values.TryGetValue(key, out var val);
            var (sens, tag) = ClassifySensitivity(key);
            editable.Add(new MetadataEntry(key, val ?? string.Empty, sens, tag, IsCustom: false));
        }

        foreach (var kv in customValues)
        {
            var (sens, tag) = ClassifySensitivity(kv.Key);
            editable.Add(new MetadataEntry(kv.Key, kv.Value, sens, tag, IsCustom: true));
        }

        bool hasSens = editable.Any(e => e.IsSensitive && !string.IsNullOrWhiteSpace(e.Value));
        return new MetadataSnapshot(editable, raw, HasGpsData: false, hasSens, SupportsCustomKeys: true, IsEditable: true);
    }

    private static string WriteOfficeMetadata(string inputPath, string outputPath, MetadataEditSpec spec)
    {
        File.Copy(inputPath, outputPath, overwrite: true);

        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Update);
        var coreEntry = zip.GetEntry("docProps/core.xml");
        var stdSet = new HashSet<string>(OfficeEditableKeys, StringComparer.OrdinalIgnoreCase);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XDocument doc;

        if (coreEntry != null)
        {
            using (var s = coreEntry.Open())
                doc = XDocument.Load(s);
            coreEntry.Delete();
        }
        else
        {
            doc = new XDocument(new XElement(cp + "coreProperties",
                new XAttribute(XNamespace.Xmlns + "cp", cp),
                new XAttribute(XNamespace.Xmlns + "dc", dc)));
        }

        var root = doc.Root!;
        var dict = spec.ScrubAll
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : spec.Fields
                .Where(f => !string.IsNullOrWhiteSpace(f.Key))
                .GroupBy(f => f.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Value ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        void SetOrRemove(XName name, string key)
        {
            var el = root.Element(name);
            string val = dict.TryGetValue(key, out var v) ? v.Trim() : string.Empty;
            if (string.IsNullOrEmpty(val))
                el?.Remove();
            else if (el != null)
                el.Value = val;
            else
                root.Add(new XElement(name, val));
        }

        SetOrRemove(dc + "title", "Title");
        SetOrRemove(dc + "creator", "Author");
        SetOrRemove(dc + "subject", "Subject");
        SetOrRemove(dc + "description", "Description");
        SetOrRemove(cp + "keywords", "Keywords");
        SetOrRemove(cp + "lastModifiedBy", "LastModifiedBy");

        var updatedEntry = zip.CreateEntry("docProps/core.xml");
        using (var ws = updatedEntry.Open())
            doc.Save(ws);

        // Update or create docProps/custom.xml for custom fields (Word/Excel/PowerPoint Custom Properties)
        var customProps = spec.ScrubAll
            ? new List<KeyValuePair<string, string>>()
            : dict.Where(kv => !stdSet.Contains(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value)).ToList();

        var existingCustom = zip.GetEntry("docProps/custom.xml");
        if (customProps.Count > 0 || existingCustom != null)
        {
            existingCustom?.Delete();

            XNamespace cns = "http://schemas.openxmlformats.org/officeDocument/2006/custom-properties";
            XNamespace vt = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
            var propsRoot = new XElement(cns + "Properties",
                new XAttribute(XNamespace.Xmlns + "vt", vt));

            int pid = 2;
            foreach (var kv in customProps)
            {
                propsRoot.Add(new XElement(cns + "property",
                    new XAttribute("fmtid", "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}"),
                    new XAttribute("pid", pid++),
                    new XAttribute("name", kv.Key),
                    new XElement(vt + "lpwstr", kv.Value)));
            }

            var newCustom = zip.CreateEntry("docProps/custom.xml");
            using (var ws = newCustom.Open())
                new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), propsRoot).Save(ws);

            if (customProps.Count > 0)
                EnsureOfficeCustomPropRegistration(zip);
        }

        if (spec.ScrubAll)
        {
            var appEntry = zip.GetEntry("docProps/app.xml");
            if (appEntry != null)
            {
                try
                {
                    XDocument appDoc;
                    using (var s = appEntry.Open()) appDoc = XDocument.Load(s);
                    foreach (var el in appDoc.Descendants().Where(e => e.Name.LocalName is "Company" or "Manager" or "Application"))
                        el.Value = string.Empty;
                    appEntry.Delete();
                    var newApp = zip.CreateEntry("docProps/app.xml");
                    using var ws = newApp.Open();
                    appDoc.Save(ws);
                }
                catch { }
            }
        }

        return outputPath;
    }

    private static void EnsureOfficeCustomPropRegistration(ZipArchive zip)
    {
        // 1. Register in [Content_Types].xml
        var ctEntry = zip.GetEntry("[Content_Types].xml");
        if (ctEntry != null)
        {
            try
            {
                XDocument ctDoc;
                using (var s = ctEntry.Open()) ctDoc = XDocument.Load(s);
                var ctRoot = ctDoc.Root;
                if (ctRoot != null)
                {
                    var ns = ctRoot.Name.Namespace;
                    bool exists = ctRoot.Elements(ns + "Override")
                        .Any(e => string.Equals(e.Attribute("PartName")?.Value, "/docProps/custom.xml", StringComparison.OrdinalIgnoreCase));
                    if (!exists)
                    {
                        ctRoot.Add(new XElement(ns + "Override",
                            new XAttribute("PartName", "/docProps/custom.xml"),
                            new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.custom-properties+xml")));
                        ctEntry.Delete();
                        var updated = zip.CreateEntry("[Content_Types].xml");
                        using var ws = updated.Open();
                        ctDoc.Save(ws);
                    }
                }
            }
            catch { }
        }

        // 2. Register in _rels/.rels
        var relsEntry = zip.GetEntry("_rels/.rels");
        if (relsEntry != null)
        {
            try
            {
                XDocument relsDoc;
                using (var s = relsEntry.Open()) relsDoc = XDocument.Load(s);
                var relsRoot = relsDoc.Root;
                if (relsRoot != null)
                {
                    var ns = relsRoot.Name.Namespace;
                    const string customType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/custom-properties";
                    bool exists = relsRoot.Elements(ns + "Relationship")
                        .Any(e => string.Equals(e.Attribute("Type")?.Value, customType, StringComparison.OrdinalIgnoreCase));
                    if (!exists)
                    {
                        var usedIds = new HashSet<string>(
                            relsRoot.Elements(ns + "Relationship").Select(e => e.Attribute("Id")?.Value ?? ""),
                            StringComparer.OrdinalIgnoreCase);
                        int n = 1;
                        while (usedIds.Contains($"rId{n}")) n++;

                        relsRoot.Add(new XElement(ns + "Relationship",
                            new XAttribute("Id", $"rId{n}"),
                            new XAttribute("Type", customType),
                            new XAttribute("Target", "docProps/custom.xml")));
                        relsEntry.Delete();
                        var updated = zip.CreateEntry("_rels/.rels");
                        using var ws = updated.Open();
                        relsDoc.Save(ws);
                    }
                }
            }
            catch { }
        }
    }

    // =========================================================================
    // PNG tEXt & JPEG XMP CUSTOM TAG HELPERS
    // =========================================================================
    private static List<(string Key, string Value)> ReadPngTextChunks(byte[] data)
    {
        var result = new List<(string, string)>();
        if (data.Length < 16 || data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47)
            return result;

        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            uint len = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) | data[pos + 3];
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int dataStart = pos + 8;
            if (len > int.MaxValue || dataStart + (int)len + 4 > data.Length) break;

            if (type == "tEXt" && len > 1)
            {
                int nul = Array.IndexOf(data, (byte)0, dataStart, (int)len);
                if (nul > dataStart)
                {
                    string key = Encoding.Latin1.GetString(data, dataStart, nul - dataStart);
                    string val = Encoding.Latin1.GetString(data, nul + 1, dataStart + (int)len - (nul + 1));
                    if (!string.IsNullOrWhiteSpace(key))
                        result.Add((key, val));
                }
            }
            else if (type == "IEND")
            {
                break;
            }

            pos = dataStart + (int)len + 4;
        }
        return result;
    }

    private static List<(string Key, string Value)> ReadJpegCustomXmpTags(byte[] data)
    {
        var result = new List<(string, string)>();
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return result;

        int pos = 2;
        while (pos + 4 <= data.Length && data[pos] == 0xFF)
        {
            byte marker = data[pos + 1];
            if (marker == 0xDA || marker == 0xD9) break; // SOS / EOI
            if (marker == 0xFF) { pos++; continue; }

            int segLen = (data[pos + 2] << 8) | data[pos + 3];
            if (segLen < 2 || pos + 2 + segLen > data.Length) break;

            if (marker == 0xE1 && segLen - 2 > XmpApp1Header.Length &&
                StartsWithBytes(data, pos + 4, XmpApp1Header))
            {
                int xmlStart = pos + 4 + XmpApp1Header.Length;
                int xmlLen = segLen - 2 - XmpApp1Header.Length;
                try
                {
                    string xml = Encoding.UTF8.GetString(data, xmlStart, xmlLen).TrimEnd('\0');
                    var doc = XDocument.Parse(xml);
                    foreach (var tagEl in doc.Descendants(ClementineXmpNs + "Tag"))
                    {
                        string? name = tagEl.Attribute("name")?.Value?.Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            result.Add((name, tagEl.Value));
                    }
                }
                catch { }
            }

            pos += 2 + segLen;
        }

        return result;
    }

    private static void InjectJpegCustomXmpTags(string jpegPath, IReadOnlyList<MetadataEntry> customEntries)
    {
        var data = File.ReadAllBytes(jpegPath);
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return;

        XNamespace x = "adobe:ns:meta/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

        var desc = new XElement(rdf + "Description",
            new XAttribute(rdf + "about", ""),
            new XAttribute(XNamespace.Xmlns + "clem", ClementineXmpNs));

        foreach (var entry in customEntries)
        {
            desc.Add(new XElement(ClementineXmpNs + "Tag",
                new XAttribute("name", entry.Key.Trim()),
                entry.Value));
        }

        var xmpDoc = new XDocument(
            new XElement(x + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", x),
                new XElement(rdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", rdf),
                    desc)));

        byte[] xmlBytes = Encoding.UTF8.GetBytes(xmpDoc.ToString(SaveOptions.DisableFormatting));
        int payloadLen = XmpApp1Header.Length + xmlBytes.Length;
        if (payloadLen + 2 > ushort.MaxValue) return;

        using var ms = new MemoryStream(data.Length + payloadLen + 4);
        ms.Write(data, 0, 2); // SOI (FF D8)

        // Write our new APP1 XMP segment
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1);
        int segLen = payloadLen + 2;
        ms.WriteByte((byte)((segLen >> 8) & 0xFF));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(XmpApp1Header, 0, XmpApp1Header.Length);
        ms.Write(xmlBytes, 0, xmlBytes.Length);

        // Copy remaining JPEG segments, skipping any prior Clementine XMP segment
        int pos = 2;
        while (pos + 4 <= data.Length && data[pos] == 0xFF)
        {
            byte marker = data[pos + 1];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker == 0xFF) { ms.WriteByte(0xFF); pos++; continue; }

            int curLen = (data[pos + 2] << 8) | data[pos + 3];
            if (curLen < 2 || pos + 2 + curLen > data.Length) break;

            bool isPriorClemXmp = marker == 0xE1 &&
                curLen - 2 > XmpApp1Header.Length &&
                StartsWithBytes(data, pos + 4, XmpApp1Header) &&
                Encoding.UTF8.GetString(data, pos + 4 + XmpApp1Header.Length, curLen - 2 - XmpApp1Header.Length)
                    .Contains("http://clementine.app/ns/1.0/", StringComparison.Ordinal);

            if (!isPriorClemXmp)
                ms.Write(data, pos, 2 + curLen);

            pos += 2 + curLen;
        }

        if (pos < data.Length)
            ms.Write(data, pos, data.Length - pos);

        File.WriteAllBytes(jpegPath, ms.ToArray());
    }

    private static bool StartsWithBytes(byte[] buffer, int offset, byte[] prefix)
    {
        if (offset + prefix.Length > buffer.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (buffer[offset + i] != prefix[i]) return false;
        return true;
    }

    // =========================================================================
    // HELPERS
    // =========================================================================
    private static List<MetadataEntry> BuildFileInfoDetails(string filePath)
    {
        var list = new List<MetadataEntry>();
        try
        {
            var fi = new FileInfo(filePath);
            list.Add(new MetadataEntry("File Name", fi.Name));
            list.Add(new MetadataEntry("File Size", FormatBytes(fi.Length)));
            list.Add(new MetadataEntry("Modified", fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")));
        }
        catch { }
        return list;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]}";
    }

    private static void TryStore(Dictionary<string, string> map, string key, Func<string?> getter)
    {
        try
        {
            var val = getter();
            if (!string.IsNullOrWhiteSpace(val)) map[key] = val.Trim();
        }
        catch { }
    }

    private static void TryAddRaw(List<MetadataEntry> raw, string key, Func<string?> getter)
    {
        try
        {
            var val = getter();
            if (!string.IsNullOrWhiteSpace(val))
            {
                var (sens, tag) = ClassifySensitivity(key);
                raw.Add(new MetadataEntry(key, val.Trim(), sens, tag));
            }
        }
        catch { }
    }

    private static void TrySet(Action action)
    {
        try { action(); } catch { }
    }

    private static void TrySetPngText(BitmapMetadata meta, string keyword, string? val)
    {
        if (string.IsNullOrWhiteSpace(keyword) || string.IsNullOrWhiteSpace(val)) return;
        try { meta.SetQuery($"/tEXt/{{str={keyword}}}", val); } catch { }
    }

    private static string SanitizePdfName(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (char c in key.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
                sb.Append(c);
            else if (char.IsWhiteSpace(c))
                sb.Append('_');
        }
        return sb.ToString();
    }

    private static int FindUnescapedEquals(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '=') return i;
        }
        return -1;
    }

    private static string UnescapeFfMeta(string s) =>
        s.Replace("\\=", "=").Replace("\\;", ";").Replace("\\#", "#").Replace("\\\n", "\n").Replace("\\\\", "\\");

    private static string EscapePdfString(string s) =>
        s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)").Replace("\r", " ").Replace("\n", " ");

    private static string UnescapePdfString(string s) =>
        s.Replace("\\(", "(").Replace("\\)", ")").Replace("\\\\", "\\");

    private static async Task<(string StdOut, string StdErr)> RunCaptureAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null) return ("", "");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        try { await proc.WaitForExitAsync(ct); } catch { }

        return (await outTask, await errTask);
    }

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