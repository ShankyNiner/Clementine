using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

public enum EngineKind
{
    Ffmpeg,
    Ffprobe,
    ImageMagick,
    Qpdf,
    Ghostscript,
    ExifTool,
    Pandoc,
    SevenZip
}

public sealed record EngineDiagnosticInfo(
    string Label,
    EngineKind Kind,
    bool IsAvailable,
    string Source,
    string? Path,
    string Version);

public static class EngineLocator
{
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

    public static string? Find(EngineKind kind) => FindWithSource(kind).Path;

    public static (string? Path, string Source) FindWithSource(EngineKind kind)
    {
        var enginesRoot = Path.Combine(AppContext.BaseDirectory, "engines");
        if (Candidates.TryGetValue(kind, out var rels))
        {
            foreach (var rel in rels)
            {
                var full = Path.Combine(enginesRoot, rel);
                if (File.Exists(full)) return (full, "Bundled");
            }
        }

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

    public static string Require(EngineKind kind, string friendlyName)
    {
        return Find(kind)
            ?? throw new FileNotFoundException(
                $"{friendlyName} is not installed in engines\\. Run fetch-engines.ps1 or reinstall Clementine.");
    }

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
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2500);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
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

            if (firstLine.Length > 72) firstLine = firstLine[..69] + "...";
            return new EngineDiagnosticInfo(label, kind, true, source, exePath, firstLine);
        }
        catch
        {
            return new EngineDiagnosticInfo(label, kind, true, source, exePath, "Detected");
        }
    }
}