// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// ControlWindow.xaml.cs is the brain behind Clementine's main dashboard window.
// 
// It powers five distinct features inside the window:
//
//   1. Smooth Scrolling:
//		  Upgrades WPF's normally bumpy mouse-wheel jumps into smooth, gliding
//		  scroll motion (while still letting nested error boxes scroll on
//		  their own).
//   2. Custom Macro Recorder:
//		  Listens for keyboard combos, F13-F24, or Mouse 4/5 when you click 
//		  "Record" in Settings.
//   3. Recent Jobs Console:
//		  Builds clickable, expandable receipt cards for every finished
//		  conversion and error log (with one-click Open, Reveal, and Copy).
//   4. Live System Telemetry & Engine Health:
//		  Measures RAM/CPU once a second (and pauses when hidden so idle tray
//		  usage stays near 0%) and probes all	7 bundled CLI engines (FFmpeg,
//		  ImageMagick, etc.).
//   5. Hide-to-Tray Behavior:
//		  Clicking the window's "X" hides it to the tray instead of quitting
//		  the app—only clicking "Quit" truly shuts down.
// =============================================================================

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Clementine;

public partial class ControlWindow : Window
{
    // Tracks which of the 3 top tabs is currently open
    private enum ActiveTab { History, Settings, System }

    // Tracks whether the macro recorder is idle, recording Convert, or recording Tools
    private enum RecordTarget { None, Convert, Tools }

    // =========================================================================
    // SMOOTH SCROLL CONTROLLER
    // Normally, one click of a mouse wheel teleports a WPF list abruptly.
    // This tiny animation helper catches each wheel notch, moves a "target spot"
    // 32 pixels up or down, and glides smoothly toward it on every monitor frame!
    // =========================================================================
    private sealed class SmoothScrollController : IDisposable
    {
        private const double PixelsPerNotch = 32.0; // Distance moved per single mouse-wheel click
        private const double DampingRate = 15.0;    // How snappy the glide stops (higher = faster settle)

        private readonly ScrollViewer _sv;
        private double _targetOffset; // Where we want the scrollbar to end up
        private bool _isAnimating;    // True while actively gliding frame-by-frame
        private long _lastTicks;      // High-precision stopwatch timestamp from the previous frame

        public SmoothScrollController(ScrollViewer sv)
        {
            _sv = sv;
            _sv.PreviewMouseWheel += OnPreviewMouseWheel;
            _sv.PreviewMouseDown += OnPreviewMouseDown;
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Yield immediately if the user clicks or drags the scrollbar thumb manually
            StopAnimation();
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_sv.ScrollableHeight <= 0.5) return;

            // Let nested scrollable text boxes (e.g. expanded job error consoles) scroll first if they still have room
            if (e.OriginalSource is DependencyObject dep && CanNestedTextBoxScroll(dep, e.Delta))
                return;

            e.Handled = true; // Take over scrolling from WPF's default jumpy handler

            if (!_isAnimating)
                _targetOffset = _sv.VerticalOffset;

            // Windows reports 120 units per wheel click (positive = up, negative = down)
            double step = -(e.Delta / 120.0) * PixelsPerNotch;
            _targetOffset = Math.Clamp(_targetOffset + step, 0.0, _sv.ScrollableHeight);

            if (!_isAnimating)
            {
                _isAnimating = true;
                _lastTicks = Stopwatch.GetTimestamp();
                // CompositionTarget.Rendering fires once per screen refresh (60Hz, 144Hz, etc.)
                CompositionTarget.Rendering += OnRenderFrame;
            }
        }

        /// <summary>
        /// Walks up the visual tree from whatever the mouse is hovering over.
        /// If the cursor is inside an expanded job-details TextBox that can still scroll
        /// in the wheel's direction, returns true so we don't steal its wheel event!
        /// </summary>
        private bool CanNestedTextBoxScroll(DependencyObject source, int delta)
        {
            DependencyObject? cur = source;
            while (cur != null && !ReferenceEquals(cur, _sv))
            {
                if (cur is TextBox tb)
                {
                    var innerSv = FindVisualChild<ScrollViewer>(tb);
                    if (innerSv != null && innerSv.ScrollableHeight > 0.5)
                    {
                        if (delta < 0 && innerSv.VerticalOffset < innerSv.ScrollableHeight - 0.5)
                            return true;
                        if (delta > 0 && innerSv.VerticalOffset > 0.5)
                            return true;
                    }
                    return false;
                }
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        /// <summary>
        /// Runs every screen refresh while gliding. Uses frame-rate-independent exponential easing
        /// so scrolling feels identically smooth on 60Hz laptops and 240Hz gaming monitors!
        /// </summary>
        private void OnRenderFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - _lastTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
            _lastTicks = now;

            double current = _sv.VerticalOffset;
            double clampedTarget = Math.Clamp(_targetOffset, 0.0, _sv.ScrollableHeight);
            double diff = clampedTarget - current;

            // Close enough (within 0.35 px) -> snap cleanly to the target and stop burning GPU frames
            if (Math.Abs(diff) <= 0.35)
            {
                _sv.ScrollToVerticalOffset(clampedTarget);
                StopAnimation();
                return;
            }

            // Move a smooth fraction of the remaining distance based on how much time elapsed
            double alpha = 1.0 - Math.Exp(-DampingRate * dt);
            _sv.ScrollToVerticalOffset(current + diff * alpha);
        }

        private void StopAnimation()
        {
            if (!_isAnimating) return;
            _isAnimating = false;
            CompositionTarget.Rendering -= OnRenderFrame;
        }

        public void Dispose()
        {
            StopAnimation();
            _sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            _sv.PreviewMouseDown -= OnPreviewMouseDown;
        }
    }

