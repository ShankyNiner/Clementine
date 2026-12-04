// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// EngineLocator.cs is Clementine's "tool-finder".
//
// Clementine does its heavy lifting with 8 specialized command-line helper
// programs: 
//
//   1. FFmpeg    2. ImageMagick   3. QPDF       4. Pandoc
//   5. FFprobe   6. Ghostscript   7. ExifTool   8. 7-Zip
//
// Whenever Clementine needs one of these tools, this file checks two places
// in order:
//
//   1. First: 
//   	  Clementine's own bundled "engines\" folder right next to the app.
//   2. Second (backup):
//		  Windows' system PATH (in case the user already installed their own
//        copy of the tool elsewhere on their PC).
//
// It also runs quick health checks for the System & Diagnostics tab by asking
// every tool for its version number all at once.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

/// <summary>
/// The 8 helper command-line programs ("engines") Clementine knows how to find and run.
/// </summary>
public enum EngineKind
{
    Ffmpeg,      // Converts, trims, crops, compresses, and normalizes video & audio
    Ffprobe,     // Peeks inside video/audio files to read duration, resolution, and codecs
    ImageMagick, // Converts, compresses, crops, annotates, and builds photo collages
    Qpdf,        // Merges, splits, and reorganizes PDF pages losslessly
    Ghostscript, // Renders PDF pages to images and shrinks/compresses PDF file sizes
    ExifTool,    // Reads, edits, and scrubs hidden metadata (GPS, camera info, author tags)
    Pandoc,      // Converts documents like Markdown, DOCX, RTF, and TXT
    SevenZip     // Packs and extracts ZIP, 7z, RAR, TAR, and TAR.GZ archives
}

/// <summary>
/// A small health-check report card for one engine, shown in the Diagnostics tab.
/// </summary>
public sealed record EngineDiagnosticInfo(
    string Label,      // Friendly display name (e.g. "FFmpeg", "7-Zip")
    EngineKind Kind,   // Which engine enum this report describes
    bool IsAvailable,  // True if found on disk, false if missing
    string Source,     // Where we found it: "Bundled", "PATH", or "Missing"
    string? Path,      // Exact file path to the .exe (or null if missing)
    string Version);   // First line of the tool's version text (e.g. "ffmpeg version 7.1...")

public static class EngineLocator
{
    // Expected subfolders inside Clementine's own "engines\" directory
    private static readonly Dictionary<EngineKind, string[]> Candidates = new()
    {
        [EngineKind.Ffmpeg]      = [@"ffmpeg\ffmpeg.exe"],
        [EngineKind.Ffprobe]     = [@"ffmpeg\ffprobe.exe"],
        [EngineKind.ImageMagick] = [@"imagemagick\magick.exe"],
        [EngineKind.Qpdf]        = [@"qpdf\qpdf.exe"],
        [EngineKind.Ghostscript] = [@"ghostscript\gswin64c.exe"],
        [EngineKind.ExifTool]    = [@"exiftool\exiftool.exe"],
        [EngineKind.Pandoc]      = [@"pandoc\pandoc.exe"],
        [EngineKind.SevenZip]    = [@"7zip\7z.exe", @"7zip\7za.exe"]
    };

    // File names to look for in Windows' global PATH folders if a bundled copy isn't found
    private static readonly Dictionary<EngineKind, string[]> PathFallbackNames = new()
    {
        [EngineKind.Ffmpeg]      = ["ffmpeg.exe"],
        [EngineKind.Ffprobe]     = ["ffprobe.exe"],
        [EngineKind.ImageMagick] = ["magick.exe"],
        [EngineKind.Qpdf]        = ["qpdf.exe"],
        [EngineKind.Ghostscript] = ["gswin64c.exe"],
        [EngineKind.ExifTool]    = ["exiftool.exe"],
        [EngineKind.Pandoc]      = ["pandoc.exe"],
        [EngineKind.SevenZip]    = ["7z.exe", "7za.exe"]
    };

    /// <summary>Shortcut that returns just the .exe path for an engine (or null if missing).</summary>
    public static string? Find(EngineKind kind) => FindWithSource(kind).Path;

