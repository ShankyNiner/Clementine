// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clementine;

public partial class App : Application
{
    private const string MutexName = "Clementine_SingleInstance_Mutex_v1";
    private const string PipeName = "Clementine_SingleInstance_Pipe_v1";
    private const string AppUserModelId = "Clementine.FileConverter";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private readonly SemaphoreSlim _jobQueueLock = new(1, 1);

    private AppSettings _settings = new();
    private readonly JobHistoryStore _history = new();
    private ConversionService? _converter;
    private TrayService? _tray;
    private KeyboardDragHook? _dragHook;
    private WheelWindow? _wheel;
    private ControlWindow? _control;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        WireCrashHandlers();
        DiagnosticsService.LogInfo($"Clementine v{DiagnosticsService.GetAppVersion()} starting ({(DiagnosticsService.IsPortableMode ? "Portable" : "Installed")}).");

        NativeMethods.SetCurrentProcessExplicitAppUserModelID(AppUserModelId);

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SignalExistingInstanceToShow();
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        _history.Load();

        _converter = new ConversionService(_settings);
        _control = new ControlWindow(_settings);
        _wheel = new WheelWindow();
        _tray = new TrayService(_settings);
        _dragHook = new KeyboardDragHook(_settings);

        _tray.OpenRequested += ShowControlWindow;
        _tray.QuitRequested += ExitCleanly;
        _tray.ClearHistoryRequested += ClearJobHistory;
        _tray.ProfileChanged += UpdateProfile;
        _tray.StartupToggled += UpdateStartup;

        _control.ProfileChanged += UpdateProfile;
        _control.StartupToggled += UpdateStartup;
        _control.SettingsChanged += ApplySettingsChanged;
        _control.RecordingStateChanged += paused => _dragHook?.SetPaused(paused);
        _control.ClearHistoryRequested += ClearJobHistory;
        _control.QuitRequested += ExitCleanly;

        _control.RefreshHistory(_history.Entries);
        _tray.UpdateRecentJobs(_history.Entries);

        _dragHook.WheelTriggered += mode => Dispatcher.BeginInvoke(() => _wheel.ShowAtCursor(mode));
        _dragHook.WheelModeChanged += mode => Dispatcher.BeginInvoke(() => _wheel.SwitchMode(mode));
        _dragHook.WheelDismissed += () => Dispatcher.BeginInvoke(() => _wheel.Dismiss());

        _wheel.WheelClosed += () => _dragHook.NotifyWheelHidden();
        _wheel.SliceDropped += (mode, slice, files) =>
        {
            _dragHook.MarkDropConsumed();
            _ = RunJobAsync(mode, slice, files);
        };