    // -------------------------------------------------------------------------
    // WINDOW FIELDS & STATE
    // -------------------------------------------------------------------------
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _telemetryTimer; // 1-second timer for RAM & CPU meters
    private readonly HashSet<string> _expandedHistoryIds = new(StringComparer.Ordinal); // Remembers which job cards are currently unfolded
    private readonly List<SmoothScrollController> _smoothScrollers = [];
    private bool _logScrollerAttached;

    private RecordTarget _recordTarget = RecordTarget.None;
    private readonly HashSet<int> _recordedVks = []; // Keys pressed during an active macro recording

    private CancellationTokenSource? _probeCts; // Cancels an older engine scan if you click Refresh again
    private TimeSpan _lastCpuTime;              // Previous CPU time sample used to calculate % usage
    private DateTime _lastSampleUtc;            // Wall-clock time of the previous CPU sample
    private bool _suppressEvents;               // Temporarily mutes UI events while SyncControls populates dropdowns/checkboxes
    private bool _allowRealClose;               // False = clicking "X" hides to tray; True = actually close on Quit

    // Events that notify App.xaml.cs when the user changes a setting or clicks Quit
    public event Action<PerformanceProfile>? ProfileChanged;
    public event Action<bool>? StartupToggled;
    public event Action? SettingsChanged;
    public event Action<bool>? RecordingStateChanged;
    public event Action? ClearHistoryRequested;
    public event Action? QuitRequested;

    public ControlWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        // Show e.g. "v1.0.0  •  PORTABLE" or "v1.0.0  •  INSTALLED" in the green top-right pill
        string modeTag = DiagnosticsService.IsPortableMode ? "PORTABLE" : "INSTALLED";
        VersionBadgeText.Text = $"v{DiagnosticsService.GetAppVersion()}  •  {modeTag}";

        // Attach our smooth scrolling helper to the scrollable panels
        _smoothScrollers.Add(new SmoothScrollController(HistoryScrollViewer));
        _smoothScrollers.Add(new SmoothScrollController(SettingsView));
        _smoothScrollers.Add(new SmoothScrollController(EnginesScrollViewer));