    /// <summary>
    /// Searches for an engine's .exe and tells you BOTH where it is and how it was found
    /// ("Bundled", "PATH", or "Missing").
    /// </summary>
    public static (string? Path, string Source) FindWithSource(EngineKind kind)
    {
        // Step 1: Always prefer our own self-contained copy inside Clementine's "engines\" folder
        var enginesRoot = Path.Combine(AppContext.BaseDirectory, "engines");
        if (Candidates.TryGetValue(kind, out var rels))
        {
            foreach (var rel in rels)
            {
                var full = Path.Combine(enginesRoot, rel);
                if (File.Exists(full)) return (full, "Bundled");
            }
        }

        // Step 2: If not bundled, walk through every folder listed in Windows' PATH environment variable
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv) && PathFallbackNames.TryGetValue(kind, out var names))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in names)
                {
                    try
                    {
                        var probe = Path.Combine(dir.Trim(), name);
                        if (File.Exists(probe)) return (probe, "PATH");
                    }
                    catch { }
                }
            }
        }

        return (null, "Missing");
    }

    /// <summary>
    /// Like Find(), but throws a clear, helpful error message right away if the engine is missing
    /// so the user knows exactly what to install or re-fetch.
    /// </summary>
    public static string Require(EngineKind kind, string friendlyName)
    {
        return Find(kind)
            ?? throw new FileNotFoundException(
                $"{friendlyName} is not installed in engines\\. Run fetch-engines.ps1 or reinstall Clementine.");
    }

    /// <summary>
    /// Builds a compact one-line checklist like "[OK] ffmpeg   [OK] magick   [--] pandoc".
    /// </summary>
    public static string BuildStatusSummary()
    {
        var items = new (string Label, EngineKind Kind)[]
        {
            ("ffmpeg", EngineKind.Ffmpeg),
            ("magick", EngineKind.ImageMagick),
            ("qpdf", EngineKind.Qpdf),
            ("gs", EngineKind.Ghostscript),
            ("exiftool", EngineKind.ExifTool),
            ("pandoc", EngineKind.Pandoc),
            ("7zip", EngineKind.SevenZip)
        };

        var parts = new List<string>(items.Length);
        foreach (var (label, kind) in items)
        {
            bool ok = Find(kind) != null;
            parts.Add($"{(ok ? "[OK]" : "[--]")} {label}");
        }
        return string.Join("   ", parts);
    }

    /// <summary>
    /// Checks all 8 engines AT THE SAME TIME ("Task.WhenAll") so the Diagnostics tab
    /// loads in a fraction of a second instead of waiting for each engine one by one.
    /// </summary>
    public static async Task<IReadOnlyList<EngineDiagnosticInfo>> ProbeAllAsync(CancellationToken ct)
    {
        var targets = new (string Label, EngineKind Kind, string[] VersionArgs)[]
        {
            ("FFmpeg",      EngineKind.Ffmpeg,      ["-version"]),
            ("FFprobe",     EngineKind.Ffprobe,     ["-version"]),
            ("ImageMagick", EngineKind.ImageMagick, ["-version"]),
            ("Ghostscript", EngineKind.Ghostscript, ["--version"]),
            ("QPDF",        EngineKind.Qpdf,        ["--version"]),
            ("7-Zip",       EngineKind.SevenZip,    ["i"]),
            ("Pandoc",      EngineKind.Pandoc,      ["--version"]),
            ("ExifTool",    EngineKind.ExifTool,    ["-ver"])
        };

        var tasks = targets.Select(t => ProbeSingleAsync(t.Label, t.Kind, t.VersionArgs, ct)).ToArray();
        return await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Quietly runs a single engine with its "--version" flag (hidden, no black console window!),
    /// grabs the very first line of text it prints, and gives up safely after 2.5 seconds if it hangs.
    /// </summary>
    private static async Task<EngineDiagnosticInfo> ProbeSingleAsync(
        string label,
        EngineKind kind,
        string[] versionArgs,
        CancellationToken ct)
    {
        var (exePath, source) = FindWithSource(kind);
        if (string.IsNullOrEmpty(exePath))
            return new EngineDiagnosticInfo(label, kind, false, "Missing", null, "Not found");

        try
        {
            // Link our 2.5-second safety stopwatch to the caller's cancel token
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2500);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,         // Never flash a black Command Prompt box on screen
                RedirectStandardOutput = true, // Capture normal text output
                RedirectStandardError = true   // Capture error text output (some tools print versions here!)
            };
            foreach (var a in versionArgs) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null)
                return new EngineDiagnosticInfo(label, kind, true, source, exePath, "Detected");

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try { await proc.WaitForExitAsync(timeoutCts.Token); } catch { }

            string combined = (await outTask) + "\n" + (await errTask);
            string firstLine = combined
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "Detected";

            // Trim extra-long version banners with "..." so the Diagnostics box stays neat
            if (firstLine.Length > 72) firstLine = firstLine[..69] + "...";
            return new EngineDiagnosticInfo(label, kind, true, source, exePath, firstLine);
        }
        catch
        {
            return new EngineDiagnosticInfo(label, kind, true, source, exePath, "Detected");
        }
    }
}