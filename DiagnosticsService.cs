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
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static readonly object LogLock = new();

    public static bool IsPortableMode =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    public static string DataDirectory
    {
        get
        {
            if (IsPortableMode)
                return AppContext.BaseDirectory;

            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Clementine");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static string LogFilePath => Path.Combine(DataDirectory, "clementine.log");

    public static string GetDataFilePath(string fileName) =>
        Path.Combine(DataDirectory, fileName);

    public static string GetAppVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    public static void LogInfo(string message) => WriteLog("INFO", message);

    public static void LogError(string context, Exception ex) =>
        WriteLog("ERROR", $"{context}{Environment.NewLine}{ex}");

    public static void LogError(string context, string message) =>
        WriteLog("ERROR", $"{context}: {message}");

    private static void WriteLog(string level, string text)
    {
        try
        {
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
            // Never crash while writing diagnostics
        }
    }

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

    public static async Task<string> BuildReportAsync(AppSettings settings, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var (convKeys, toolsKeys, _) = settings.GetHotkeyLabels();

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

        sb.AppendLine("=== SETTINGS ===");
        sb.AppendLine($"Profile        : {settings.Profile} (max {settings.GetMaxWorkerThreads()} threads)");
        sb.AppendLine($"Hotkeys        : {convKeys} / {toolsKeys}");
        sb.AppendLine($"Output Mode    : {(settings.UseCustomOutputFolder ? settings.CustomOutputFolder : "Same as source")}");
        sb.AppendLine($"Batch Folders  : {settings.UseBatchSubfolders}");
        sb.AppendLine($"Startup Entry  : {AppSettings.IsStartWithWindowsEnabled()}");
        sb.AppendLine();

        sb.AppendLine("=== ENGINES ===");
        var probes = await EngineLocator.ProbeAllAsync(ct);
        foreach (var p in probes)
        {
            string status = p.IsAvailable ? $"OK ({p.Source})" : "MISSING";
            string ver = string.IsNullOrWhiteSpace(p.Version) ? "" : $" | {p.Version}";
            sb.AppendLine($"  {p.Label,-13} : {status}{ver}");
            if (!string.IsNullOrWhiteSpace(p.Path))
                sb.AppendLine($"                  {p.Path}");
        }

        sb.AppendLine();
        sb.AppendLine("=== RECENT LOG TAIL ===");
        sb.AppendLine(ReadRecentLogTail(35));

        return sb.ToString().TrimEnd();
    }
}