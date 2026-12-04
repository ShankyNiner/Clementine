// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// AudioEditorWindow.xaml.cs orchestrates edits inside Audio Studio and ensures the
// editor allows you to work on any audio file with clear visual feedback.
//
// It converts your input audio file into a temporary WAV file while you work on it,
// allowing for:
//
//   1. Universal Playback:
//		  Windows' built-in MediaPlayer understands WAV every time, even if your
//		  original file is FLAC, OGG, Opus, or AIFF!
//   2. Instant Visual Waveform:
//		  Reading the uncompressed WAV lets us draw 520 crisp sound-volume bars
//		  so you can literally SEE where each word starts and stops.
//   3. Live Preview Ducking:
//		  While you play back your edit, our 30ms timer checks if the playhead
//		  just crossed a Bleep or Mute box and instantly mutes the preview volume
//		  so you can verify your timing before exporting.
//
// Note: We never touch your original audio file—when you close the window,
// the temporary preview WAV is deleted cleanly, and FFmpeg exports fresh clips!
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Clementine;

public partial class AudioEditorWindow : Window
{
    /// <summary>Tracks what the user is currently dragging on the waveform canvas.</summary>
    private enum WaveDragMode { None, Playhead, InHandle, OutHandle, PaintCensor }

    private const double WavePadX = 14; // Left/right breathing room so the teal [ ] brackets aren't clipped

    private readonly string _audioPath;
    private readonly AppSettings _settings;
    private readonly string _tempWavPath;             // Temporary mono WAV used for smooth playback & waveform peaks
    private readonly CancellationTokenSource _cts = new();
    private readonly MediaPlayer _player = new();     // Invisible audio-only player built into WPF
    private readonly DispatcherTimer _playbackTimer;  // Ticks ~33x per second (30ms) to animate the playhead smoothly

    private AudioEditTab _activeTab;
    private AudioCensorKind _selectedCensorKind = AudioCensorKind.Bleep; // Default brush: 1000 Hz TV-style Bleep
    private AudioEncoderId _selectedAudioEncoder = AudioEncoderId.Auto;
    private AudioWaveformData? _waveform;

    private double _durationSec;
    private double _inSec;
    private double _outSec;
    private double _playheadSec;
    private bool _isPlaying;
    private bool _updatingExportCombo;

    private readonly List<double> _splitPoints = new();               // Orange dashed split cuts (in seconds)
    private List<AudioCensorSpan> _censors = new();                   // Orange BLEEP & purple MUTE spans
    private readonly Stack<List<AudioCensorSpan>> _undoStack = new(); // Ctrl+Z history for censor spans

    // Live mouse-drag state on the waveform
    private WaveDragMode _dragMode = WaveDragMode.None;
    private double _paintStartSec;
    private double _paintEndSec;
    private Point _mouseDownPt;

    private AudioEditorWindow(string audioPath, AudioEditTab initialTab, AppSettings settings)
    {
        InitializeComponent();
        _audioPath = audioPath;
        _settings = settings;
        _activeTab = initialTab;
        _tempWavPath = Path.Combine(Path.GetTempPath(), $"clementine_audprev_{Guid.NewGuid():N}.wav");

        Title = $"Clementine — Audio Studio ({Path.GetFileName(audioPath)})";

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _playbackTimer.Tick += OnPlaybackTick;

        _player.MediaEnded += (_, _) =>
        {
            PausePlayback();
            SeekTo(_inSec);
        };

        PopulateAudioExportPresets();
        SetActiveTab(initialTab);
        UpdateCensorKindButtons();
        UpdateExportHint();

        Loaded += async (_, _) => await InitializeAudioAsync();
        Closed += (_, _) => Cleanup();
    }

    /// <summary>
    /// Opens Audio Studio as a modal window and returns the completed AudioEditSpec recipe
    /// when the user clicks "Export Audio" (or null if they clicked Cancel).
    /// </summary>
    public static AudioEditSpec? ShowEditor(string audioPath, AudioEditTab initialTab, AppSettings settings)
    {
        var win = new AudioEditorWindow(audioPath, initialTab, settings);
        if (win.ShowDialog() == true)
        {
            var segments = win.BuildSegments();
            if (segments.Count == 0) return null;

            bool hasCensors = win._censors.Count > 0;
            string suffix = segments.Count > 1
                ? "_split"
                : hasCensors ? "_bleeped" : "_trimmed";

            return new AudioEditSpec(
                Segments: segments,
                Censors: win._censors.ToList(),
                BleepFrequencyHz: 1000.0,
                FastStreamCopy: win._selectedAudioEncoder == AudioEncoderId.Auto && !hasCensors,
                OutputSuffix: suffix,
                AudioEncoder: win._selectedAudioEncoder);
        }
        return null;
    }