        _dragHook.Start();
        StartPipeListener();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowControlWindow();
        }
    }

    private void WireCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticsService.LogError("Unhandled UI Exception", args.Exception);
            _control?.AppendLog($"CRASH: {args.Exception.Message} (details saved to clementine.log)");
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{args.Exception.Message}\n\nFull details were written to:\n{DiagnosticsService.LogFilePath}",
                "Clementine Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DiagnosticsService.LogError("Fatal AppDomain Exception", ex);
            else
                DiagnosticsService.LogError("Fatal AppDomain Exception", args.ExceptionObject?.ToString() ?? "Unknown error");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticsService.LogError("Unobserved Task Exception", args.Exception);
            args.SetObserved();
        };
    }

    private async Task RunJobAsync(WheelMode mode, WheelSlice slice, string[] files)
    {
        try
        {
            if (_converter == null || files.Length == 0) return;

            await Task.Delay(60);

            ToolOptions? toolOptions = null;

            if (mode == WheelMode.Tools)
            {
                var category = WheelCatalog.DetectCategory(files[0]);

                if (slice.Id == "compress")
                {
                    long firstSize = File.Exists(files[0]) ? new FileInfo(files[0]).Length : 1_048_576;
                    bool defaultKb = category == FileCategory.Image;
                    var targetBytes = await Dispatcher.InvokeAsync(() =>
                        QuickToolDialog.AskTargetSizeBytes($"Compress {category}", firstSize, defaultKb));
                    if (!targetBytes.HasValue) return;
                    toolOptions = new ToolOptions(TargetBytes: targetBytes.Value);
                }
                else if (slice.Id == "speed")
                {
                    var choice = await Dispatcher.InvokeAsync(() =>
                        QuickToolDialog.AskChoice("Video Speed", "Select playback speed multiplier:", [
                            ("0.25", "0.25x  (Slow Motion)"),
                            ("0.5",  "0.5x   (Half Speed)"),
                            ("0.75", "0.75x  (Slightly Slower)"),
                            ("1.25", "1.25x  (Slightly Faster)"),
                            ("1.5",  "1.5x   (Fast)"),
                            ("2.0",  "2.0x   (Double Speed)"),
                            ("4.0",  "4.0x   (Timelapse)")
                        ]));
                    if (choice == null) return;
                    toolOptions = new ToolOptions(SpeedMultiplier: double.Parse(choice, System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (slice.Id == "channels")
                {
                    var choice = await Dispatcher.InvokeAsync(() =>
                        QuickToolDialog.AskChoice("Audio Channels", "Select target channel layout:", [
                            ("mono",   "Mono (Mix Down to 1 Channel)"),
                            ("stereo", "Stereo (2 Channels)"),
                            ("left",   "Left Channel Only (Mono)"),
                            ("right",  "Right Channel Only (Mono)"),
                            ("swap",   "Swap Left & Right Channels")
                        ]));
                    if (choice == null) return;
                    toolOptions = new ToolOptions(ChannelMode: choice);
                }
                else if (slice.Id == "collage")
                {
                    var collageRes = await Dispatcher.InvokeAsync(() => CollageEditorWindow.ShowEditor(files));
                    if (collageRes == null) return;
                    toolOptions = new ToolOptions(
                        CollageLayout: collageRes.Layout,
                        OrderedFiles: collageRes.OrderedFiles);
                }
                else if (slice.Id == "pdf-merge")
                {
                    var pages = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowEditor(files, _settings));
                    if (pages == null || pages.Count == 0) return;
                    toolOptions = new ToolOptions(PdfPages: pages);
                }
                else if (slice.Id is "pdf-split" or "split" or "pdf-organize" or "organize" && category == FileCategory.Pdf)
                {
                    var groups = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowSplitEditor(files[0], _settings));
                    if (groups == null || groups.Count == 0) return;
                    toolOptions = new ToolOptions(PdfSplitGroups: groups);
                }
                else if (slice.Id == "to-pdf" && files.Length > 1)
                {
                    var orderedImages = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowImagePdfEditor(files, _settings));
                    if (orderedImages == null || orderedImages.Length == 0) return;
                    toolOptions = new ToolOptions(OrderedFiles: orderedImages);
                }
                else if (category == FileCategory.Image &&
                         slice.Id is "crop" or "crop-adjust" or "adjust" or "rotate"
                                  or "annotate" or "annotate-redact" or "redact" or "markup" or "edit")
                {
                    var startTab = slice.Id switch
                    {
                        "adjust"                                    => PhotoEditTab.Adjust,
                        "annotate" or "annotate-redact" or "markup" => PhotoEditTab.Annotate,
                        "redact"                                    => PhotoEditTab.Redact,
                        _                                           => PhotoEditTab.Crop
                    };

                    var editSpec = await Dispatcher.InvokeAsync(() =>
                        PhotoEditorWindow.ShowEditor(files[0], startTab, _settings));
                    if (editSpec == null) return;
                    toolOptions = new ToolOptions(PhotoEdit: editSpec);
                }
                else if (category == FileCategory.Video &&
                         slice.Id is "trim-split" or "trim" or "split" or "crop" or "crop-video" or "video-crop" or "video-trim" or "cut")
                {
                    var startTab = slice.Id is "crop" or "crop-video" or "video-crop"
                        ? VideoEditTab.Crop
                        : VideoEditTab.TrimSplit;

                    var videoSpec = await Dispatcher.InvokeAsync(() =>
                        VideoEditorWindow.ShowEditor(files[0], startTab, _settings));
                    if (videoSpec == null) return;
                    toolOptions = new ToolOptions(VideoEdit: videoSpec);
                }
                else if (category == FileCategory.Audio &&
                         slice.Id is "trim-bleep" or "trim-split" or "trim" or "bleep" or "censor" or "audio-trim" or "split" or "cut")
                {
                    var startTab = slice.Id is "bleep" or "censor"
                        ? AudioEditTab.Bleep
                        : AudioEditTab.TrimSplit;

                    var audioSpec = await Dispatcher.InvokeAsync(() =>
                        AudioEditorWindow.ShowEditor(files[0], startTab, _settings));
                    if (audioSpec == null) return;
                    toolOptions = new ToolOptions(AudioEdit: audioSpec);
                }
                else if (slice.Id is "metadata" or "meta" or "exif" or "edit-meta" or "edit-metadata" or "info"
                                  or "strip-meta" or "strip-metadata" or "strip" or "scrub")
                {
                    var metaSpec = await Dispatcher.InvokeAsync(() =>
                        files.Length > 1
                            ? MetadataEditorWindow.ShowBatchEditor(files)
                            : MetadataEditorWindow.ShowEditor(files[0], category));
                    if (metaSpec == null) return;
                    toolOptions = new ToolOptions(MetadataEdit: metaSpec);
                }
            }

            var cts = new CancellationTokenSource();
            ProgressWindow? pill = null;

            if (_settings.ShowDropNotifications)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    pill = new ProgressWindow();
                    pill.BeginJob(
                        $"{mode.ToString().ToUpperInvariant()} -> {slice.Label}",
                        files.Length,
                        () => cts.Cancel(),
                        _settings.AutoDismissToast);
                });
            }

            _control?.AppendLog($"Queued {mode.ToString().ToUpperInvariant()} [{slice.Label}] on {files.Length} item(s).");

            await _jobQueueLock.WaitAsync();
            try
            {
                var startedAt = DateTime.Now;
                var result = await Task.Run(
                    () => _converter.ExecuteAsync(mode, slice, files, p => pill?.UpdateProgress(p), cts.Token, toolOptions),
                    cts.Token);

                var finishedAt = DateTime.Now;
                var duration = finishedAt - startedAt;

                if (!string.IsNullOrEmpty(result.ErrorMessage))
                {
                    _control?.AppendLog($"ERROR [{slice.Label}]: {result.ErrorMessage}");
                    DiagnosticsService.LogError($"Job failed ({mode}/{slice.Label})", result.FullDetails ?? result.ErrorMessage);
                    if (pill != null)
                        pill.CompleteError(result.ErrorMessage);
                    else
                        _tray?.ShowToast($"Clementine Error ({slice.Label})", result.ErrorMessage);

                    string details = BuildJobDetails(
                        finishedAt, duration, mode, slice, files, result.OutputPaths,
                        result.BatchFolderPath, isSuccess: false, summary: result.ErrorMessage,
                        extraBlockTitle: "ERROR / DIAGNOSTICS",
                        extraBlockContent: result.FullDetails ?? result.ErrorMessage);

                    RecordHistory(new JobHistoryEntry(
                        Guid.NewGuid().ToString("N"),
                        finishedAt,
                        mode.ToString(),
                        slice.Label,
                        result.ErrorMessage,
                        null,
                        0,
                        IsSuccess: false,
                        IsBatchFolder: false,
                        Details: details));
                }
                else if (!string.IsNullOrEmpty(result.QrResultText))
                {
                    _control?.AppendLog($"DONE [QR]: {result.SummaryMessage}");
                    pill?.CompleteSuccess(result.SummaryMessage, null);

                    string details = BuildJobDetails(
                        finishedAt, duration, mode, slice, files, result.OutputPaths,
                        null, isSuccess: true, summary: result.SummaryMessage,
                        extraBlockTitle: "DECODED QR CONTENT",
                        extraBlockContent: result.QrResultText);

                    RecordHistory(new JobHistoryEntry(
                        Guid.NewGuid().ToString("N"),
                        finishedAt,
                        mode.ToString(),
                        slice.Label,
                        result.SummaryMessage,
                        null,
                        0,
                        IsSuccess: true,
                        IsBatchFolder: false,
                        Details: details));
                    await Dispatcher.InvokeAsync(() => QuickToolDialog.ShowQrResult(result.QrResultText, result.QrFirstUrl));
                }
                else
                {
                    string? revealTarget = result.BatchFolderPath ?? result.OutputPaths.FirstOrDefault();
                    _control?.AppendLog($"DONE [{slice.Label}]: {result.SummaryMessage}");
                    pill?.CompleteSuccess(result.SummaryMessage, revealTarget);

                    string details = BuildJobDetails(
                        finishedAt, duration, mode, slice, files, result.OutputPaths,
                        result.BatchFolderPath, isSuccess: true, summary: result.SummaryMessage);

                    RecordHistory(new JobHistoryEntry(
                        Guid.NewGuid().ToString("N"),
                        finishedAt,
                        mode.ToString(),
                        slice.Label,
                        result.SummaryMessage,
                        revealTarget,
                        result.OutputPaths.Count,
                        IsSuccess: true,
                        IsBatchFolder: !string.IsNullOrEmpty(result.BatchFolderPath),
                        Details: details));

                    if (!string.IsNullOrEmpty(result.BatchFolderPath))
                    {
                        NativeMethods.NotifyShellItemCreated(result.BatchFolderPath);
                    }
                    else
                    {
                        foreach (var outPath in result.OutputPaths)
                        {
                            NativeMethods.NotifyShellItemCreated(outPath);
                        }
                    }
                }
            }
            finally
            {
                _jobQueueLock.Release();
                cts.Dispose();
            }
        }
        catch (Exception ex)
        {
            DiagnosticsService.LogError($"UI Job Error ({slice.Label})", ex);
            _control?.AppendLog($"UI ERROR [{slice.Label}]: {ex.Message}");
            var now = DateTime.Now;
            string details = BuildJobDetails(
                now, TimeSpan.Zero, mode, slice, files, [],
                null, isSuccess: false, summary: ex.Message,
                extraBlockTitle: "UNHANDLED EXCEPTION",
                extraBlockContent: ex.ToString());

            RecordHistory(new JobHistoryEntry(
                Guid.NewGuid().ToString("N"),
                now,
                mode.ToString(),
                slice.Label,
                ex.Message,
                null,
                0,
                IsSuccess: false,
                IsBatchFolder: false,
                Details: details));

            await Dispatcher.InvokeAsync(() =>
                MessageBox.Show(ex.ToString(), $"Clementine Error ({slice.Label})", MessageBoxButton.OK, MessageBoxImage.Error));
        }
    }

    private static string BuildJobDetails(
        DateTime timestamp,
        TimeSpan duration,
        WheelMode mode,
        WheelSlice slice,
        string[] inputs,
        IReadOnlyList<string> outputs,
        string? batchFolderPath,
        bool isSuccess,
        string summary,
        string? extraBlockTitle = null,
        string? extraBlockContent = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Timestamp : {timestamp:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Mode      : {mode}");
        sb.AppendLine($"Action    : {slice.Label} ({slice.Id})");
        sb.AppendLine($"Status    : {(isSuccess ? "Success" : "Failed")}{(duration.TotalMilliseconds >= 1 ? $" ({duration.TotalSeconds:0.00}s)" : "")}");
        sb.AppendLine($"Summary   : {summary}");

        if (inputs.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Inputs ({inputs.Length}):");
            foreach (var f in inputs)
                sb.AppendLine($"  - {f}");
        }

        if (!string.IsNullOrWhiteSpace(batchFolderPath))
        {
            sb.AppendLine();
            sb.AppendLine("Batch Folder:");
            sb.AppendLine($"  {batchFolderPath}");
        }

        if (outputs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Outputs ({outputs.Count}):");
            foreach (var o in outputs)
                sb.AppendLine($"  - {o}");
        }

        if (!string.IsNullOrWhiteSpace(extraBlockContent))
        {
            sb.AppendLine();
            sb.AppendLine($"=== {extraBlockTitle ?? "DETAILS"} ===");
            sb.AppendLine(extraBlockContent.TrimEnd());
        }

        return sb.ToString().TrimEnd();
    }

    private void RecordHistory(JobHistoryEntry entry)
    {
        Dispatcher.Invoke(() =>
        {
            _history.Add(entry);
            _control?.RefreshHistory(_history.Entries);
            _tray?.UpdateRecentJobs(_history.Entries);
        });
    }

    private void ClearJobHistory()
    {
        Dispatcher.Invoke(() =>
        {
            _history.Clear();
            _control?.RefreshHistory(_history.Entries);
            _tray?.UpdateRecentJobs(_history.Entries);
            _control?.AppendLog("Cleared recent jobs history.");
        });
    }

    private void ShowControlWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_control == null) return;
            bool wasHidden = !_control.IsVisible;
            if (wasHidden)
            {
                _control.CenterOnActiveMonitor();
                _control.Show();
            }
            if (_control.WindowState == WindowState.Minimized) _control.WindowState = WindowState.Normal;
            _control.Activate();
        });
    }

    private void ApplySettingsChanged()
    {
        _settings.Save();
        _dragHook?.UpdateBindings(_settings);

        bool startup = AppSettings.IsStartWithWindowsEnabled();
        _tray?.SyncState(_settings, startup);
        _control?.SyncControls(_settings, startup);
        _control?.RefreshHistory(_history.Entries);

        var (convKeys, toolsKeys, _) = _settings.GetHotkeyLabels();
        _control?.AppendLog($"Settings saved (Hotkeys: {convKeys} / {toolsKeys}, Batch folders: {(_settings.UseBatchSubfolders ? "On" : "Off")}).");
    }

    private void UpdateProfile(PerformanceProfile profile)
    {
        _settings.Profile = profile;
        _settings.Save();
        bool startup = AppSettings.IsStartWithWindowsEnabled();
        _tray?.SyncState(_settings, startup);
        _control?.SyncControls(_settings, startup);
        _control?.AppendLog($"Performance profile set to {profile} (max {_settings.GetMaxWorkerThreads()} worker threads).");
    }

    private void UpdateStartup(bool enabled)
    {
        AppSettings.SetStartWithWindows(enabled);
        bool actual = AppSettings.IsStartWithWindowsEnabled();
        _tray?.SyncState(_settings, actual);
        _control?.SyncControls(_settings, actual);
        _control?.AppendLog(actual ? "Start with Windows enabled." : "Start with Windows disabled.");
    }

    private void StartPipeListener()
    {
        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;

        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    ShowControlWindow();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, token);
                }
            }
        }, token);
    }

    private static void SignalExistingInstanceToShow()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(600);
        }
        catch { }
    }

    private void ExitCleanly()
    {
        DiagnosticsService.LogInfo("Clementine shutting down cleanly.");
        _pipeCts?.Cancel();
        _dragHook?.Dispose();
        _tray?.Dispose();
        _wheel?.Close();
        _control?.ForceClose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        Shutdown();
    }
}