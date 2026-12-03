using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clementine;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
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
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (var a in args)
            psi.ArgumentList.Add(a);

        // Enforce thread caps for ImageMagick / OpenMP-backed engines
        string threadCap = settings.GetMaxWorkerThreads().ToString();
        psi.Environment["MAGICK_THREAD_LIMIT"] = threadCap;
        psi.Environment["OMP_NUM_THREADS"] = threadCap;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException($"Failed to launch {exePath}");

        // Apply Windows priority + Efficiency Mode (EcoQoS) so foreground work never stutters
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
            // Process may have already finished
        }

        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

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

        await proc.WaitForExitAsync(ct);
        await Task.WhenAll(outTask, errTask);

        return new ProcessResult(proc.ExitCode, stdOut.ToString(), stdErr.ToString());
    }
}