// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// JobHistory.cs writes Clementine's stack of finished job receipts.
//
// Every time you convert a video, build a collage, scrub metadata, or hit an
// error, Clementine fills out one receipt (a "JobHistoryEntry") and places it
// on top of the stack (keeping the newest 40 receipts in "history.json").
// It also holds the helper buttons for opening a finished file or highlighting
// it in Windows File Explorer.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Clementine;

/// <summary>
/// A neat, pre-printed "receipt card" describing a single completed (or failed) job.
/// A C# "record" is a lightweight data container whose values stay fixed once created.
/// </summary>
public sealed record JobHistoryEntry(
    string Id,              // Unique random ID for this job card
    DateTime Timestamp,     // Exact date & time the job finished
    string Mode,            // "Convert" or "Tools"
    string ActionLabel,     // Friendly slice name (e.g. "MP4", "Trim / Split", "Metadata")
    string Summary,         // Short one-line result message shown on the card
    string? OutputPath,     // Where the saved file or Batch folder lives (null if failed or QR text)
    int OutputCount,        // How many output files were created
    bool IsSuccess,         // True if it worked, false if it hit an error
    bool IsBatchFolder,     // True if outputs were grouped inside a "Batch - ..." subfolder
    string? Details = null);// Full expandable diagnostic log (inputs, outputs, errors)

/// <summary>
/// Loads, stores, trims, and saves the list of recent jobs in history.json.
/// </summary>
public sealed class JobHistoryStore
{
    private const int MaxEntries = 40; // Keep only the 40 most recent jobs so history stays snappy
    private readonly List<JobHistoryEntry> _entries = [];
    private static string HistoryPath => DiagnosticsService.GetDataFilePath("history.json");

    /// <summary>Read-only view of the saved jobs, ordered newest-first.</summary>
    public IReadOnlyList<JobHistoryEntry> Entries => _entries;

    /// <summary>
    /// Reads past jobs from history.json when Clementine starts up.
    /// </summary>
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
            // Ignore unreadable history file and start fresh instead of crashing
        }
    }

    /// <summary>
    /// Places a brand-new job at the very top of the list, drops anything past #40, and saves to disk.
    /// </summary>
    public void Add(JobHistoryEntry entry)
    {
        _entries.Insert(0, entry);
        while (_entries.Count > MaxEntries)
            _entries.RemoveAt(_entries.Count - 1);
        Save();
    }

    /// <summary>
    /// Wipes every saved job from memory and overwrites history.json with an empty list.
    /// </summary>
    public void Clear()
    {
        _entries.Clear();
        Save();
    }

    /// <summary>
    /// Saves the current job list to history.json in clean, readable JSON format.
    /// </summary>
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

    /// <summary>
    /// Returns the full expandable details text shown when you click a job card.
    /// If an older saved entry didn't have a Details field yet, builds a clean summary on the fly.
    /// </summary>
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

    /// <summary>Checks whether a saved output file or Batch folder still exists on disk.</summary>
    public static bool PathExists(string? path) =>
        !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));

    /// <summary>
    /// Opens a file with its default Windows app (like Photos or VLC) or opens a Batch folder.
    /// Setting UseShellExecute = true tells Windows: "Open this just like the user double-clicked it!"
    /// </summary>
    public static void OpenTarget(string? path)
    {
        if (!PathExists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// Opens Windows File Explorer with the finished file or folder already highlighted.
    /// </summary>
    public static void RevealTarget(string? path)
    {
        if (!PathExists(path)) return;
        try
        {
            NativeMethods.RevealInExplorer(path!);
        }
        catch
        {
            // Backup fallback if the NativeMethods helper fails for any reason
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch { }
        }
    }
}