        // Update RAM/CPU telemetry every 1 second — ONLY while this window is visible!
        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _telemetryTimer.Tick += (_, _) => SampleTelemetry();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ResetCpuBaseline();
                SampleTelemetry();
                _ = RefreshEngineStatusAsync();
                _telemetryTimer.Start();
            }
            else
            {
                // Window hidden to tray -> stop recording and pause telemetry so idle CPU stays near 0%
                CancelMacroRecording();
                _telemetryTimer.Stop();
            }
        };

        SetActiveTab(ActiveTab.History);
        SyncControls(_settings, AppSettings.IsStartWithWindowsEnabled());
        _ = RefreshEngineStatusAsync();
        AppendLog("Clementine daemon active. Hold your configured drag hotkey in Explorer.");
    }

    /// <summary>
    /// A WPF ListBox builds its internal ScrollViewer lazily the first time it becomes visible.
    /// Once the System tab loads, we find that hidden ScrollViewer and attach smooth scrolling to it.
    /// </summary>
    private void AttachLogListSmoothScroll()
    {
        if (_logScrollerAttached) return;
        var innerSv = FindVisualChild<ScrollViewer>(LogList);
        if (innerSv != null)
        {
            _smoothScrollers.Add(new SmoothScrollController(innerSv));
            _logScrollerAttached = true;
        }
    }

    /// <summary>
    /// Searches downward through a WPF control's visual children to find the first child of type T
    /// (for example, finding the ScrollViewer hidden inside a ListBox or TextBox).
    /// </summary>
    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var found = FindVisualChild<T>(child);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>
    /// Places this window neatly in the middle of whichever monitor your mouse cursor is on
    /// (accounting for taskbar space and 4K/high-DPI display zoom).
    /// </summary>
    public void CenterOnActiveMonitor()
    {
        try
        {
            var cursor = Forms.Cursor.Position;
            var areaPx = Forms.Screen.FromPoint(cursor).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double left = areaPx.Left / sx;
            double top = areaPx.Top / sy;
            double width = areaPx.Width / sx;
            double height = areaPx.Height / sy;

            double winW = ActualWidth > 0 ? ActualWidth : Width;
            double winH = ActualHeight > 0 ? ActualHeight : Height;

            Left = left + Math.Max(0, (width - winW) / 2.0);
            Top = top + Math.Max(0, (height - winH) / 2.0);
        }
        catch { }
    }

    /// <summary>
    /// Pushes every saved preference from AppSettings into the visible dropdowns, checkboxes, and labels.
    /// "_suppressEvents = true" stops those programmatic updates from triggering fake "user changed setting!" saves.
    /// </summary>
    public void SyncControls(AppSettings settings, bool startWithWindows)
    {
        _suppressEvents = true;

        var (convKeys, toolsKeys, _) = settings.GetHotkeyLabels();
        HotkeySubtitleText.Text = $"Hold {convKeys} + Drag to convert  |  {toolsKeys} + Drag for tools";

        ProfileCombo.SelectedIndex = settings.Profile switch
        {
            PerformanceProfile.Eco => 0,
            PerformanceProfile.Balanced => 1,
            PerformanceProfile.Turbo => 2,
            _ => 1
        };

        HotkeyCombo.SelectedIndex = settings.HotkeyScheme switch
        {
            DragHotkeyScheme.Ctrl_CtrlAlt => 1,
            DragHotkeyScheme.Alt_CtrlAlt => 2,
            DragHotkeyScheme.CtrlShift_CtrlAltShift => 3,
            DragHotkeyScheme.Custom => 4,
            _ => 0
        };

        CustomMacroPanel.Visibility = settings.HotkeyScheme == DragHotkeyScheme.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
        CustomConvertDisplay.Text = AppSettings.FormatBinding(settings.CustomConvertKeys);
        CustomToolsDisplay.Text = AppSettings.FormatBinding(settings.CustomToolsKeys);

        OutputSameDirRadio.IsChecked = !settings.UseCustomOutputFolder;
        OutputCustomDirRadio.IsChecked = settings.UseCustomOutputFolder;
        CustomFolderBox.Text = string.IsNullOrWhiteSpace(settings.CustomOutputFolder)
            ? "(No folder selected)"
            : settings.CustomOutputFolder;
        CustomFolderRow.IsEnabled = settings.UseCustomOutputFolder;
        CustomFolderRow.Opacity = settings.UseCustomOutputFolder ? 1.0 : 0.45;

        BatchFoldersCheck.IsChecked = settings.UseBatchSubfolders;
        ShowToastCheck.IsChecked = settings.ShowDropNotifications;
        AutoDismissCheck.IsChecked = settings.AutoDismissToast;
        AutoDismissCheck.IsEnabled = settings.ShowDropNotifications;
        StartupCheck.IsChecked = startWithWindows;

        _suppressEvents = false;
    }

    // =========================================================================
    // CUSTOM MACRO RECORDER (KEYBOARD + EXTRA MOUSE BUTTONS)
    // Lets you bind any key, modifier combo, F13-F24, or Mouse 4 / Mouse 5.
    // While recording, we pause KeyboardDragHook so testing a key won't accidentally
    // trigger the radial wheel mid-recording.
    // =========================================================================
    private void OnRecordConvertClick(object sender, RoutedEventArgs e)
    {
        if (_recordTarget == RecordTarget.Convert) CancelMacroRecording();
        else BeginMacroRecording(RecordTarget.Convert);
    }

    private void OnRecordToolsClick(object sender, RoutedEventArgs e)
    {
        if (_recordTarget == RecordTarget.Tools) CancelMacroRecording();
        else BeginMacroRecording(RecordTarget.Tools);
    }

    private void BeginMacroRecording(RecordTarget target)
    {
        _recordTarget = target;
        _recordedVks.Clear();
        RecordingStateChanged?.Invoke(true); // Pause global drag hook while listening

        UpdateRecordButtonsVisual();
        MacroRecorderHint.Text = "Press any key, modifier combo, F13–F24, or Mouse 4 / Mouse 5... (Esc to cancel)";
        MacroRecorderHint.Foreground = new SolidColorBrush(Color.FromRgb(255, 168, 88));
    }

    private void CancelMacroRecording(string? statusNote = null)
    {
        if (_recordTarget == RecordTarget.None) return;
        _recordTarget = RecordTarget.None;
        _recordedVks.Clear();
        RecordingStateChanged?.Invoke(false); // Unpause global drag hook

        UpdateRecordButtonsVisual();
        CustomConvertDisplay.Text = AppSettings.FormatBinding(_settings.CustomConvertKeys);
        CustomToolsDisplay.Text = AppSettings.FormatBinding(_settings.CustomToolsKeys);

        MacroRecorderHint.Text = statusNote
            ?? "Supports keyboard keys, modifiers, F13–F24, and extra mouse buttons (Mouse 4 / Mouse 5). Left/Right/Middle clicks are reserved.";
        MacroRecorderHint.Foreground = statusNote != null
            ? new SolidColorBrush(Color.FromRgb(247, 150, 168))
            : new SolidColorBrush(Color.FromRgb(136, 148, 168));
    }

    /// <summary>
    /// Validates and saves the newly recorded key/mouse combo, rejecting duplicates
    /// if the user tries to assign the exact same trigger to both Convert and Tools.
    /// </summary>
    private void CommitRecordedMacro()
    {
        var normalized = AppSettings.NormalizeBinding(_recordedVks);
        if (normalized.Count == 0)
        {
            CancelMacroRecording();
            return;
        }

        var target = _recordTarget;
        var other = target == RecordTarget.Convert ? _settings.CustomToolsKeys : _settings.CustomConvertKeys;
        if (AppSettings.BindingsEqual(normalized, other))
        {
            CancelMacroRecording("Convert and Tools triggers must be different — binding unchanged.");
            return;
        }

        if (target == RecordTarget.Convert)
            _settings.CustomConvertKeys = normalized;
        else
            _settings.CustomToolsKeys = normalized;

        _recordTarget = RecordTarget.None;
        _recordedVks.Clear();
        RecordingStateChanged?.Invoke(false);

        UpdateRecordButtonsVisual();
        MacroRecorderHint.Text = $"Saved {target} trigger: {AppSettings.FormatBinding(normalized)}";
        MacroRecorderHint.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));

        SettingsChanged?.Invoke();
    }

    private void UpdateRecordButtonsVisual()
    {
        StyleRecordButton(RecordConvertBtn, _recordTarget == RecordTarget.Convert);
        StyleRecordButton(RecordToolsBtn, _recordTarget == RecordTarget.Tools);
    }

    /// <summary>Turns the active Record button bright orange ("Listening...") while waiting for input.</summary>
    private static void StyleRecordButton(Button btn, bool isRecording)
    {
        btn.Content = isRecording ? "Listening..." : "Record";
        btn.Background = isRecording
            ? new SolidColorBrush(Color.FromRgb(255, 138, 43))
            : new SolidColorBrush(Color.FromRgb(28, 52, 60));
        btn.Foreground = isRecording
            ? new SolidColorBrush(Color.FromRgb(11, 13, 18))
            : new SolidColorBrush(Color.FromRgb(64, 196, 214));
        btn.BorderBrush = isRecording
            ? new SolidColorBrush(Color.FromRgb(255, 138, 43))
            : new SolidColorBrush(Color.FromRgb(45, 90, 102));
        btn.FontWeight = isRecording ? FontWeights.Bold : FontWeights.Normal;
    }

    /// <summary>Captures keyboard presses while recording a custom macro.</summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordTarget == RecordTarget.None) return;

        e.Handled = true;
        // When Alt is pressed, WPF hides the real key inside e.SystemKey instead of e.Key
        Key realKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (realKey == Key.Escape)
        {
            CancelMacroRecording();
            return;
        }

        int vk = AppSettings.NormalizeVk(KeyInterop.VirtualKeyFromKey(realKey));
        if (AppSettings.IsForbiddenMacroVk(vk)) return;

        _recordedVks.Add(vk);
        UpdateLiveRecordingDisplay();

        // Non-modifier keys (like F13 or 'Q') commit immediately (keeping any held Ctrl/Alt/Shift with them).
        // Modifier-only combos (like Ctrl + Alt) wait until you release a key so you have time to press multiple modifiers!
        if (!AppSettings.IsModifierVk(vk))
        {
            CommitRecordedMacro();
        }
    }

    /// <summary>Finishes saving a modifier-only combo (like "Ctrl + Shift") as soon as you lift your finger.</summary>
    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_recordTarget == RecordTarget.None || _recordedVks.Count == 0) return;

        Key realKey = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = AppSettings.NormalizeVk(KeyInterop.VirtualKeyFromKey(realKey));
        if (AppSettings.IsModifierVk(vk) && _recordedVks.Contains(vk))
        {
            e.Handled = true;
            CommitRecordedMacro();
        }
    }

    /// <summary>Captures Mouse 4 / Mouse 5 side-button clicks while recording a custom macro.</summary>
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_recordTarget == RecordTarget.None) return;

        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            e.Handled = true;
            int vk = e.ChangedButton == MouseButton.XButton1
                ? AppSettings.VkXButton1
                : AppSettings.VkXButton2;
            _recordedVks.Add(vk);
            UpdateLiveRecordingDisplay();
            CommitRecordedMacro();
            return;
        }

        // Ignore/reject Right & Middle clicks while recording; allow Left-clicking the Record button itself to toggle off
        if (e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            e.Handled = true;
            MacroRecorderHint.Text = "Left, Right, and Middle mouse buttons are reserved. Press Mouse 4, Mouse 5, or a keyboard key.";
            MacroRecorderHint.Foreground = new SolidColorBrush(Color.FromRgb(247, 150, 168));
        }
    }

    /// <summary>If you click away to another app mid-recording, safely cancel recording.</summary>
    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        CancelMacroRecording();
    }

    private void UpdateLiveRecordingDisplay()
    {
        string preview = AppSettings.FormatBinding(_recordedVks.ToList());
        if (_recordTarget == RecordTarget.Convert)
            CustomConvertDisplay.Text = preview;
        else if (_recordTarget == RecordTarget.Tools)
            CustomToolsDisplay.Text = preview;
    }

    // =========================================================================
    // RECENT JOBS CONSOLE
    // Draws the stack of finished job cards, or a friendly "how to get started"
    // hint box when history is empty.
    // =========================================================================
    public void RefreshHistory(IReadOnlyList<JobHistoryEntry> entries)
    {
        Dispatcher.Invoke(() =>
        {
            HistoryHeaderText.Text = $"RECENT EXPORTS ({entries.Count})  —  CLICK ANY CARD TO EXPAND";
            ClearHistoryBtn.IsEnabled = entries.Count > 0;
            HistoryStack.Children.Clear();

            if (entries.Count == 0)
            {
                _expandedHistoryIds.Clear();
                var (convKeys, toolsKeys, _) = _settings.GetHotkeyLabels();
                HistoryStack.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(18, 22, 31)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(36, 43, 58)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(16),
                    Margin = new Thickness(0, 8, 0, 0),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "No recent jobs yet",
                                FontFamily = new FontFamily("Consolas"),
                                FontSize = 13,
                                FontWeight = FontWeights.Bold,
                                Foreground = new SolidColorBrush(Color.FromRgb(200, 208, 220))
                            },
                            new TextBlock
                            {
                                Text = $"Drag any file in File Explorer while holding {convKeys} (Convert) or {toolsKeys} (Tools). Completed files, Batch folders, and full error logs will appear here.",
                                FontSize = 11.5,
                                Foreground = new SolidColorBrush(Color.FromRgb(139, 150, 168)),
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 6, 0, 0)
                            }
                        }
                    }
                });
                return;
            }

            foreach (var entry in entries)
            {
                HistoryStack.Children.Add(BuildHistoryCard(entry));
            }
        });
    }

    /// <summary>
    /// Builds one rich, expandable card for a finished job:
    ///   - Top row:  Colored badge (CONVERT / TOOLS / ERROR), action title, timestamp, and Open/Reveal/Path buttons.
    ///   - Drawer:   Hidden by default; clicking the card unfolds a scrollable, copyable diagnostic log box.
    /// </summary>
    private UIElement BuildHistoryCard(JobHistoryEntry entry)
    {
        bool exists = JobHistoryStore.PathExists(entry.OutputPath);
        bool isExpanded = _expandedHistoryIds.Contains(entry.Id);
        string fullDetailsText = JobHistoryStore.GetDisplayDetails(entry);

        // Red-tinted border for errors, dark slate border for successes
        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(18, 22, 31)),
            BorderBrush = new SolidColorBrush(entry.IsSuccess
                ? Color.FromRgb(38, 46, 62)
                : Color.FromRgb(108, 46, 62)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var cardStack = new StackPanel();
        var headerRow = new DockPanel();

        // Right-side quick action buttons (only shown if the output file or Batch folder still exists)
        if (exists && !string.IsNullOrWhiteSpace(entry.OutputPath))
        {
            string target = entry.OutputPath;
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };

            var openBtn = new Button
            {
                Content = "Open",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                Background = new SolidColorBrush(Color.FromRgb(26, 48, 56)),
                Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(42, 86, 98))
            };
            openBtn.Click += (_, _) => JobHistoryStore.OpenTarget(target);

            var revealBtn = new Button
            {
                Content = "Reveal",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11
            };
            revealBtn.Click += (_, _) => JobHistoryStore.RevealTarget(target);

            var copyPathBtn = new Button
            {
                Content = "Path",
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                ToolTip = "Copy output path to clipboard"
            };
            copyPathBtn.Click += async (_, _) =>
            {
                try
                {
                    Clipboard.SetText(target);
                    copyPathBtn.Content = "Copied";
                    await Task.Delay(1400);
                    copyPathBtn.Content = "Path";
                }
                catch { }
            };

            actions.Children.Add(openBtn);
            actions.Children.Add(revealBtn);
            actions.Children.Add(copyPathBtn);
            DockPanel.SetDock(actions, Dock.Right);
            headerRow.Children.Add(actions);
        }

        // Left-side clickable area that toggles the collapsible details drawer open/closed
        var toggleArea = new DockPanel
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = "Click to expand or collapse full job details"
        };

        // Little arrow icon: ▾ when expanded, ▸ when collapsed
        var chevronText = new TextBlock
        {
            Text = isExpanded ? "\u25BE" : "\u25B8",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 8, 0),
            Width = 12
        };
        DockPanel.SetDock(chevronText, Dock.Left);
        toggleArea.Children.Add(chevronText);

        var info = new StackPanel();
        var topRow = new StackPanel { Orientation = Orientation.Horizontal };

        // Small colored badge: orange for CONVERT, teal for TOOLS, red for ERROR
        var modePill = new Border
        {
            Background = !entry.IsSuccess
                ? new SolidColorBrush(Color.FromRgb(74, 30, 42))
                : entry.Mode.Equals("Tools", StringComparison.OrdinalIgnoreCase)
                    ? new SolidColorBrush(Color.FromRgb(22, 46, 56))
                    : new SolidColorBrush(Color.FromRgb(56, 38, 22)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 7, 0),
            Child = new TextBlock
            {
                Text = entry.IsSuccess ? entry.Mode.ToUpperInvariant() : "ERROR",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                Foreground = !entry.IsSuccess
                    ? new SolidColorBrush(Color.FromRgb(255, 160, 176))
                    : entry.Mode.Equals("Tools", StringComparison.OrdinalIgnoreCase)
                        ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
                        : new SolidColorBrush(Color.FromRgb(255, 168, 88))
            }
        };
        topRow.Children.Add(modePill);

        topRow.Children.Add(new TextBlock
        {
            Text = entry.ActionLabel,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(232, 236, 242)),
            VerticalAlignment = VerticalAlignment.Center
        });

        topRow.Children.Add(new TextBlock
        {
            Text = $"  •  {entry.Timestamp:MMM d, HH:mm:ss}",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(125, 138, 160)),
            VerticalAlignment = VerticalAlignment.Center
        });

        info.Children.Add(topRow);

        info.Children.Add(new TextBlock
        {
            Text = entry.Summary,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(entry.IsSuccess
                ? Color.FromRgb(184, 194, 210)
                : Color.FromRgb(247, 150, 168)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0)
        });

        if (!string.IsNullOrWhiteSpace(entry.OutputPath))
        {
            info.Children.Add(new TextBlock
            {
                Text = exists ? entry.OutputPath : $"{entry.OutputPath} (moved/deleted)",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(106, 118, 140)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        toggleArea.Children.Add(info);
        headerRow.Children.Add(toggleArea);
        cardStack.Children.Add(headerRow);

        // Collapsible drawer holding the full selectable/copyable receipt or FFmpeg error output
        var detailsPanel = new Border
        {
            Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(12, 14, 20)),
            BorderBrush = new SolidColorBrush(entry.IsSuccess
                ? Color.FromRgb(36, 44, 60)
                : Color.FromRgb(92, 38, 52)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 9, 0, 0)
        };

        var detailsLayout = new StackPanel();
        var detailsBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        string copyDefaultLabel = entry.IsSuccess ? "Copy Details" : "Copy Error";
        var copyDetailsBtn = new Button
        {
            Content = copyDefaultLabel,
            Padding = new Thickness(9, 2, 9, 2),
            FontSize = 10.5,
            Background = entry.IsSuccess
                ? new SolidColorBrush(Color.FromRgb(26, 48, 56))
                : new SolidColorBrush(Color.FromRgb(64, 28, 38)),
            Foreground = entry.IsSuccess
                ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
                : new SolidColorBrush(Color.FromRgb(255, 168, 184)),
            BorderBrush = entry.IsSuccess
                ? new SolidColorBrush(Color.FromRgb(42, 86, 98))
                : new SolidColorBrush(Color.FromRgb(118, 48, 66))
        };
        copyDetailsBtn.Click += async (_, _) =>
        {
            try
            {
                Clipboard.SetText(fullDetailsText);
                copyDetailsBtn.Content = "Copied!";
                await Task.Delay(1500);
                copyDetailsBtn.Content = copyDefaultLabel;
            }
            catch { }
        };
        DockPanel.SetDock(copyDetailsBtn, Dock.Right);
        detailsBar.Children.Add(copyDetailsBtn);

        detailsBar.Children.Add(new TextBlock
        {
            Text = entry.IsSuccess ? "JOB DETAILS" : "ERROR DETAILS & DIAGNOSTICS",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(entry.IsSuccess
                ? Color.FromRgb(120, 134, 158)
                : Color.FromRgb(247, 150, 168)),
            VerticalAlignment = VerticalAlignment.Center
        });

        detailsLayout.Children.Add(detailsBar);

        // Read-only TextBox (instead of TextBlock) so users can highlight and copy individual lines with their mouse!
        var detailsBox = new TextBox
        {
            Text = fullDetailsText,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Foreground = new SolidColorBrush(entry.IsSuccess
                ? Color.FromRgb(208, 216, 228)
                : Color.FromRgb(252, 196, 206)),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        detailsLayout.Children.Add(detailsBox);
        detailsPanel.Child = detailsLayout;
        cardStack.Children.Add(detailsPanel);

        // Clicking anywhere on the card header toggles its details drawer open or shut
        toggleArea.MouseLeftButtonUp += (_, e) =>
        {
            bool nowExpanded = detailsPanel.Visibility != Visibility.Visible;
            detailsPanel.Visibility = nowExpanded ? Visibility.Visible : Visibility.Collapsed;
            chevronText.Text = nowExpanded ? "\u25BE" : "\u25B8";

            if (nowExpanded)
                _expandedHistoryIds.Add(entry.Id);
            else
                _expandedHistoryIds.Remove(entry.Id);

            e.Handled = true;
        };

        card.Child = cardStack;
        return card;
    }

    /// <summary>
    /// Adds a timestamped line to the top of the Session Activity Log (keeping the newest 60 lines).
    /// </summary>
    public void AppendLog(string message)
    {
        Dispatcher.Invoke(() =>
        {
            LogList.Items.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            while (LogList.Items.Count > 60)
                LogList.Items.RemoveAt(LogList.Items.Count - 1);
        });
    }

    /// <summary>
    /// Called ONLY by App.xaml.cs when the user clicks "Quit" — allows the window to actually close
    /// and cleans up timers, engine probes, and smooth-scroll controllers.
    /// </summary>
    public void ForceClose()
    {
        _allowRealClose = true;
        CancelMacroRecording();
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _telemetryTimer.Stop();
        foreach (var sc in _smoothScrollers) sc.Dispose();
        _smoothScrollers.Clear();
        Close();
    }

    // =========================================================================
    // TAB SWITCHING & LIVE SYSTEM TELEMETRY
    // =========================================================================
    private void SetActiveTab(ActiveTab tab)
    {
        if (tab != ActiveTab.Settings)
            CancelMacroRecording();

        HistoryView.Visibility = tab == ActiveTab.History ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = tab == ActiveTab.Settings ? Visibility.Visible : Visibility.Collapsed;
        SystemView.Visibility = tab == ActiveTab.System ? Visibility.Visible : Visibility.Collapsed;

        StyleTab(TabHistoryBtn, tab == ActiveTab.History);
        StyleTab(TabSettingsBtn, tab == ActiveTab.Settings);
        StyleTab(TabSystemBtn, tab == ActiveTab.System);

        // Attach smooth scrolling to the Activity Log once the System tab finishes rendering its first frame
        if (tab == ActiveTab.System && !_logScrollerAttached)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, AttachLogListSmoothScroll);
        }
    }

    /// <summary>Highlights the active tab button in solid Clementine orange.</summary>
    private static void StyleTab(Button btn, bool active)
    {
        btn.Background = active
            ? new SolidColorBrush(Color.FromRgb(255, 138, 43))
            : new SolidColorBrush(Color.FromRgb(28, 33, 44));
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(11, 13, 18))
            : new SolidColorBrush(Color.FromRgb(200, 208, 220));
        btn.BorderBrush = active
            ? new SolidColorBrush(Color.FromRgb(255, 138, 43))
            : new SolidColorBrush(Color.FromRgb(45, 52, 69));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void OnTabHistoryClick(object sender, RoutedEventArgs e) => SetActiveTab(ActiveTab.History);
    private void OnTabSettingsClick(object sender, RoutedEventArgs e) => SetActiveTab(ActiveTab.Settings);
    private void OnTabSystemClick(object sender, RoutedEventArgs e) => SetActiveTab(ActiveTab.System);

    /// <summary>Resets our CPU stopwatch baseline right when the window opens so the first reading isn't skewed.</summary>
    private void ResetCpuBaseline()
    {
        using var proc = Process.GetCurrentProcess();
        _lastCpuTime = proc.TotalProcessorTime;
        _lastSampleUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Reads Clementine's current RAM usage (Working Set &amp; Private RAM in MB) and calculates
    /// CPU % by comparing how much CPU time Clementine used since 1 second ago across all CPU cores.
    /// </summary>
    private void SampleTelemetry()
    {
        using var proc = Process.GetCurrentProcess();
        var now = DateTime.UtcNow;
        var cpuNow = proc.TotalProcessorTime;
        double elapsedMs = Math.Max(1.0, (now - _lastSampleUtc).TotalMilliseconds);
        double cpuDeltaMs = (cpuNow - _lastCpuTime).TotalMilliseconds;
        double cpuPct = Math.Max(0.0, (cpuDeltaMs / (elapsedMs * Environment.ProcessorCount)) * 100.0);

        _lastCpuTime = cpuNow;
        _lastSampleUtc = now;

        double workingMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        double privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);

        RamWorkingText.Text = $"{workingMb:F1} MB";
        RamPrivateText.Text = $"{privateMb:F1} MB";
        CpuText.Text = $"{cpuPct:F1}%";
    }

    /// <summary>
    /// Asks EngineLocator to check every bundled CLI tool (FFmpeg, ImageMagick, QPDF, etc.)
    /// and prints an aligned [OK] / [PATH] / [MISS] status table.
    /// </summary>
    private async Task RefreshEngineStatusAsync()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = new CancellationTokenSource();
        var ct = _probeCts.Token;

        EnginesStatusText.Text = "Probing bundled engines...";
        try
        {
            var probes = await EngineLocator.ProbeAllAsync(ct);
            if (ct.IsCancellationRequested) return;

            var sb = new StringBuilder();
            foreach (var p in probes)
            {
                string tag = p.IsAvailable ? (p.Source == "Bundled" ? "[OK]  " : "[PATH]") : "[MISS]";
                sb.AppendLine($"{tag} {p.Label,-12} {p.Version}");
            }
            EnginesStatusText.Text = sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException) { }
    }

    // =========================================================================
    // BUTTON & SETTING EVENT HANDLERS
    // =========================================================================

    private async void OnCopyDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        CopyDiagBtn.IsEnabled = false;
        CopyDiagBtn.Content = "Building...";
        try
        {
            var report = await DiagnosticsService.BuildReportAsync(_settings, CancellationToken.None);
            Clipboard.SetText(report);
            CopyDiagBtn.Content = "Copied!";
            AppendLog("Copied full diagnostics report to clipboard.");
            await Task.Delay(1500);
        }
        catch (Exception ex)
        {
            AppendLog($"Diagnostics copy failed: {ex.Message}");
        }
        finally
        {
            CopyDiagBtn.Content = "Copy Diagnostics";
            CopyDiagBtn.IsEnabled = true;
        }
    }

    private void OnOpenLogFileClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(DiagnosticsService.LogFilePath))
            DiagnosticsService.LogInfo("Log file opened by user.");
        JobHistoryStore.OpenTarget(DiagnosticsService.LogFilePath);
    }

    private void OnOpenLicensesClick(object sender, RoutedEventArgs e)
    {
        string noticePath = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.txt");
        if (File.Exists(noticePath))
            JobHistoryStore.OpenTarget(noticePath);
        else
            MessageBox.Show("THIRD_PARTY_NOTICES.txt was not found in the application directory.", "Licenses", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (ProfileCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<PerformanceProfile>(tag, out var profile))
        {
            ProfileChanged?.Invoke(profile);
        }
    }

    private void OnHotkeySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (HotkeyCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<DragHotkeyScheme>(tag, out var scheme))
        {
            CancelMacroRecording();
            _settings.HotkeyScheme = scheme;
            SettingsChanged?.Invoke();
        }
    }

    private void OnOutputModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool custom = OutputCustomDirRadio.IsChecked == true;
        // If switching to Custom Folder for the first time, prompt them to pick a folder right away
        if (custom && string.IsNullOrWhiteSpace(_settings.CustomOutputFolder))
        {
            if (!PromptForCustomFolder())
            {
                SyncControls(_settings, AppSettings.IsStartWithWindowsEnabled());
                return;
            }
        }
        _settings.UseCustomOutputFolder = custom;
        SettingsChanged?.Invoke();
    }

    private void OnBrowseOutputFolderClick(object sender, RoutedEventArgs e)
    {
        if (PromptForCustomFolder())
        {
            _settings.UseCustomOutputFolder = true;
            SettingsChanged?.Invoke();
        }
    }

    /// <summary>Opens the standard Windows folder picker so the user can choose a custom export directory.</summary>
    private bool PromptForCustomFolder()
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select default output folder for Clementine exports",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (Directory.Exists(_settings.CustomOutputFolder))
            dlg.InitialDirectory = _settings.CustomOutputFolder;

        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _settings.CustomOutputFolder = dlg.SelectedPath;
            return true;
        }
        return false;
    }

    private void OnOpenCustomFolderClick(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_settings.CustomOutputFolder))
            JobHistoryStore.OpenTarget(_settings.CustomOutputFolder);
    }

    private void OnSettingsToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _settings.UseBatchSubfolders = BatchFoldersCheck.IsChecked == true;
        _settings.ShowDropNotifications = ShowToastCheck.IsChecked == true;
        _settings.AutoDismissToast = AutoDismissCheck.IsChecked == true;
        AutoDismissCheck.IsEnabled = _settings.ShowDropNotifications;
        SettingsChanged?.Invoke();
    }

    private void OnStartupCheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        StartupToggled?.Invoke(StartupCheck.IsChecked == true);
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        _expandedHistoryIds.Clear();
        ClearHistoryRequested?.Invoke();
    }

    private void OnRefreshEnginesClick(object sender, RoutedEventArgs e) => _ = RefreshEngineStatusAsync();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", AppContext.BaseDirectory) { UseShellExecute = true });
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", DiagnosticsService.DataDirectory) { UseShellExecute = true });
    }

    private void OnHideClick(object sender, RoutedEventArgs e) => Hide();

    private void OnQuitClick(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();

    /// <summary>
    /// Intercepts the top-right "X" button: instead of closing Clementine completely,
    /// cancels the close event and hides the window quietly to the System Tray!
    /// </summary>
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            CancelMacroRecording();
            e.Cancel = true;
            Hide();
        }
    }
}