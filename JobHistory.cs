using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Clementine;

public sealed record JobHistoryEntry(
    string Id,
    DateTime Timestamp,
    string Mode,
    string ActionLabel,
    string Summary,
    string? OutputPath,
    int OutputCount,
    bool IsSuccess,
    bool IsBatchFolder,
    string? Details = null);

public sealed class JobHistoryStore
{
    private const int MaxEntries = 40;
    private readonly List<JobHistoryEntry> _entries = [];
    private static string HistoryPath => DiagnosticsService.GetDataFilePath("history.json");

    public IReadOnlyList<JobHistoryEntry> Entries => _entries;

    public void Load()
    {
        _entries.Clear();
        try
        {
            if (File.Exists(HistoryPath))
            {
                var json = File.ReadAllText(HistoryPath);
                var loaded = JsonSerializer.Deserialize<List<JobHistoryEntry>>(json);
                if (loaded != null)
                {
                    _entries.AddRange(loaded.Take(MaxEntries));
                }
            }
        }
        catch
        {
            // Ignore unreadable history file
        }
    }

    public void Add(JobHistoryEntry entry)
    {
        _entries.Insert(0, entry);
        while (_entries.Count > MaxEntries)
            _entries.RemoveAt(_entries.Count - 1);
        Save();
    }

    public void Clear()
    {
        _entries.Clear();
        Save();
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(HistoryPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(HistoryPath, json);
        }
        catch
        {
            // Ignore write errors on read-only media
        }
    }

    public static string GetDisplayDetails(JobHistoryEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Details))
            return entry.Details;

        var sb = new StringBuilder();
        sb.AppendLine($"Timestamp : {entry.Timestamp:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Mode      : {entry.Mode}");
        sb.AppendLine($"Action    : {entry.ActionLabel}");
        sb.AppendLine($"Status    : {(entry.IsSuccess ? "Success" : "Error")}");
        sb.AppendLine($"Summary   : {entry.Summary}");
        if (!string.IsNullOrWhiteSpace(entry.OutputPath))
        {
            sb.AppendLine(entry.IsBatchFolder ? $"Batch Dir : {entry.OutputPath}" : $"Output    : {entry.OutputPath}");
        }
        return sb.ToString().TrimEnd();
    }

    public static bool PathExists(string? path) =>
        !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));

    public static void OpenTarget(string? path)
    {
        if (!PathExists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
        }
        catch { }
    }

    public static void RevealTarget(string? path)
    {
        if (!PathExists(path)) return;
        try
        {
            NativeMethods.RevealInExplorer(path!);
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch { }
        }
    }
}