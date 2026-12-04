// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// App.xaml.cs is the main orchestrator for all of Clementine.
//
// It doesn't draw the wheel or convert files itself. Instead, it wakes up every
// helper when the program starts, connects them together, makes sure
// only ONE copy of Clementine runs at a time, and directs traffic whenever you
// drop a file onto a slice of the radial wheel:
//
//   - Need a studio window first (like Video Trim or Photo Crop)? Opens it.
//   - Ready to convert? Shows the floating progress pill and queues the job.
//   - Job finished? Saves the result to Recent Jobs and refreshes File Explorer.
// =============================================================================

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
    // Unique IDs used so Windows knows who we are and so two copies of Clementine never collide
    private const string MutexName = "Clementine_SingleInstance_Mutex_v1"; // Lock name for single-instance check
    private const string PipeName = "Clementine_SingleInstance_Pipe_v1";   // Private walkie-talkie channel between launches
    private const string AppUserModelId = "Clementine.FileConverter";      // Tells Windows notifications who sent them

    private Mutex? _instanceMutex;                // Holds the "I am the one running copy!" lock
    private CancellationTokenSource? _pipeCts;    // Switch to cleanly stop our background walkie-talkie listener on quit

    // A "SemaphoreSlim(1, 1)" is like a one-person-at-a-time bathroom key:
    // if you drop 3 batches back-to-back, they line up neatly and run one at a time instead of crashing into each other.
    private readonly SemaphoreSlim _jobQueueLock = new(1, 1);

    // All the major team members that make up Clementine
    private AppSettings _settings = new();                // User preferences
    private readonly JobHistoryStore _history = new();    // Past exports & error logs
    private ConversionService? _converter;                // The worker that runs FFmpeg, ImageMagick, etc.
    private TrayService? _tray;                           // The little orange icon by the Windows clock
    private KeyboardDragHook? _dragHook;                  // The lookout watching for file drags + hotkeys
    private WheelWindow? _wheel;                          // The radial menu that pops up at your cursor
    private ControlWindow? _control;                      // The main dashboard (Recent Jobs, Settings, Diagnostics)

    /// <summary>
    /// The very first method that runs when you double-click Clementine.exe.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1. Put safety nets in place first so even a startup crash gets written to clementine.log
        WireCrashHandlers();
        DiagnosticsService.LogInfo($"Clementine v{DiagnosticsService.GetAppVersion()} starting ({(DiagnosticsService.IsPortableMode ? "Portable" : "Installed")}).");

        // Tell Windows our official App ID so taskbar icons and toast notifications group properly
        NativeMethods.SetCurrentProcessExplicitAppUserModelID(AppUserModelId);

        // 2. Single-instance check: try to grab the global "Mutex" lock.
        // If another copy of Clementine is ALREADY holding it, send it a "show your window!" message and exit this duplicate.
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SignalExistingInstanceToShow();
            Shutdown();
            return;
        }

        // 3. Load saved settings and past job history from disk
        _settings = AppSettings.Load();
        _history.Load();

        // 4. Create all of Clementine's core components
        _converter = new ConversionService(_settings);
        _control = new ControlWindow(_settings);
        _wheel = new WheelWindow();
        _tray = new TrayService(_settings);
        _dragHook = new KeyboardDragHook(_settings);

        // 5. Connect the system tray menu buttons to our conductor methods
        _tray.OpenRequested += ShowControlWindow;
        _tray.QuitRequested += ExitCleanly;
        _tray.ClearHistoryRequested += ClearJobHistory;
        _tray.ProfileChanged += UpdateProfile;
        _tray.StartupToggled += UpdateStartup;

        // 6. Connect the main Control Window buttons/switches to our conductor methods
        _control.ProfileChanged += UpdateProfile;
        _control.StartupToggled += UpdateStartup;
        _control.SettingsChanged += ApplySettingsChanged;
        _control.RecordingStateChanged += paused => _dragHook?.SetPaused(paused); // Pause hook while recording a custom macro
        _control.ClearHistoryRequested += ClearJobHistory;
        _control.QuitRequested += ExitCleanly;

        // Populate both the dashboard and the tray menu with any saved recent jobs
        _control.RefreshHistory(_history.Entries);
        _tray.UpdateRecentJobs(_history.Entries);

        // 7. Connect the drag lookout to the radial wheel.
        // "Dispatcher.BeginInvoke" safely hands the command over to the UI thread (only the UI thread is allowed to touch windows!).
        _dragHook.WheelTriggered += mode => Dispatcher.BeginInvoke(() => _wheel.ShowAtCursor(mode));
        _dragHook.WheelModeChanged += mode => Dispatcher.BeginInvoke(() => _wheel.SwitchMode(mode));
        _dragHook.WheelDismissed += () => Dispatcher.BeginInvoke(() => _wheel.Dismiss());

        // 8. Connect the radial wheel back to the lookout and job runner
        _wheel.WheelClosed += () => _dragHook.NotifyWheelHidden();
        _wheel.SliceDropped += (mode, slice, files) =>
        {
            _dragHook.MarkDropConsumed();
            // "_ =" starts the async job in the background without freezing the wheel
            _ = RunJobAsync(mode, slice, files);
        };

        // 9. Turn on the keyboard/mouse lookout and the single-instance walkie-talkie
        _dragHook.Start();
        StartPipeListener();

        // 10. Show the main window unless Windows launched us silently with "--minimized"
        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowControlWindow();
        }
    }

    /// <summary>
    /// Installs three global safety nets so if an unexpected bug ever happens,
    /// Clementine records the full details into clementine.log instead of vanishing silently.
    /// </summary>
    private void WireCrashHandlers()
    {
        // Safety net 1: Errors on the main UI thread (buttons, windows, drawing)
        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticsService.LogError("Unhandled UI Exception", args.Exception);
            _control?.AppendLog($"CRASH: {args.Exception.Message} (details saved to clementine.log)");
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{args.Exception.Message}\n\nFull details were written to:\n{DiagnosticsService.LogFilePath}",
                "Clementine Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true; // Keep Clementine alive if possible
        };

        // Safety net 2: Fatal errors anywhere else in the process
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DiagnosticsService.LogError("Fatal AppDomain Exception", ex);
            else
                DiagnosticsService.LogError("Fatal AppDomain Exception", args.ExceptionObject?.ToString() ?? "Unknown error");
        };

        // Safety net 3: Forgotten background Task errors
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticsService.LogError("Unobserved Task Exception", args.Exception);
            args.SetObserved();
        };
    }

    /// <summary>
    /// Runs the full life cycle of a dropped file job:
    ///   Step 1: If the user chose an interactive Tool (like Trim, Crop, or Compress), open its editor/dialog first.
    ///   Step 2: Show the floating corner progress pill (if enabled in Settings).
    ///   Step 3: Wait our turn in the queue, then run the actual conversion on a background thread.
    ///   Step 4: Save a detailed report to Recent Jobs, show Done/Error, and tell Explorer a new file appeared.
    /// </summary>
    private async Task RunJobAsync(WheelMode mode, WheelSlice slice, string[] files)
    {
        try
        {
            if (_converter == null || files.Length == 0) return;

            // Tiny 60ms pause so the radial wheel finishes closing before any popup dialog appears
            await Task.Delay(60);

            ToolOptions? toolOptions = null;

            // -----------------------------------------------------------------
            // STEP 1: INTERACTIVE TOOLS & CREATIVE STUDIOS
            // If the user dropped files onto a Tools slice that needs extra input,
            // we ask them first. If they click Cancel, we return immediately and do nothing.
            // -----------------------------------------------------------------
            if (mode == WheelMode.Tools)
            {
                var category = WheelCatalog.DetectCategory(files[0]);

                if (slice.Id == "compress")
                {
                    // Ask what target file size (KB or MB) they want to shrink the file down to
                    long firstSize = File.Exists(files[0]) ? new FileInfo(files[0]).Length : 1_048_576;
                    bool defaultKb = category == FileCategory.Image;
                    var targetBytes = await Dispatcher.InvokeAsync(() =>
                        QuickToolDialog.AskTargetSizeBytes($"Compress {category}", firstSize, defaultKb));
                    if (!targetBytes.HasValue) return; // User clicked Cancel
                    toolOptions = new ToolOptions(TargetBytes: targetBytes.Value);
                }
                else if (slice.Id == "speed")
                {
                    // Ask how fast or slow to make the video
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
                    // InvariantCulture ensures "0.25" always parses with a dot even on European Windows PCs
                    toolOptions = new ToolOptions(SpeedMultiplier: double.Parse(choice, System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (slice.Id == "channels")
                {
                    // Ask how to mix or swap Left/Right audio channels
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
                    // Open the visual Collage Grid builder so the user can arrange photos
                    var collageRes = await Dispatcher.InvokeAsync(() => CollageEditorWindow.ShowEditor(files));
                    if (collageRes == null) return;
                    toolOptions = new ToolOptions(
                        CollageLayout: collageRes.Layout,
                        OrderedFiles: collageRes.OrderedFiles);
                }
                else if (slice.Id == "pdf-merge")
                {
                    // Open the visual PDF page organizer to reorder or merge pages
                    var pages = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowEditor(files, _settings));
                    if (pages == null || pages.Count == 0) return;
                    toolOptions = new ToolOptions(PdfPages: pages);
                }
                else if (slice.Id is "pdf-split" or "split" or "pdf-organize" or "organize" && category == FileCategory.Pdf)
                {
                    // Open the PDF split studio so the user can group pages into separate PDFs
                    var groups = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowSplitEditor(files[0], _settings));
                    if (groups == null || groups.Count == 0) return;
                    toolOptions = new ToolOptions(PdfSplitGroups: groups);
                }
                else if (slice.Id == "to-pdf" && files.Length > 1)
                {
                    // When combining multiple images into one PDF, let the user drag them into page order
                    var orderedImages = await Dispatcher.InvokeAsync(() => PdfMergeEditorWindow.ShowImagePdfEditor(files, _settings));
                    if (orderedImages == null || orderedImages.Length == 0) return;
                    toolOptions = new ToolOptions(OrderedFiles: orderedImages);
                }
                else if (category == FileCategory.Image &&
                         slice.Id is "crop" or "crop-adjust" or "adjust" or "rotate"
                                  or "annotate" or "annotate-redact" or "redact" or "markup" or "edit")
                {
                    // Open Photo Studio on whichever tab matches the slice they picked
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
                    // Open Video Studio on Trim/Split or Crop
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
                    // Open Audio Studio on Trim/Split or Bleep/Censor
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
                    // Open Metadata Studio (Batch mode if multiple files were dropped, Single mode for 1 file)
                    var metaSpec = await Dispatcher.InvokeAsync(() =>
                        files.Length > 1
                            ? MetadataEditorWindow.ShowBatchEditor(files)
                            : MetadataEditorWindow.ShowEditor(files[0], category));
                    if (metaSpec == null) return;
                    toolOptions = new ToolOptions(MetadataEdit: metaSpec);
                }
            }

            // -----------------------------------------------------------------
            // STEP 2: SHOW FLOATING PROGRESS PILL
            // "cts" is a cancel button token: clicking Cancel on the pill trips cts.Cancel()
            // so FFmpeg or ImageMagick stops immediately.
            // -----------------------------------------------------------------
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

            // -----------------------------------------------------------------
            // STEP 3: WAIT IN LINE & RUN THE ACTUAL CONVERSION IN THE BACKGROUND
            // -----------------------------------------------------------------
            await _jobQueueLock.WaitAsync();
            try
            {
                var startedAt = DateTime.Now;

                // Task.Run moves the heavy work off the UI thread so Clementine stays smooth and clickable
                var result = await Task.Run(
                    () => _converter.ExecuteAsync(mode, slice, files, p => pill?.UpdateProgress(p), cts.Token, toolOptions),
                    cts.Token);

                var finishedAt = DateTime.Now;
                var duration = finishedAt - startedAt;

                // -------------------------------------------------------------
                // STEP 4: HANDLE THE OUTCOME (ERROR, QR TEXT, OR SAVED FILES)
                // -------------------------------------------------------------
                if (!string.IsNullOrEmpty(result.ErrorMessage))
                {
                    // Case A: Something went wrong (or the user canceled)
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
                    // Case B: QR Reader decoded text or a web link — show it in a copyable popup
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
                    // Case C: Normal success — new file(s) or a Batch folder were created!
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

                    // Politely nudge Windows File Explorer so the new file/folder shows up immediately without pressing F5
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
                // Always hand back the queue key and clean up the cancel token, even if an error happened!
                _jobQueueLock.Release();
                cts.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Catch-all if a UI dialog or unexpected C# bug throws before/after the conversion runs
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

    /// <summary>
    /// Formats a clean, receipt-style text report for each finished job so you can
    /// click any card in "Recent Jobs" and read (or copy) every input, output, and error detail.
    /// </summary>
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

    /// <summary>
    /// Adds a finished job to history.json and refreshes both the Control Window and Tray menu.
    /// </summary>
    private void RecordHistory(JobHistoryEntry entry)
    {
        Dispatcher.Invoke(() =>
        {
            _history.Add(entry);
            _control?.RefreshHistory(_history.Entries);
            _tray?.UpdateRecentJobs(_history.Entries);
        });
    }

    /// <summary>
    /// Empties the Recent Jobs list across disk, Control Window, and Tray menu.
    /// </summary>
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

    /// <summary>
    /// Brings the main Control Window onto the monitor where your mouse cursor currently is and focuses it.
    /// </summary>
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

    /// <summary>
    /// Saves changed settings and notifies the drag hook, tray icon, and Control Window right away.
    /// </summary>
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

    /// <summary>
    /// Updates Eco / Balanced / Turbo speed mode and keeps both the Tray menu and Settings tab in sync.
    /// </summary>
    private void UpdateProfile(PerformanceProfile profile)
    {
        _settings.Profile = profile;
        _settings.Save();
        bool startup = AppSettings.IsStartWithWindowsEnabled();
        _tray?.SyncState(_settings, startup);
        _control?.SyncControls(_settings, startup);
        _control?.AppendLog($"Performance profile set to {profile} (max {_settings.GetMaxWorkerThreads()} worker threads).");
    }

    /// <summary>
    /// Turns "Start with Windows" on or off, then reads the actual Registry value back to confirm it worked.
    /// </summary>
    private void UpdateStartup(bool enabled)
    {
        AppSettings.SetStartWithWindows(enabled);
        bool actual = AppSettings.IsStartWithWindowsEnabled();
        _tray?.SyncState(_settings, actual);
        _control?.SyncControls(_settings, actual);
        _control?.AppendLog(actual ? "Start with Windows enabled." : "Start with Windows disabled.");
    }

    /// <summary>
    /// Runs a quiet background "walkie-talkie" (Named Pipe) listener.
    /// If you double-click Clementine's desktop icon while it's already running in the tray,
    /// the new copy pings this pipe, and we pop our existing window right to the front!
    /// </summary>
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
                    break; // Clean shutdown requested
                }
                catch
                {
                    await Task.Delay(250, token); // Brief pause before retrying if Windows was busy
                }
            }
        }, token);
    }

    /// <summary>
    /// Called by a SECOND launch of Clementine.exe to ping the first copy's walkie-talkie so it wakes up.
    /// </summary>
    private static void SignalExistingInstanceToShow()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(600); // Wait up to 0.6 seconds for the running copy to answer
        }
        catch { }
    }

    /// <summary>
    /// Shuts down every part of Clementine in a tidy order so no hooks, tray icons, or locks get left behind.
    /// </summary>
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