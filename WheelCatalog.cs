// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// WheelCatalog.cs is the shape-shifting menu of Clementine's radial slice-wheel.
// 
// Whenever you drag a file (or a bunch of files) over the wheel, this file looks
// at what you're holding—like a photo, a video, a song, a PDF, or a whole folder—
// and picks the correct conversion/tool slices to show on the wheel.
//
//   - Dragging a single PNG in Convert Mode? Shows JPEG, WebP, HEIC, etc.
//     (and HIDES "PNG" so you don't convert a PNG into a PNG.).
//   - Dragging 5 photos in Tools Mode? Automatically swaps single-photo tools
//     for multi-photo tools like "Collage" and "Build PDF".
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Clementine;

/// <summary>
/// Describes one "slice" on the radial wheel.
///   - Id:       The secret code name Clementine uses internally (e.g. "trim-split", "jpg").
///   - Label:    The big bold title printed on the slice (e.g. "Trim/Split", "JPEG").
///   - SubLabel: The tiny helper hint underneath (e.g. "Cut", "Photo").
/// </summary>
public sealed record WheelSlice(string Id, string Label, string SubLabel);

/// <summary>
/// The 8 file families Clementine knows how to sort your dropped files into.
/// </summary>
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

/// <summary>
/// Figures out what kind of files you are dragging and returns the matching wheel slices.
/// </summary>
public static class WheelCatalog
{
    // -------------------------------------------------------------------------
    // FILE EXTENSION LOOKUP LISTS
    // A "HashSet" is like a super-fast checklist where looking up an item is instant.
    // "StringComparer.OrdinalIgnoreCase" means ".JPG", ".jpg", and ".Jpg" all match!
    // -------------------------------------------------------------------------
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

    // Extra Office formats that also support hidden metadata editing/scrubbing
    private static readonly HashSet<string> OfficeMetaExts = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".xlsx", ".pptx" };

    /// <summary>
    /// Looks at a file's ending (like ".mp4" or ".png")—or checks if it's a folder—
    /// and sorts it into one of our 8 FileCategory buckets.
    /// </summary>
    public static FileCategory DetectCategory(string filePath)
    {
        // Folders go in the Archive bucket so you can zip/tar them up with one drop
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

    /// <summary>
    /// Returns true if Clementine's Metadata Studio can read and scrub hidden info
    /// (like GPS coordinates, camera brand, or author name) from this file.
    /// </summary>
    public static bool SupportsMetadataScrub(string filePath)
    {
        if (Directory.Exists(filePath)) return false;
        var cat = DetectCategory(filePath);
        if (cat is FileCategory.Image or FileCategory.Video or FileCategory.Audio or FileCategory.Pdf)
            return true;
        return OfficeMetaExts.Contains(Path.GetExtension(filePath));
    }

    /// <summary>
    /// Tidies up twin file endings so ".jpeg" counts as ".jpg", ".tif" counts as ".tiff",
    /// and ".tgz" counts as ".tar.gz". That way, dragging a ".jpeg" still hides the "JPEG" slice!
    /// </summary>
    private static string GetNormalizedExtension(string filePath)
    {
        // Path.GetExtension("archive.tar.gz") only returns ".gz", so we check ".tar.gz" first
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

    /// <summary>
    /// Builds the exact list of slices to paint onto the wheel based on:
    ///   1. What files you are dragging (and whether they are all the same type or mixed),
    ///   2. Whether you are dragging 1 file or multiple files, and
    ///   3. Whether you summoned Convert Mode (orange) or Tools Mode (teal).
    /// </summary>
    public static IReadOnlyList<WheelSlice> GetSlices(string[] files, WheelMode mode)
    {
        // Fallback before the dragged file enters the wheel window
        if (files.Length == 0)
        {
            return mode == WheelMode.Convert
                ? [new("zip", "ZIP", "Archive")]
                : [new("meta", "Metadata", "Edit/Strip")];
        }

        // Check what categories are in the drag batch.
        // If you dragged a photo AND a PDF together, "categories.Count" is 2 -> treat as Unknown (mixed batch).
        var categories = files.Select(DetectCategory).Distinct().ToList();
        var primary = categories.Count == 1 ? categories[0] : FileCategory.Unknown;

        // If dragging a single file, remember its extension so we can skip converting it to itself
        var singleExt = files.Length == 1 && !Directory.Exists(files[0])
            ? GetNormalizedExtension(files[0])
            : string.Empty;
        bool allDirectories = files.All(Directory.Exists);

        // ---------------------------------------------------------------------
        // CONVERT MODE (Orange Wheel — format-to-format conversions)
        // ---------------------------------------------------------------------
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
                    // Folders can only be packed (you can't "Extract" a normal folder)
                    ? new WheelSlice[]
                    {
                        new("zip", "ZIP", "Standard"),
                        new("tar.gz", "TAR.GZ", "Gzip"),
                        new("tar", "TAR", "Bundle")
                    }
                    // Archive files (like .zip or .7z) can be extracted OR repacked into another archive format
                    : new WheelSlice[]
                    {
                        new("extract", "Extract", "Unpack"),
                        new("zip", "ZIP", "Standard"),
                        new("tar.gz", "TAR.GZ", "Gzip"),
                        new("tar", "TAR", "Bundle")
                    },
                // Mixed files or unfamiliar file types -> offer universal archive packing
                _ => new WheelSlice[]
                {
                    new("zip", "ZIP", "Bundle"),
                    new("tar.gz", "TAR.GZ", "Archive")
                }
            };

            // Filter out the slice that matches the single file's current format (no PNG -> PNG!)
            return raw.Where(s => !string.Equals("." + s.Id, singleExt, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // ---------------------------------------------------------------------
        // TOOLS MODE (Teal Wheel — creative studios & utilities)
        // Notice how each category adapts when you drag multiple files vs. 1 file!
        // ---------------------------------------------------------------------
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
            // Mixed files or unknown types: offer ZIP / TAR.GZ, plus Batch Metadata if at least one file supports it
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