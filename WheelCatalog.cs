using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Clementine;

public sealed record WheelSlice(string Id, string Label, string SubLabel);

public enum FileCategory
{
    Image,
    Video,
    Audio,
    Pdf,
    Document,
    Subtitle,
    Archive,
    Unknown
}

public static class WheelCatalog
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".tif", ".tiff", ".bmp", ".svg", ".gif" };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v" };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".wav", ".flac", ".ogg", ".opus", ".aiff", ".aif" };

    private static readonly HashSet<string> DocExts = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".docx", ".md", ".rtf" };

    private static readonly HashSet<string> SubtitleExts = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".vtt" };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".tar", ".gz", ".tgz", ".rar", ".7z" };

    private static readonly HashSet<string> OfficeMetaExts = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".xlsx", ".pptx" };

    public static FileCategory DetectCategory(string filePath)
    {
        if (Directory.Exists(filePath)) return FileCategory.Archive;
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return FileCategory.Pdf;
        if (ImageExts.Contains(ext)) return FileCategory.Image;
        if (VideoExts.Contains(ext)) return FileCategory.Video;
        if (AudioExts.Contains(ext)) return FileCategory.Audio;
        if (DocExts.Contains(ext)) return FileCategory.Document;
        if (SubtitleExts.Contains(ext)) return FileCategory.Subtitle;
        if (ArchiveExts.Contains(ext)) return FileCategory.Archive;
        return FileCategory.Unknown;
    }

    public static bool SupportsMetadataScrub(string filePath)
    {
        if (Directory.Exists(filePath)) return false;
        var cat = DetectCategory(filePath);
        if (cat is FileCategory.Image or FileCategory.Video or FileCategory.Audio or FileCategory.Pdf)
            return true;
        return OfficeMetaExts.Contains(Path.GetExtension(filePath));
    }

    private static string GetNormalizedExtension(string filePath)
    {
        if (filePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return ".tar.gz";

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".jpeg" => ".jpg",
            ".tif"  => ".tiff",
            ".heif" => ".heic",
            ".aif"  => ".aiff",
            ".tgz"  => ".tar.gz",
            _       => ext
        };
    }

    public static IReadOnlyList<WheelSlice> GetSlices(string[] files, WheelMode mode)
    {
        if (files.Length == 0)
        {
            return mode == WheelMode.Convert
                ? [new("zip", "ZIP", "Archive")]
                : [new("meta", "Metadata", "Edit/Strip")];
        }

        var categories = files.Select(DetectCategory).Distinct().ToList();
        var primary = categories.Count == 1 ? categories[0] : FileCategory.Unknown;
        var singleExt = files.Length == 1 && !Directory.Exists(files[0])
            ? GetNormalizedExtension(files[0])
            : string.Empty;
        bool allDirectories = files.All(Directory.Exists);

        if (mode == WheelMode.Convert)
        {
            var raw = primary switch
            {
                FileCategory.Image => new WheelSlice[]
                {
                    new("jpg", "JPEG", "Photo"),
                    new("png", "PNG", "Lossless"),
                    new("webp", "WebP", "Web"),
                    new("heic", "HEIC", "Compact"),
                    new("tiff", "TIFF", "Print"),
                    new("bmp", "BMP", "Bitmap"),
                    new("gif", "GIF", "Indexed"),
                    new("pdf", "PDF", "Document")
                },
                FileCategory.Video => new WheelSlice[]
                {
                    new("mp4", "MP4", "H.264"),
                    new("mov", "MOV", "Pro"),
                    new("mkv", "MKV", "Matroska"),
                    new("webm", "WebM", "Web"),
                    new("avi", "AVI", "Legacy"),
                    new("wmv", "WMV", "Windows"),
                    new("gif", "GIF", "Clip"),
                    new("mp3", "MP3", "Audio")
                },
                FileCategory.Audio => new WheelSlice[]
                {
                    new("mp3", "MP3", "Universal"),
                    new("m4a", "M4A", "AAC"),
                    new("wav", "WAV", "Uncomp"),
                    new("flac", "FLAC", "Lossless"),
                    new("ogg", "OGG", "Vorbis"),
                    new("opus", "Opus", "Voice"),
                    new("aiff", "AIFF", "Studio")
                },
                FileCategory.Pdf => new WheelSlice[]
                {
                    new("png", "PNG", "Pages"),
                    new("jpg", "JPEG", "Pages"),
                    new("txt", "TXT", "Extract"),
                    new("docx", "DOCX", "Word")
                },
                FileCategory.Document => new WheelSlice[]
                {
                    new("pdf", "PDF", "Document"),
                    new("docx", "DOCX", "Word"),
                    new("txt", "TXT", "Plain")
                },
                FileCategory.Subtitle => new WheelSlice[]
                {
                    new("srt", "SRT", "SubRip"),
                    new("vtt", "VTT", "WebVTT"),
                    new("txt", "TXT", "Script")
                },
                FileCategory.Archive => allDirectories
                    ? new WheelSlice[]
                    {
                        new("zip", "ZIP", "Standard"),
                        new("tar.gz", "TAR.GZ", "Gzip"),
                        new("tar", "TAR", "Bundle")
                    }
                    : new WheelSlice[]
                    {
                        new("extract", "Extract", "Unpack"),
                        new("zip", "ZIP", "Standard"),
                        new("tar.gz", "TAR.GZ", "Gzip"),
                        new("tar", "TAR", "Bundle")
                    },
                _ => new WheelSlice[]
                {
                    new("zip", "ZIP", "Bundle"),
                    new("tar.gz", "TAR.GZ", "Archive")
                }
            };

            return raw.Where(s => !string.Equals("." + s.Id, singleExt, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // TOOLS MODE (Alt + Shift + Drag)
        return primary switch
        {
            FileCategory.Image => files.Length > 1
                ? new WheelSlice[]
                {
                    new("compress", "Compress", "Target KB"),
                    new("to-pdf", "Build PDF", "Multi-Page"),
                    new("collage", "Collage", "Grid"),
                    new("meta", "Metadata", "Batch Edit"),
                    new("qr", "Read QR", "Scan")
                }
                : new WheelSlice[]
                {
                    new("compress", "Compress", "Target KB"),
                    new("crop-adjust", "Crop/Edit", "Adjust"),
                    new("annotate", "Annotate", "Redact"),
                    new("meta", "Metadata", "Edit/Strip"),
                    new("qr", "Read QR", "Scan"),
                    new("to-pdf", "To PDF", "Single")
                },
            FileCategory.Video => files.Length > 1
                ? new WheelSlice[]
                {
                    new("compress", "Compress", "Target MB"),
                    new("join", "Join", "Concat"),
                    new("meta", "Metadata", "Batch Edit")
                }
                : new WheelSlice[]
                {
                    new("compress", "Compress", "Target MB"),
                    new("trim-split", "Trim/Split", "Cut"),
                    new("crop-video", "Crop", "Frame"),
                    new("speed", "Speed", "0.25x-4x"),
                    new("snapshot", "Snapshot", "Frame PNG"),
                    new("meta", "Metadata", "Edit/Strip")
                },
            FileCategory.Audio => files.Length > 1
                ? new WheelSlice[]
                {
                    new("compress", "Compress", "Target MB"),
                    new("normalize", "Normalize", "Loudness"),
                    new("channels", "Channels", "Mono/Stereo"),
                    new("meta", "Metadata", "Batch Edit")
                }
                : new WheelSlice[]
                {
                    new("compress", "Compress", "Target MB"),
                    new("normalize", "Normalize", "Loudness"),
                    new("trim-bleep", "Trim/Bleep", "Edit"),
                    new("channels", "Channels", "Mono/Stereo"),
                    new("meta", "Metadata", "Edit/Strip")
                },
            FileCategory.Pdf => files.Length > 1
                ? new WheelSlice[]
                {
                    new("pdf-merge", "Merge PDF", "Combine"),
                    new("compress", "Compress", "Target MB"),
                    new("meta", "Metadata", "Batch Edit")
                }
                : new WheelSlice[]
                {
                    new("compress", "Compress", "Target MB"),
                    new("pdf-organize", "Organize", "Split/Sort"),
                    new("meta", "Metadata", "Edit/Strip")
                },
            _ => files.Length > 1
                ? (files.Any(SupportsMetadataScrub)
                    ? new WheelSlice[]
                    {
                        new("zip", "Pack ZIP", "Archive"),
                        new("tar.gz", "TAR.GZ", "Archive"),
                        new("meta", "Metadata", "Batch Edit")
                    }
                    : new WheelSlice[]
                    {
                        new("zip", "Pack ZIP", "Archive"),
                        new("tar.gz", "TAR.GZ", "Archive")
                    })
                : new WheelSlice[]
                {
                    new("zip", "Pack ZIP", "Archive"),
                    new("meta", "Metadata", "Inspect")
                }
        };
    }
}