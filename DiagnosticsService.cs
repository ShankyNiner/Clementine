// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// DiagnosticsService.cs is Clementine's "black box" and address book.
//
// It handles three functions:
//
//   1. Portable vs. Installed Mode: 
//        Checks if "portable.txt" sits next to the app.
//        - If YES -> keeps settings, history, and logs right inside the app folder
//                  (meant for USB sticks, and cloud/mobile storage drives).
//        - If NO  -> stores them cleanly in Windows' AppData\Local\Clementine folder.
//   2. Crash & Event Diary (clementine.log):
//        Writes timestamped notes whenever Clementine starts, finishes, or hits an
//        error, and automatically rotates the file once it hits 2 MB so it never
//        eats up your hard drive.
//   3. Diagnostics Report:
//        Builds a one-click copyable health check showing your OS, settings,
//        installed engine versions (FFmpeg, ImageMagick, etc.), and recent log entries.
// =============================================================================

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

public static class DiagnosticsService
{
    private const long MaxLogBytes = 2 * 1024 * 1024; // 2 Megabytes max before rolling over to clementine.log.old
    private static readonly object LogLock = new();   // A "talking stick" so two background threads don't write to the log at the exact same millisecond

    /// <summary>
    /// Returns true if a marker file named "portable.txt" sits right beside Clementine.exe.
    /// </summary>
    public static bool IsPortableMode =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    /// <summary>
    /// Returns the folder where Clementine saves settings.json, history.json, and clementine.log.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            // Portable ZIP build -> keep everything self-contained in the app's own folder
            if (IsPortableMode)
                return AppContext.BaseDirectory;

            // Installed build -> use Windows' standard per-user folder: %LocalAppData%\Clementine
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Clementine");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    /// <summary>Full path to the active log file (clementine.log).</summary>
    public static string LogFilePath => Path.Combine(DataDirectory, "clementine.log");

    /// <summary>Helper that builds the full path for any data file (like "settings.json" or "history.json").</summary>
    public static string GetDataFilePath(string fileName) =>
        Path.Combine(DataDirectory, fileName);

    /// <summary>
    /// Reads Clementine's version number (like "1.0.0") directly from the compiled .exe metadata.
    /// </summary>
    public static string GetAppVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            // .NET sometimes appends a Git commit hash after a "+" (e.g., "1.0.0+abc123"). Strip that off for clean display.
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    /// <summary>Records a normal informational note (like app startup or shutdown) to clementine.log.</summary>
    public static void LogInfo(string message) => WriteLog("INFO", message);

    /// <summary>Records a full C# exception (including stack trace) to clementine.log.</summary>
    public static void LogError(string context, Exception ex) =>
        WriteLog("ERROR", $"{context}{Environment.NewLine}{ex}");

    /// <summary>Records a plain-text error message (like an FFmpeg failure) to clementine.log.</summary>
    public static void LogError(string context, string message) =>
        WriteLog("ERROR", $"{context}: {message}");

    /// <summary>
    /// Appends one timestamped line to clementine.log safely.
    /// If the log grows past 2 MB, moves it to clementine.log.old and starts a fresh log.
    /// </summary>
    private static void WriteLog(string level, string text)
    {
        try
        {
            // "lock" guarantees only one thread writes at a time so log lines never get jumbled together
            lock (LogLock)
            {
                string path = LogFilePath;
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                {
                    string prev = path + ".old";
                    if (File.Exists(prev)) File.Delete(prev);
                    File.Move(path, prev);
                }

                string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {text}{Environment.NewLine}";
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Never crash while writing diagnostics (for example, if running from a read-only USB stick)
        }
    }

    /// <summary>
    /// Reads the last few dozen lines of clementine.log so you can inspect recent activity at a glance.
    /// </summary>
    public static string ReadRecentLogTail(int maxLines = 40)
    {
        try
        {
            if (!File.Exists(LogFilePath)) return "(No log entries yet)";
            var lines = File.ReadAllLines(LogFilePath);
            if (lines.Length == 0) return "(Log is empty)";
            return string.Join(Environment.NewLine, lines.TakeLast(maxLines));
        }
        catch (Exception ex)
        {
            return $"(Unable to read log: {ex.Message})";
        }
    }

    /// <summary>
    /// Runs a full health check of Clementine and formats it into a neat text report
    /// for the Diagnostics tab (easy to copy-paste into a GitHub bug report).
    /// </summary>
    public static async Task<string> BuildReportAsync(AppSettings settings, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var (convKeys, toolsKeys, _) = settings.GetHotkeyLabels();

        // Section 1: App & computer info
        sb.AppendLine("=== CLEMENTINE DIAGNOSTICS ===");
        sb.AppendLine($"Generated  : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Version    : v{GetAppVersion()}");
        sb.AppendLine($"Install    : {(IsPortableMode ? "Portable" : "Installed")}");
        sb.AppendLine($"App Dir    : {AppContext.BaseDirectory}");
        sb.AppendLine($"Data Dir   : {DataDirectory}");
        sb.AppendLine($"OS         : {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET       : {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"CPU Cores  : {Environment.ProcessorCount}");
        sb.AppendLine();

        // Section 2: Current user settings
        sb.AppendLine("=== SETTINGS ===");
        sb.AppendLine($"Profile        : {settings.Profile} (max {settings.GetMaxWorkerThreads()} threads)");
        sb.AppendLine($"Hotkeys        : {convKeys} / {toolsKeys}");
        sb.AppendLine($"Output Mode    : {(settings.UseCustomOutputFolder ? settings.CustomOutputFolder : "Same as source")}");
        sb.AppendLine($"Batch Folders  : {settings.UseBatchSubfolders}");
        sb.AppendLine($"Startup Entry  : {AppSettings.IsStartWithWindowsEnabled()}");
        sb.AppendLine();

        // Section 3: Check every bundled CLI engine (FFmpeg, ImageMagick, Ghostscript, etc.)
        sb.AppendLine("=== ENGINES ===");
        var probes = await EngineLocator.ProbeAllAsync(ct);
        foreach (var p in probes)
        {
            string status = p.IsAvailable ? $"OK ({p.Source})" : "MISSING";
            string ver = string.IsNullOrWhiteSpace(p.Version) ? "" : $" | {p.Version}";
            // "{p.Label,-13}" pads the engine name to 13 characters wide so all colons line up neatly
            sb.AppendLine($"  {p.Label,-13} : {status}{ver}");
            if (!string.IsNullOrWhiteSpace(p.Path))
                sb.AppendLine($"                  {p.Path}");
        }

        // Section 4: Tail of clementine.log
        sb.AppendLine();
        sb.AppendLine("=== RECENT LOG TAIL ===");
        sb.AppendLine(ReadRecentLogTail(35));

        return sb.ToString().TrimEnd();
    }
}