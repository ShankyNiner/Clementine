// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// ProcessRunner.cs launches command-line tools like FFmpeg, ImageMagick, 
// Ghostscript, and 7-Zip safely behind the scenes.
//
// Every time Clementine runs an external tool, this file handles 5 jobs:
//
//   1. Keeps it invisible (no popping black Command Prompt windows).
//   2. Safely passes file names with spaces/symbols using ArgumentList (so
//      weird filenames can never break commands).
//   3. Applies your Eco / Balanced / Turbo speed limit (CPU priority, EcoQoS
//      Efficiency Mode, and thread caps) so your PC never suffers performance.
//   4. Reads the tool's live text output line-by-line (so FFmpeg can feed live
//      percentages to our corner progress bar).
//   5. Immediately kills the entire tool process tree if you click "Cancel".
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

/// <summary>
/// The finished report returned after a command-line engine exits:
///   - ExitCode: 0 means "Success!", any non-zero number means something went wrong.
///   - StdOut:   All normal text the engine printed while running.
///   - StdErr:   All status/progress/error text the engine printed.
/// </summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    /// <summary>
    /// Launches an external command-line engine asynchronously, applies performance limits,
    /// streams its output lines back to Clementine, and waits until it finishes (or is canceled).
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string exePath,
        IEnumerable<string> args,
        AppSettings settings,
        CancellationToken ct,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,             // Run completely invisibly in the background
            RedirectStandardOutput = true,     // Pipe normal output back into C#
            RedirectStandardError = true,      // Pipe error/progress output back into C#
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        // Using ArgumentList (instead of one giant string) lets .NET automatically quote
        // filenames with spaces, ampersands, or emojis so nothing ever gets misparsed!
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        // Enforce thread caps for ImageMagick / OpenMP-backed engines so Eco/Balanced modes
        // don't accidentally max out 100% of your CPU cores
        string threadCap = settings.GetMaxWorkerThreads().ToString();
        psi.Environment["MAGICK_THREAD_LIMIT"] = threadCap;
        psi.Environment["OMP_NUM_THREADS"] = threadCap;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException($"Failed to launch {exePath}");

        // Apply Windows priority + Efficiency Mode (EcoQoS) so foreground work (like games,
        // browsing, or video calls) never stutters while Clementine converts in the background
        try
        {
            proc.PriorityClass = settings.Profile switch
            {
                PerformanceProfile.Eco => ProcessPriorityClass.Idle,
                PerformanceProfile.Balanced => ProcessPriorityClass.BelowNormal,
                PerformanceProfile.Turbo => ProcessPriorityClass.Normal,
                _ => ProcessPriorityClass.BelowNormal
            };

            if (settings.Profile != PerformanceProfile.Turbo)
            {
                NativeMethods.ApplyEcoQoS(proc, enable: true);
            }
        }
        catch
        {
            // Process may have already finished in a few milliseconds (common for tiny files)
        }

        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();

        // Hook up the Cancel button: if the user cancels, kill this process AND any sub-processes it spawned
        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        // Read StandardOutput and StandardError on two separate background tasks simultaneously!
        // Why both at once? If a tool prints lots of text to one stream while we only read the other,
        // Windows' pipe buffer can fill up and freeze the tool ("deadlock"). Reading both prevents that.
        var outTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            {
                stdOut.AppendLine(line);
                onStdOutLine?.Invoke(line);
            }
        });

        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync()) != null)
            {
                stdErr.AppendLine(line);
                onStdErrLine?.Invoke(line);
            }
        });

        // Wait until the engine exits, then make sure the last few lines of text finish reading
        await proc.WaitForExitAsync(ct);
        await Task.WhenAll(outTask, errTask);

        return new ProcessResult(proc.ExitCode, stdOut.ToString(), stdErr.ToString());
    }
}