    // =========================================================================
    // AUDIO EXPORT FORMAT SELECTOR
    // =========================================================================
    private void PopulateAudioExportPresets()
    {
        _updatingExportCombo = true;
        AudioExportCombo.Items.Clear();
        foreach (var preset in MediaExportPresets.AudioPresets)
        {
            AudioExportCombo.Items.Add(new ComboBoxItem
            {
                Content = preset.AudioStudioLabel,
                Tag = preset.Id
            });
        }
        AudioExportCombo.SelectedIndex = 0;
        _selectedAudioEncoder = AudioEncoderId.Auto;
        _updatingExportCombo = false;
    }

    private void OnAudioExportChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingExportCombo) return;
        if (AudioExportCombo.SelectedItem is ComboBoxItem item && item.Tag is AudioEncoderId id)
        {
            _selectedAudioEncoder = id;
            UpdateExportHint();
        }
    }

    /// <summary>
    /// Updates the small bottom hint explaining whether Audio Studio can do an instant Fast Copy
    /// or needs to re-encode (required whenever Bleep/Mute censors are painted or a new format is chosen).
    /// </summary>
    private void UpdateExportHint()
    {
        bool hasCensors = _censors.Count > 0;
        string srcExt = Path.GetExtension(_audioPath).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(srcExt)) srcExt = "MP3";

        if (_selectedAudioEncoder == AudioEncoderId.Auto)
        {
            if (hasCensors)
            {
                ExportHintText.Text = $"Re-encoding to .{srcExt} to permanently bake in Bleep / Mute regions.";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(255, 168, 88));
            }
            else
            {
                ExportHintText.Text = $"Fast lossless stream copy (keeps original .{srcExt} encoding).";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171));
            }
        }
        else
        {
            var preset = MediaExportPresets.GetAudioPreset(_selectedAudioEncoder);
            ExportHintText.Text = $"Encoding output to .{preset.FileExtension.ToUpperInvariant()} ({preset.AudioStudioLabel}).";
            ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171));
        }
    }

    /// <summary>
    /// Asks AudioEditEngine to decode the audio into our temporary preview WAV and compute 520 volume peak bars.
    /// </summary>
    private async Task InitializeAudioAsync()
    {
        try
        {
            _waveform = await AudioEditProcessor.PreparePreviewWavAsync(_audioPath, _tempWavPath, bucketCount: 520, _settings, _cts.Token);
            if (_waveform == null || _waveform.DurationSeconds <= 0.05)
            {
                LoadingText.Text = "Could not decode audio file.";
                StatusBadge.Text = "Decode failed";
                return;
            }

            _durationSec = _waveform.DurationSeconds;
            _inSec = 0;
            _outSec = _durationSec;
            _playheadSec = 0;

            _player.Open(new Uri(_tempWavPath, UriKind.Absolute));
            _player.Volume = 1.0;

            LoadingText.Visibility = Visibility.Collapsed;
            WaveformCanvas.Visibility = Visibility.Visible;
            PlayPauseBtn.IsEnabled = true;
            ExportBtn.IsEnabled = true;
            StatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));

            UpdateSummaryAndWaveform();
        }
        catch (OperationCanceledException) { }
    }

    // =========================================================================
    // TABS & TOOL STYLING
    // =========================================================================
    private void SetActiveTab(AudioEditTab tab)
    {
        _activeTab = tab;
        bool isBleep = tab == AudioEditTab.Bleep;

        StyleTabButton(TabTrimBtn, !isBleep, isOrange: false);
        StyleTabButton(TabBleepBtn, isBleep, isOrange: true);

        BleepToolsBar.Visibility = isBleep ? Visibility.Visible : Visibility.Collapsed;
        ModeHintText.Text = isBleep
            ? "Drag across any word on the waveform to add a Bleep or Mute span. Click to scrub, right-click a span to remove."
            : "Drag [ ] handles to trim, click anywhere to scrub, or press S to place split cuts.";

        WaveformCanvas.Cursor = isBleep ? Cursors.Cross : Cursors.Hand;
        DrawWaveform();
    }

    private static void StyleTabButton(Button btn, bool active, bool isOrange)
    {
        var accent = isOrange ? Color.FromRgb(255, 138, 43) : Color.FromRgb(64, 196, 214);
        btn.Background = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(28, 33, 44));
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(11, 13, 18))
            : new SolidColorBrush(Color.FromRgb(200, 208, 220));
        btn.BorderBrush = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(45, 52, 69));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void UpdateCensorKindButtons()
    {
        bool bleep = _selectedCensorKind == AudioCensorKind.Bleep;
        StyleChoiceBtn(KindBleepBtn, bleep, Color.FromRgb(255, 138, 43));
        StyleChoiceBtn(KindMuteBtn, !bleep, Color.FromRgb(192, 132, 252));
    }

    private static void StyleChoiceBtn(Button btn, bool active, Color accent)
    {
        btn.Background = active
            ? new SolidColorBrush(Color.FromArgb(45, accent.R, accent.G, accent.B))
            : new SolidColorBrush(Color.FromRgb(28, 33, 44));
        btn.Foreground = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(205, 212, 224));
        btn.BorderBrush = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(45, 52, 69));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void OnTabTrimClick(object sender, RoutedEventArgs e) => SetActiveTab(AudioEditTab.TrimSplit);
    private void OnTabBleepClick(object sender, RoutedEventArgs e) => SetActiveTab(AudioEditTab.Bleep);

    private void OnSelectBleepKindClick(object sender, RoutedEventArgs e)
    {
        _selectedCensorKind = AudioCensorKind.Bleep;
        UpdateCensorKindButtons();
    }

    private void OnSelectMuteKindClick(object sender, RoutedEventArgs e)
    {
        _selectedCensorKind = AudioCensorKind.Mute;
        UpdateCensorKindButtons();
    }

    // =========================================================================
    // PLAYBACK, MARKERS & UNDO
    // =========================================================================
    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_durationSec <= 0) return;
        if (_isPlaying) PausePlayback();
        else StartPlayback();
    }

    private void StartPlayback()
    {
        if (_playheadSec < _inSec || _playheadSec >= _outSec - 0.04)
            SeekTo(_inSec);

        _player.Play();
        _isPlaying = true;
        PlayPauseBtn.Content = "\u23F8 Pause";
        _playbackTimer.Start();
    }

    private void PausePlayback()
    {
        _playbackTimer.Stop();
        _player.Pause();
        _isPlaying = false;
        PlayPauseBtn.Content = "\u25B6 Play";
    }

    /// <summary>
    /// Runs every 30ms during playback: moves the white playhead needle, auto-mutes live audio
    /// whenever the playhead passes over a Bleep/Mute box, and stops cleanly at your Out handle.
    /// </summary>
    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (!_isPlaying) return;
        _playheadSec = _player.Position.TotalSeconds;

        bool inCensor = _censors.Any(c => _playheadSec >= c.StartSeconds && _playheadSec <= c.EndSeconds);
        _player.Volume = inCensor ? 0.0 : 1.0;

        if (_playheadSec >= _outSec)
        {
            PausePlayback();
            SeekTo(_outSec);
            return;
        }

        UpdateTimecodeAndWaveform();
    }

    private void SeekTo(double seconds)
    {
        _playheadSec = Math.Clamp(seconds, 0, Math.Max(0, _durationSec));
        _player.Position = TimeSpan.FromSeconds(_playheadSec);
        UpdateTimecodeAndWaveform();
    }

    private void OnStepBackClick(object sender, RoutedEventArgs e) => SeekTo(_playheadSec - 1.0);
    private void OnStepForwardClick(object sender, RoutedEventArgs e) => SeekTo(_playheadSec + 1.0);

    private void OnSetInClick(object sender, RoutedEventArgs e)
    {
        if (_durationSec <= 0) return;
        _inSec = Math.Clamp(_playheadSec, 0, Math.Max(0, _outSec - 0.1));
        PruneSplits();
        UpdateSummaryAndWaveform();
    }

    private void OnSetOutClick(object sender, RoutedEventArgs e)
    {
        if (_durationSec <= 0) return;
        _outSec = Math.Clamp(_playheadSec, Math.Min(_durationSec, _inSec + 0.1), _durationSec);
        PruneSplits();
        UpdateSummaryAndWaveform();
    }

    private void OnAddSplitClick(object sender, RoutedEventArgs e)
    {
        if (_playheadSec <= _inSec + 0.15 || _playheadSec >= _outSec - 0.15) return;
        if (_splitPoints.Any(s => Math.Abs(s - _playheadSec) < 0.15)) return;
        _splitPoints.Add(_playheadSec);
        _splitPoints.Sort();
        UpdateSummaryAndWaveform();
    }

    private void OnClearSplitsClick(object sender, RoutedEventArgs e)
    {
        _splitPoints.Clear();
        UpdateSummaryAndWaveform();
    }

    private void OnClearCensorsClick(object sender, RoutedEventArgs e)
    {
        if (_censors.Count == 0) return;
        PushUndo();
        _censors.Clear();
        UpdateSummaryAndWaveform();
    }

    private void PushUndo()
    {
        _undoStack.Push(_censors.ToList());
        UndoBtn.IsEnabled = true;
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0) return;
        _censors = _undoStack.Pop();
        UndoBtn.IsEnabled = _undoStack.Count > 0;
        UpdateSummaryAndWaveform();
    }

    /// <summary>Removes any split cuts that ended up outside the [In .. Out] range after tightening handles.</summary>
    private void PruneSplits()
    {
        _splitPoints.RemoveAll(s => s <= _inSec + 0.15 || s >= _outSec - 0.15);
    }

    /// <summary>Slices the trimmed [In .. Out] audio at every orange split marker into separate AudioSegments.</summary>
    private List<AudioSegment> BuildSegments()
    {
        var result = new List<AudioSegment>();
        if (_outSec - _inSec < 0.05) return result;

        var cuts = _splitPoints
            .Where(s => s > _inSec + 0.1 && s < _outSec - 0.1)
            .OrderBy(s => s)
            .ToList();

        double cursor = _inSec;
        foreach (var cut in cuts)
        {
            if (cut - cursor >= 0.05)
                result.Add(new AudioSegment(cursor, cut));
            cursor = cut;
        }
        if (_outSec - cursor >= 0.05)
            result.Add(new AudioSegment(cursor, _outSec));

        return result;
    }

    // =========================================================================
    // WAVEFORM INTERACTION & RENDERING
    // =========================================================================
    private double TimeToX(double sec)
    {
        double w = WaveformCanvas.ActualWidth;
        double trackW = Math.Max(1, w - WavePadX * 2);
        double frac = _durationSec > 0 ? Math.Clamp(sec / _durationSec, 0, 1) : 0;
        return WavePadX + frac * trackW;
    }

    private double XToTime(double x)
    {
        double w = WaveformCanvas.ActualWidth;
        double trackW = Math.Max(1, w - WavePadX * 2);
        double frac = Math.Clamp((x - WavePadX) / trackW, 0, 1);
        return frac * _durationSec;
    }

    private void OnWaveformSizeChanged(object sender, SizeChangedEventArgs e) => DrawWaveform();

    private void OnWaveformMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_durationSec <= 0) return;
        _mouseDownPt = e.GetPosition(WaveformCanvas);
        double x = _mouseDownPt.X;

        // First check if the user grabbed one of the two teal [ ] trim brackets
        if (Math.Abs(x - TimeToX(_inSec)) <= 10)
        {
            _dragMode = WaveDragMode.InHandle;
        }
        else if (Math.Abs(x - TimeToX(_outSec)) <= 10)
        {
            _dragMode = WaveDragMode.OutHandle;
        }
        else if (_activeTab == AudioEditTab.Bleep)
        {
            // In Bleep/Mute tab, dragging paints a new censor region (a quick click still seeks the playhead!)
            _dragMode = WaveDragMode.PaintCensor;
            _paintStartSec = XToTime(x);
            _paintEndSec = _paintStartSec;
        }
        else
        {
            _dragMode = WaveDragMode.Playhead;
            if (_isPlaying) PausePlayback();
            SeekTo(XToTime(x));
        }

        WaveformCanvas.CaptureMouse();
    }

    /// <summary>Right-clicking over a Bleep/Mute box removes that box; otherwise right-clicking near a Split cut removes the cut.</summary>
    private void OnWaveformRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_durationSec <= 0) return;
        double x = e.GetPosition(WaveformCanvas).X;
        double t = XToTime(x);

        int censorIdx = _censors.FindIndex(c => t >= c.StartSeconds && t <= c.EndSeconds);
        if (censorIdx >= 0)
        {
            PushUndo();
            _censors.RemoveAt(censorIdx);
            UpdateSummaryAndWaveform();
            return;
        }

        int bestSplit = -1;
        double bestDist = 14;
        for (int i = 0; i < _splitPoints.Count; i++)
        {
            double dist = Math.Abs(x - TimeToX(_splitPoints[i]));
            if (dist < bestDist)
            {
                bestDist = dist;
                bestSplit = i;
            }
        }
        if (bestSplit >= 0)
        {
            _splitPoints.RemoveAt(bestSplit);
            UpdateSummaryAndWaveform();
        }
    }

    private void OnWaveformMouseMove(object sender, MouseEventArgs e)
    {
        if (_durationSec <= 0) return;
        double x = e.GetPosition(WaveformCanvas).X;

        if (_dragMode == WaveDragMode.None)
        {
            bool nearHandle = Math.Abs(x - TimeToX(_inSec)) <= 10 || Math.Abs(x - TimeToX(_outSec)) <= 10;
            WaveformCanvas.Cursor = nearHandle
                ? Cursors.SizeWE
                : (_activeTab == AudioEditTab.Bleep ? Cursors.Cross : Cursors.Hand);
            return;
        }

        double t = XToTime(x);

        if (_dragMode == WaveDragMode.InHandle)
        {
            _inSec = Math.Clamp(t, 0, Math.Max(0, _outSec - 0.1));
            PruneSplits();
            SeekTo(_inSec);
            UpdateSummaryAndWaveform();
        }
        else if (_dragMode == WaveDragMode.OutHandle)
        {
            _outSec = Math.Clamp(t, Math.Min(_durationSec, _inSec + 0.1), _durationSec);
            PruneSplits();
            SeekTo(_outSec);
            UpdateSummaryAndWaveform();
        }
        else if (_dragMode == WaveDragMode.Playhead)
        {
            SeekTo(t);
        }
        else if (_dragMode == WaveDragMode.PaintCensor)
        {
            _paintEndSec = t;
            DrawWaveform();
        }
    }

    private void OnWaveformMouseUp(object sender, MouseButtonEventArgs e)
    {
        var mode = _dragMode;
        _dragMode = WaveDragMode.None;
        if (WaveformCanvas.IsMouseCaptured) WaveformCanvas.ReleaseMouseCapture();

        if (mode == WaveDragMode.PaintCensor)
        {
            double dx = Math.Abs(e.GetPosition(WaveformCanvas).X - _mouseDownPt.X);
            double s = Math.Min(_paintStartSec, _paintEndSec);
            double end = Math.Max(_paintStartSec, _paintEndSec);

            // Tiny click (< 5px or < 0.04s) -> treat as a normal scrub seek instead of creating an invisible censor!
            if (dx < 5 || end - s < 0.04)
            {
                SeekTo(_paintStartSec);
            }
            else
            {
                PushUndo();
                _censors.Add(new AudioCensorSpan(s, end, _selectedCensorKind));
                _censors = _censors.OrderBy(c => c.StartSeconds).ToList();
                UpdateSummaryAndWaveform();
            }
        }
    }

    private void OnWaveformLostCapture(object sender, MouseEventArgs e)
    {
        _dragMode = WaveDragMode.None;
        DrawWaveform();
    }

    private void UpdateTimecodeAndWaveform()
    {
        TimecodeText.Text = $"{AudioEditProcessor.FormatTime(_playheadSec)} / {AudioEditProcessor.FormatTime(_durationSec)}";
        DrawWaveform();
    }

    private void UpdateSummaryAndWaveform()
    {
        var segs = BuildSegments();
        ClearSplitsBtn.IsEnabled = _splitPoints.Count > 0;
        ClearCensorsBtn.IsEnabled = _censors.Count > 0;

        double kept = Math.Max(0, _outSec - _inSec);
        string censorInfo = _censors.Count > 0 ? $"   |   {_censors.Count} censor region(s)" : "";
        InOutReadout.Text = $"In: {AudioEditProcessor.FormatTime(_inSec)}   Out: {AudioEditProcessor.FormatTime(_outSec)}   (Selection: {AudioEditProcessor.FormatTime(kept)}){censorInfo}";

        bool hasCensors = _censors.Count > 0;
        StatusBadge.Text = segs.Count > 1
            ? $"{segs.Count} split clip(s) ready"
            : hasCensors ? $"{_censors.Count} censor(s) ready" : "Ready";
        ExportBtn.Content = segs.Count > 1 ? $"Export {segs.Count} Clips" : "Export Audio";

        UpdateExportHint();
        UpdateTimecodeAndWaveform();
    }

    /// <summary>
    /// Paints the entire waveform display from back to front:
    ///   1. Center horizon line + 520 vertical amplitude bars (bright teal inside trim, dimmed outside).
    ///   2. Semi-transparent dark curtains over the trimmed-out left &amp; right tails.
    ///   3. Committed &amp; in-progress BLEEP (orange) / MUTE (purple) censor rectangles.
    ///   4. Dashed orange Split cut lines, teal In/Out brackets, and the white playhead needle!
    /// </summary>
    private void DrawWaveform()
    {
        WaveformCanvas.Children.Clear();
        double w = WaveformCanvas.ActualWidth;
        double h = WaveformCanvas.ActualHeight;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 40 || h <= 30 || _waveform == null) return;

        double trackW = w - WavePadX * 2;
        double midY = h / 2.0;
        double maxBarHalfH = Math.Max(12, (h - 32) / 2.0);

        double inX = TimeToX(_inSec);
        double outX = TimeToX(_outSec);
        double playX = TimeToX(_playheadSec);

        // Subtle horizontal centerline representing total silence (0 amplitude)
        WaveformCanvas.Children.Add(new Line
        {
            X1 = WavePadX, X2 = w - WavePadX,
            Y1 = midY, Y2 = midY,
            Stroke = new SolidColorBrush(Color.FromArgb(65, 90, 102, 128)),
            StrokeThickness = 1
        });

        // Draw each vertical volume peak bar symmetrically above and below midY
        var peaks = _waveform.Peaks;
        double barStep = trackW / peaks.Length;
        double barWidth = Math.Max(1.2, barStep - 0.7);
        var activeBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214));
        var dimBrush = new SolidColorBrush(Color.FromRgb(52, 60, 78));

        for (int i = 0; i < peaks.Length; i++)
        {
            double bx = WavePadX + i * barStep;
            bool inside = bx >= inX && bx <= outX;
            double halfH = Math.Max(1.5, peaks[i] * maxBarHalfH);

            var bar = new Rectangle
            {
                Width = barWidth,
                Height = halfH * 2,
                Fill = inside ? activeBrush : dimBrush
            };
            Canvas.SetLeft(bar, bx);
            Canvas.SetTop(bar, midY - halfH);
            WaveformCanvas.Children.Add(bar);
        }

        // Darken the trimmed-off regions outside [In .. Out]
        var outMask = new SolidColorBrush(Color.FromArgb(110, 10, 12, 18));
        if (inX > WavePadX)
        {
            var leftDim = new Rectangle { Width = inX - WavePadX, Height = h, Fill = outMask };
            Canvas.SetLeft(leftDim, WavePadX);
            WaveformCanvas.Children.Add(leftDim);
        }
        if (outX < w - WavePadX)
        {
            var rightDim = new Rectangle { Width = (w - WavePadX) - outX, Height = h, Fill = outMask };
            Canvas.SetLeft(rightDim, outX);
            WaveformCanvas.Children.Add(rightDim);
        }

        // Committed Bleep / Mute spans
        foreach (var span in _censors)
            DrawCensorSpan(span.StartSeconds, span.EndSeconds, span.Kind, h, isPreview: false);

        // Live dashed preview box while currently painting a new Bleep / Mute span
        if (_dragMode == WaveDragMode.PaintCensor)
        {
            double ps = Math.Min(_paintStartSec, _paintEndSec);
            double pe = Math.Max(_paintStartSec, _paintEndSec);
            if (pe - ps >= 0.02)
                DrawCensorSpan(ps, pe, _selectedCensorKind, h, isPreview: true);
        }

        // Orange dashed split markers
        foreach (var cut in _splitPoints)
        {
            double cx = TimeToX(cut);
            WaveformCanvas.Children.Add(new Line
            {
                X1 = cx, X2 = cx,
                Y1 = 8, Y2 = h - 8,
                Stroke = new SolidColorBrush(Color.FromRgb(255, 138, 43)),
                StrokeThickness = 2.5,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            });
        }

        // Top & bottom teal selection rails + left/right draggable handles
        var cyanBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214));
        WaveformCanvas.Children.Add(new Line { X1 = inX, X2 = outX, Y1 = 2, Y2 = 2, Stroke = cyanBrush, StrokeThickness = 1.5 });
        WaveformCanvas.Children.Add(new Line { X1 = inX, X2 = outX, Y1 = h - 2, Y2 = h - 2, Stroke = cyanBrush, StrokeThickness = 1.5 });

        DrawRangeHandle(inX, h, isStart: true);
        DrawRangeHandle(outX, h, isStart: false);

        // White vertical playhead line + top triangle pointer
        WaveformCanvas.Children.Add(new Line
        {
            X1 = playX, X2 = playX,
            Y1 = 4, Y2 = h - 4,
            Stroke = Brushes.White,
            StrokeThickness = 2
        });
        WaveformCanvas.Children.Add(new Polygon
        {
            Points = [new Point(playX - 5, 2), new Point(playX + 5, 2), new Point(playX, 10)],
            Fill = Brushes.White
        });
    }

    /// <summary>Draws one shaded censor box (orange for BLEEP, purple for MUTE) with a small label pill if wide enough.</summary>
    private void DrawCensorSpan(double startSec, double endSec, AudioCensorKind kind, double h, bool isPreview)
    {
        double x0 = TimeToX(startSec);
        double x1 = TimeToX(endSec);
        double sw = Math.Max(3, x1 - x0);

        var accent = kind == AudioCensorKind.Bleep
            ? Color.FromRgb(255, 138, 43)
            : Color.FromRgb(192, 132, 252);

        var rect = new Rectangle
        {
            Width = sw,
            Height = h - 12,
            Fill = new SolidColorBrush(Color.FromArgb(isPreview ? (byte)95 : (byte)75, accent.R, accent.G, accent.B)),
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = isPreview ? 2 : 1.5,
            StrokeDashArray = isPreview ? new DoubleCollection { 4, 3 } : null
        };
        Canvas.SetLeft(rect, x0);
        Canvas.SetTop(rect, 6);
        WaveformCanvas.Children.Add(rect);

        if (sw >= 34)
        {
            var tag = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 15, 17, 22)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Child = new TextBlock
                {
                    Text = kind == AudioCensorKind.Bleep ? "BLEEP" : "MUTE",
                    Foreground = new SolidColorBrush(accent),
                    FontFamily = new FontFamily("Consolas"),
                    FontWeight = FontWeights.Bold,
                    FontSize = 9.5
                }
            };
            Canvas.SetLeft(tag, x0 + 4);
            Canvas.SetTop(tag, 10);
            WaveformCanvas.Children.Add(tag);
        }
    }

    private void DrawRangeHandle(double x, double h, bool isStart)
    {
        var handle = new Border
        {
            Width = 9,
            Height = h,
            Background = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
            CornerRadius = isStart ? new CornerRadius(4, 0, 0, 4) : new CornerRadius(0, 4, 4, 0)
        };
        Canvas.SetLeft(handle, isStart ? x - 9 : x);
        Canvas.SetTop(handle, 0);
        WaveformCanvas.Children.Add(handle);
    }

    // =========================================================================
    // KEYBOARD SHORTCUTS & CLEANUP
    // =========================================================================
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z) { OnUndoClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.Space) { OnPlayPauseClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.I) { OnSetInClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.O) { OnSetOutClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.S) { OnAddSplitClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.Left) { SeekTo(_playheadSec - 0.5); e.Handled = true; }
        else if (e.Key == Key.Right) { SeekTo(_playheadSec + 0.5); e.Handled = true; }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        DialogResult = false;
        Close();
    }

    /// <summary>Stops playback, releases the preview WAV handle, and deletes the temp WAV file from %TEMP%.</summary>
    private void Cleanup()
    {
        _playbackTimer.Stop();
        _cts.Cancel();
        _cts.Dispose();
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch { }
        try { if (File.Exists(_tempWavPath)) File.Delete(_tempWavPath); } catch { }
    }
}