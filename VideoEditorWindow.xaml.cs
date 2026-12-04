// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// VideoEditorWindow.xaml.cs is the UX handler and main orchestrator for Video Studio.
//
// To keep things lightweight, it doesn't handle any of the edits itself. Instead,
// it lets you visually:
//
//   - Play   - Scrub   - Trim   - Add orange split cuts - Rotate 90°
//   - Crop the video frame   - Pick export-type & encoding formats
//
// Then, when you click "Export Video", it hands a clean VideoEditSpec recipe of all
// your changes back to ConversionService & VideoEditEngine to render and export.
//
// COMPATIBILITY METHODS INSIDE THIS FILE:
//
//   1. Automatic Phone Rotation Fix:
//		  Vertical smartphone videos are often stored sideways with a hidden rotation
//		  tag. WPF's MediaElement ignores that tag, so we read it with FFmpeg first
//		  and rotate the preview upright automatically.
//   2. Fallback Frame Scrubbing:
//		  If Windows' MediaElement fails on a rare codec (like VP9/AV1 in MKV),
//		  we seamlessly switch to grabbing live preview frames from FFmpeg every
//		  90ms as you scrub the timeline.
//   3. Smart Format Compatibility:
//		  Changing the Video file-type/codec preset automatically filters the
//		  Audio dropdown so you can never pick an impossible container/audio pair.
// =============================================================================

using System;
using System.Collections.Generic;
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

public partial class VideoEditorWindow : Window
{
    /// <summary>Tracks which piece of the timeline bar the user is currently dragging.</summary>
    private enum TimelineDragTarget { None, Playhead, InHandle, OutHandle }

    /// <summary>Tracks which corner, edge, or interior of the video crop box the user grabbed.</summary>
    private enum CropDragHandle { None, Move, New, N, S, E, W, NW, NE, SW, SE }

    private const double TimelinePadX = 12; // Left & right margin inside TimelineCanvas so handles aren't clipped

    private readonly string _videoPath;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _playbackTimer;         // Ticks 25x per second (40ms) to move the white playhead smoothly
    private readonly DispatcherTimer _fallbackScrubDebounce; // Waits 90ms after scrubbing before asking FFmpeg for a still frame

    private VideoEditTab _activeTab;
    private double _durationSec;

    // Video dimensions & rotation tracking
    private int _baseDisplayWidth = 1280;   // Upright video width before any manual Rotate clicks
    private int _baseDisplayHeight = 720;   // Upright video height before any manual Rotate clicks
    private bool _hasProbedDimensions;      // True if FFmpeg successfully probed the real width & height
    private int _srcWidth = 1280;           // Effective display width AFTER manual user rotation
    private int _srcHeight = 720;           // Effective display height AFTER manual user rotation
    private int _probedRotationCw;          // Hidden rotation tag baked into phone videos (0, 90, 180, or 270)
    private int _userRotationCw;            // Extra rotation added by the user clicking Rotate L / Rotate R
    private string _sourceAudioCodec = string.Empty; // Detected audio codec (used to warn about PCM-in-MP4)

    // Timeline selection & orange split cut timestamps (all in seconds)
    private double _inSec;
    private double _outSec;
    private double _playheadSec;
    private readonly List<double> _splitPoints = new();

    private bool _isPlaying;
    private bool _useFallbackFrames;    // True when MediaElement couldn't decode the video and FFmpeg took over
    private bool _updatingExportCombos; // Prevents dropdown refresh code from triggering recursive events
    private CancellationTokenSource? _frameGrabCts; // Cancels an older FFmpeg frame grab if the user scrubs again

    private VideoExportPresetId _selectedVideoPreset = VideoExportPresetId.FastCopy;
    private AudioEncoderId _selectedAudioEncoder = AudioEncoderId.Auto;

    // Timeline drag state
    private TimelineDragTarget _timelineDrag = TimelineDragTarget.None;

    // Crop state (stored in 0.0..1.0 normalized percentages so resizing the window never shifts the box!)
    private Rect _cropNorm = new(0, 0, 1, 1);
    private double? _lockedAspect;
    private bool _isCropping;
    private CropDragHandle _cropHandle = CropDragHandle.None;
    private Point _cropDragStartNorm;
    private Rect _cropAtDragStart;

    private VideoEditorWindow(string videoPath, VideoEditTab initialTab, AppSettings settings)
    {
        InitializeComponent();
        _videoPath = videoPath;
        _settings = settings;
        _activeTab = initialTab;

        Title = $"Clementine — Video Studio ({Path.GetFileName(videoPath)})";

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _playbackTimer.Tick += OnPlaybackTick;

        _fallbackScrubDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _fallbackScrubDebounce.Tick += async (_, _) =>
        {
            _fallbackScrubDebounce.Stop();
            await GrabFallbackFrameAsync(_playheadSec);
        };

        PopulateVideoPresets();
        PopulateCompatibleAudioEncoders(preserveSelection: false);
        SetActiveTab(initialTab);

        Loaded += async (_, _) => await InitializeVideoAsync();
        Closed += (_, _) => Cleanup();
    }

    /// <summary>
    /// Opens Video Studio as a modal window and returns the complete VideoEditSpec recipe
    /// when the user clicks "Export Video" (or null if they clicked Cancel).
    /// </summary>
    public static VideoEditSpec? ShowEditor(string videoPath, VideoEditTab initialTab, AppSettings settings)
    {
        var win = new VideoEditorWindow(videoPath, initialTab, settings);
        if (win.ShowDialog() == true)
        {
            var segments = win.BuildSegments();
            if (segments.Count == 0) return null;

            bool hasCrop = win.HasActiveCrop();
            bool hasRotation = win.HasUserRotation();
            string suffix = segments.Count > 1
                ? "_split"
                : hasCrop ? "_cropped"
                : hasRotation ? "_rotated"
                : "_trimmed";

            return new VideoEditSpec(
                Segments: segments,
                NormalizedCrop: win._cropNorm,
                HasCrop: hasCrop,
                FastStreamCopy: win._selectedVideoPreset == VideoExportPresetId.FastCopy && !hasCrop && !hasRotation,
                SourceWidth: win._srcWidth,
                SourceHeight: win._srcHeight,
                OutputSuffix: suffix,
                UserRotationCw: win._userRotationCw,
                VideoPreset: win._selectedVideoPreset,
                AudioEncoder: win._selectedAudioEncoder,
                SourceAudioCodec: win._sourceAudioCodec);
        }
        return null;
    }

    /// <summary>
    /// Probes the video's duration, resolution, rotation metadata, and audio codec with FFmpeg,
    /// then primes WPF's MediaElement to display the very first frame paused on screen.
    /// </summary>
    private async Task InitializeVideoAsync()
    {
        try
        {
            var meta = await VideoEditProcessor.ProbeAsync(_videoPath, _cts.Token);
            _durationSec = meta.DurationSeconds;
            _baseDisplayWidth = meta.Width;
            _baseDisplayHeight = meta.Height;
            _hasProbedDimensions = meta.HasProbedDimensions;
            _probedRotationCw = meta.RotationCw;
            _sourceAudioCodec = meta.AudioCodec;
            _inSec = 0;
            _outSec = _durationSec;
            _playheadSec = 0;

            SyncEffectiveOrientation();

            LoadingText.Visibility = Visibility.Collapsed;
            VideoStage.Visibility = Visibility.Visible;
            FitStageToContainer();
            UpdateCropReadout();
            UpdateSummaryAndTimeline();

            // Calling Play() then immediately Pause() forces WPF's MediaElement to decode and show Frame 0
            VideoPlayer.Source = new Uri(_videoPath, UriKind.Absolute);
            VideoPlayer.Play();
            VideoPlayer.Pause();
            ExportBtn.IsEnabled = _durationSec > 0.05;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Fires once Windows' native MediaElement finishes opening the video file.</summary>
    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan && VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds > 0.05)
        {
            _durationSec = VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            if (_outSec <= 0 || _outSec > _durationSec) _outSec = _durationSec;
        }

        if (!_hasProbedDimensions && VideoPlayer.NaturalVideoWidth > 0 && VideoPlayer.NaturalVideoHeight > 0)
        {
            bool swapped = _probedRotationCw is 90 or 270;
            _baseDisplayWidth = swapped ? VideoPlayer.NaturalVideoHeight : VideoPlayer.NaturalVideoWidth;
            _baseDisplayHeight = swapped ? VideoPlayer.NaturalVideoWidth : VideoPlayer.NaturalVideoHeight;
        }

        SyncEffectiveOrientation();

        VideoPlayer.Position = TimeSpan.FromSeconds(Math.Min(0.01, _durationSec));
        VideoPlayer.Pause();
        _isPlaying = false;
        PlayPauseBtn.Content = "\u25B6 Play";
        ExportBtn.IsEnabled = _durationSec > 0.05;

        FitStageToContainer();
        RedrawCropOverlay();
        UpdateCropReadout();
        UpdateSummaryAndTimeline();
    }

    /// <summary>
    /// Safety net: if Windows doesn't have a built-in codec for this video (e.g. certain MKV/WebM/ProRes files),
    /// seamlessly switch to FFmpeg Frame-Scrub Preview Mode instead of showing a blank black screen!
    /// </summary>
    private async void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _useFallbackFrames = true;
        VideoPlayer.Visibility = Visibility.Collapsed;
        FallbackFrameImage.Visibility = Visibility.Visible;
        FallbackBadge.Visibility = Visibility.Visible;
        PlayPauseBtn.IsEnabled = false;
        PlayPauseBtn.Content = "Scrub Only";

        SyncEffectiveOrientation();
        ExportBtn.IsEnabled = _durationSec > 0.05;
        await GrabFallbackFrameAsync(_playheadSec);
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        SeekTo(_inSec);
    }

    /// <summary>Asks FFmpeg to decode one crisp preview frame at the current scrub timestamp (canceling any older request).</summary>
    private async Task GrabFallbackFrameAsync(double sec)
    {
        if (!_useFallbackFrames) return;
        _frameGrabCts?.Cancel();
        _frameGrabCts?.Dispose();
        _frameGrabCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

        var bmp = await VideoEditProcessor.ExtractFrameAsync(_videoPath, sec, _settings, _frameGrabCts.Token);
        if (bmp != null)
        {
            FallbackFrameImage.Source = bmp;
        }
    }

    // =========================================================================
    // EXPORT PRESET & AUDIO ENCODER SELECTION
    // =========================================================================
    private void PopulateVideoPresets()
    {
        _updatingExportCombos = true;
        VideoPresetCombo.Items.Clear();
        foreach (var preset in MediaExportPresets.VideoPresets)
        {
            VideoPresetCombo.Items.Add(new ComboBoxItem
            {
                Content = preset.Label,
                Tag = preset.Id
            });
        }
        VideoPresetCombo.SelectedIndex = 0;
        _selectedVideoPreset = VideoExportPresetId.FastCopy;
        _updatingExportCombos = false;
    }

    private string GetEffectiveContainerExt()
    {
        var preset = MediaExportPresets.GetVideoPreset(_selectedVideoPreset);
        if (!string.IsNullOrEmpty(preset.FixedExtension))
            return preset.FixedExtension;

        var rawExt = Path.GetExtension(_videoPath).TrimStart('.').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(rawExt) ? "mp4" : rawExt;
    }

    /// <summary>Refills the Audio dropdown with only the codecs that fit inside the chosen video container.</summary>
    private void PopulateCompatibleAudioEncoders(bool preserveSelection)
    {
        _updatingExportCombos = true;
        var prev = _selectedAudioEncoder;
        var options = MediaExportPresets.GetCompatibleAudioPresetsForVideo(GetEffectiveContainerExt());

        AudioEncoderCombo.Items.Clear();
        int selectIndex = 0;
        for (int i = 0; i < options.Count; i++)
        {
            AudioEncoderCombo.Items.Add(new ComboBoxItem
            {
                Content = options[i].VideoStudioLabel,
                Tag = options[i].Id
            });
            if (preserveSelection && options[i].Id == prev)
                selectIndex = i;
        }

        AudioEncoderCombo.SelectedIndex = selectIndex;
        _selectedAudioEncoder = options[selectIndex].Id;
        _updatingExportCombos = false;
    }

    private void OnVideoPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingExportCombos) return;
        if (VideoPresetCombo.SelectedItem is ComboBoxItem item && item.Tag is VideoExportPresetId id)
        {
            _selectedVideoPreset = id;
            PopulateCompatibleAudioEncoders(preserveSelection: true);
            UpdateExportHint();
        }
    }

    private void OnAudioEncoderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingExportCombos) return;
        if (AudioEncoderCombo.SelectedItem is ComboBoxItem item && item.Tag is AudioEncoderId id)
        {
            _selectedAudioEncoder = id;
            UpdateExportHint();
        }
    }

    /// <summary>
    /// Updates the small bottom hint line so the user always knows whether their export will be
    /// an instant lossless Fast Copy or an H.264/AAC re-encode (required whenever Crop or Rotate is used).
    /// </summary>
    private void UpdateExportHint()
    {
        bool hasCrop = HasActiveCrop();
        bool hasRotation = HasUserRotation();
        string containerExt = GetEffectiveContainerExt();

        if (_selectedVideoPreset == VideoExportPresetId.FastCopy)
        {
            if (hasCrop || hasRotation)
            {
                ExportHintText.Text = "Rotation/crop active: video will auto-encode to H.264 + AAC for compatibility.";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(255, 168, 88));
            }
            else if (_selectedAudioEncoder == AudioEncoderId.Auto &&
                     containerExt is "mp4" or "m4v" &&
                     MediaExportPresets.IsMp4IncompatibleAudio(_sourceAudioCodec))
            {
                ExportHintText.Text = $"Lossless video copy — source {_sourceAudioCodec} audio will auto-encode to AAC 256k for Windows playback.";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214));
            }
            else if (_selectedAudioEncoder == AudioEncoderId.Auto)
            {
                ExportHintText.Text = "Fast lossless stream copy (keeps original video & audio streams).";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171));
            }
            else
            {
                var aud = MediaExportPresets.GetAudioPreset(_selectedAudioEncoder);
                ExportHintText.Text = $"Lossless video copy + audio re-encoded to {aud.VideoStudioLabel}.";
                ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171));
            }
        }
        else
        {
            var vp = MediaExportPresets.GetVideoPreset(_selectedVideoPreset);
            var ap = _selectedAudioEncoder == AudioEncoderId.Auto
                ? MediaExportPresets.GetAudioPreset(vp.DefaultAudioEncoder)
                : MediaExportPresets.GetAudioPreset(_selectedAudioEncoder);
            ExportHintText.Text = $"Encoding to .{containerExt.ToUpperInvariant()} ({vp.Label} | Audio: {ap.VideoStudioLabel}).";
            ExportHintText.Foreground = new SolidColorBrush(Color.FromRgb(138, 150, 171));
        }
    }

    // =========================================================================
    // ORIENTATION / ROTATE
    // Keeps native MediaElement, FFmpeg fallback frames, crop box, and the
    // rotation badge all synced when you spin a video 90° left or right!
    // =========================================================================
    private bool HasUserRotation() => (_userRotationCw % 360) != 0;

    private void SyncEffectiveOrientation()
    {
        bool userSwapped = _userRotationCw is 90 or 270;
        _srcWidth = userSwapped ? _baseDisplayHeight : _baseDisplayWidth;
        _srcHeight = userSwapped ? _baseDisplayWidth : _baseDisplayHeight;

        // WPF's MediaElement ignores phone metadata rotation, so apply (probed + user) rotation.
        int playerRot = (_probedRotationCw + _userRotationCw) % 360;
        VideoPlayer.LayoutTransform = playerRot != 0
            ? new RotateTransform(playerRot)
            : Transform.Identity;
        VideoPlayer.InvalidateMeasure();

        // FFmpeg already auto-rotates extracted fallback frames, so only apply the extra user rotation!
        FallbackFrameImage.LayoutTransform = _userRotationCw != 0
            ? new RotateTransform(_userRotationCw)
            : Transform.Identity;
        FallbackFrameImage.InvalidateMeasure();

        if (_userRotationCw != 0)
        {
            RotationBadge.Visibility = Visibility.Visible;
            RotationBadge.Background = new SolidColorBrush(Color.FromRgb(45, 36, 24));
            RotationBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(107, 74, 30));
            RotationBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(255, 138, 43));
            RotationBadgeText.Text = $"{_userRotationCw}\u00B0";
        }
        else if (_probedRotationCw != 0)
        {
            RotationBadge.Visibility = Visibility.Visible;
            RotationBadge.Background = new SolidColorBrush(Color.FromRgb(20, 38, 46));
            RotationBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(45, 96, 110));
            RotationBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214));
            RotationBadgeText.Text = $"Auto {_probedRotationCw}\u00B0";
        }
        else
        {
            RotationBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyUserRotation(int deltaCw)
    {
        // Double-modulo wraps negative turns (like 0 - 90) cleanly into 270°
        _userRotationCw = ((_userRotationCw + deltaCw) % 360 + 360) % 360;
        _cropNorm = VideoEditProcessor.TransformNormalizedCrop(_cropNorm, deltaCw);

        SyncEffectiveOrientation();
        FitStageToContainer();
        RedrawCropOverlay();
        UpdateCropReadout();
        UpdateSummaryAndTimeline();
    }

    private void OnRotateLeftClick(object sender, RoutedEventArgs e) => ApplyUserRotation(-90);
    private void OnRotateRightClick(object sender, RoutedEventArgs e) => ApplyUserRotation(90);

    // =========================================================================
    // TABS & STAGE SIZING
    // =========================================================================
    private void SetActiveTab(VideoEditTab tab)
    {
        _activeTab = tab;
        bool isCrop = tab == VideoEditTab.Crop;

        CropSidebar.Visibility = isCrop ? Visibility.Visible : Visibility.Collapsed;
        CropSidebarCol.Width = isCrop ? new GridLength(240) : new GridLength(0);

        StyleTabButton(TabTrimBtn, !isCrop);
        StyleTabButton(TabCropBtn, isCrop);

        VideoStage.Cursor = isCrop ? Cursors.Cross : Cursors.Arrow;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            FitStageToContainer();
            RedrawCropOverlay();
        });
    }

    private static void StyleTabButton(Button btn, bool active)
    {
        btn.Background = active
            ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
            : new SolidColorBrush(Color.FromRgb(28, 33, 44));
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(11, 13, 18))
            : new SolidColorBrush(Color.FromRgb(200, 208, 220));
        btn.BorderBrush = active
            ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
            : new SolidColorBrush(Color.FromRgb(45, 52, 69));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void OnTabTrimClick(object sender, RoutedEventArgs e) => SetActiveTab(VideoEditTab.TrimSplit);
    private void OnTabCropClick(object sender, RoutedEventArgs e) => SetActiveTab(VideoEditTab.Crop);

    private void OnStageContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitStageToContainer();
        RedrawCropOverlay();
    }

    /// <summary>Scales VideoStage to fit cleanly inside the viewport while preserving exact video aspect ratio.</summary>
    private void FitStageToContainer()
    {
        if (_srcWidth <= 0 || _srcHeight <= 0) return;
        double availW = Math.Max(80, StageContainer.ActualWidth - 20);
        double availH = Math.Max(80, StageContainer.ActualHeight - 20);

        double scale = Math.Min(availW / _srcWidth, availH / _srcHeight);
        double stageW = Math.Max(40, Math.Round(_srcWidth * scale));
        double stageH = Math.Max(40, Math.Round(_srcHeight * scale));

        VideoStage.Width = stageW;
        VideoStage.Height = stageH;
        CropOverlayCanvas.Width = stageW;
        CropOverlayCanvas.Height = stageH;
    }

    // =========================================================================
    // PLAYBACK & TRANSPORT (PLAY, PAUSE, SEEK, IN/OUT, SPLIT CUTS)
    // =========================================================================
    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_useFallbackFrames || _durationSec <= 0) return;
        if (_isPlaying) PausePlayback();
        else StartPlayback();
    }

    private void StartPlayback()
    {
        // If playhead is outside the trimmed In..Out window (or right at the end), jump back to In first
        if (_playheadSec < _inSec || _playheadSec >= _outSec - 0.05)
        {
            SeekTo(_inSec);
        }
        VideoPlayer.Play();
        _isPlaying = true;
        PlayPauseBtn.Content = "\u23F8 Pause";
        _playbackTimer.Start();
    }

    private void PausePlayback()
    {
        _playbackTimer.Stop();
        if (!_useFallbackFrames) VideoPlayer.Pause();
        _isPlaying = false;
        PlayPauseBtn.Content = "\u25B6 Play";
    }

    /// <summary>Runs every 40ms during playback to slide the white playhead and auto-stop at your Out handle.</summary>
    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _useFallbackFrames) return;
        _playheadSec = VideoPlayer.Position.TotalSeconds;
        if (_playheadSec >= _outSec)
        {
            PausePlayback();
            SeekTo(_outSec);
            return;
        }
        UpdateTimecodeAndTimeline();
    }

    private void SeekTo(double seconds)
    {
        _playheadSec = Math.Clamp(seconds, 0, Math.Max(0, _durationSec));
        if (!_useFallbackFrames)
        {
            VideoPlayer.Position = TimeSpan.FromSeconds(_playheadSec);
        }
        else
        {
            // In FFmpeg fallback mode, wait 90ms after the cursor slows down before decoding a frame
            _fallbackScrubDebounce.Stop();
            _fallbackScrubDebounce.Start();
        }
        UpdateTimecodeAndTimeline();
    }

    private void OnStepBackClick(object sender, RoutedEventArgs e) => SeekTo(_playheadSec - 1.0);
    private void OnStepForwardClick(object sender, RoutedEventArgs e) => SeekTo(_playheadSec + 1.0);

    private void OnSetInClick(object sender, RoutedEventArgs e)
    {
        if (_durationSec <= 0) return;
        _inSec = Math.Clamp(_playheadSec, 0, Math.Max(0, _outSec - 0.1));
        PruneOutOfRangeSplits();
        UpdateSummaryAndTimeline();
    }

    private void OnSetOutClick(object sender, RoutedEventArgs e)
    {
        if (_durationSec <= 0) return;
        _outSec = Math.Clamp(_playheadSec, Math.Min(_durationSec, _inSec + 0.1), _durationSec);
        PruneOutOfRangeSplits();
        UpdateSummaryAndTimeline();
    }

    /// <summary>Drops an orange scissor split cut at the playhead (ignoring cuts too close to edges or another cut).</summary>
    private void OnAddSplitClick(object sender, RoutedEventArgs e)
    {
        if (_playheadSec <= _inSec + 0.15 || _playheadSec >= _outSec - 0.15) return;
        if (_splitPoints.Any(s => Math.Abs(s - _playheadSec) < 0.15)) return;
        _splitPoints.Add(_playheadSec);
        _splitPoints.Sort();
        UpdateSummaryAndTimeline();
    }

    private void OnClearSplitsClick(object sender, RoutedEventArgs e)
    {
        _splitPoints.Clear();
        UpdateSummaryAndTimeline();
    }

    /// <summary>Deletes any orange split cuts that got left outside after you tightened the In or Out handle.</summary>
    private void PruneOutOfRangeSplits()
    {
        _splitPoints.RemoveAll(s => s <= _inSec + 0.15 || s >= _outSec - 0.15);
    }

    /// <summary>
    /// Slices the [In .. Out] range at every orange split marker into a neat list of VideoSegments.
    /// For example, In=0s, Split=10s, Out=25s produces 2 segments: [0s..10s] and [10s..25s].
    /// </summary>
    private List<VideoSegment> BuildSegments()
    {
        var result = new List<VideoSegment>();
        if (_outSec - _inSec < 0.05) return result;

        var cuts = _splitPoints
            .Where(s => s > _inSec + 0.1 && s < _outSec - 0.1)
            .OrderBy(s => s)
            .ToList();

        double cursor = _inSec;
        foreach (var cut in cuts)
        {
            if (cut - cursor >= 0.05)
                result.Add(new VideoSegment(cursor, cut));
            cursor = cut;
        }
        if (_outSec - cursor >= 0.05)
            result.Add(new VideoSegment(cursor, _outSec));

        return result;
    }

    // =========================================================================
    // TIMELINE INTERACTION & DRAWING
    // Converts smoothly between video time (seconds) and screen X pixels!
    // =========================================================================
    private double TimeToX(double sec)
    {
        double trackW = Math.Max(1, TimelineCanvas.ActualWidth - TimelinePadX * 2);
        double frac = _durationSec > 0 ? Math.Clamp(sec / _durationSec, 0, 1) : 0;
        return TimelinePadX + frac * trackW;
    }

    private double XToTime(double x)
    {
        double trackW = Math.Max(1, TimelineCanvas.ActualWidth - TimelinePadX * 2);
        double frac = Math.Clamp((x - TimelinePadX) / trackW, 0, 1);
        return frac * _durationSec;
    }

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e) => DrawTimeline();

    private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_durationSec <= 0) return;
        double x = e.GetPosition(TimelineCanvas).X;

        double inX = TimeToX(_inSec);
        double outX = TimeToX(_outSec);

        // Clicked within 10px of a teal bracket -> drag that trim handle; otherwise scrub the playhead!
        if (Math.Abs(x - inX) <= 10)
            _timelineDrag = TimelineDragTarget.InHandle;
        else if (Math.Abs(x - outX) <= 10)
            _timelineDrag = TimelineDragTarget.OutHandle;
        else
        {
            _timelineDrag = TimelineDragTarget.Playhead;
            if (_isPlaying) PausePlayback();
            SeekTo(XToTime(x));
        }

        TimelineCanvas.CaptureMouse();
    }

    /// <summary>Right-clicking near any orange dashed split cut deletes that cut immediately.</summary>
    private void OnTimelineRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_splitPoints.Count == 0 || _durationSec <= 0) return;
        double x = e.GetPosition(TimelineCanvas).X;

        int closestIdx = -1;
        double bestDist = 14;
        for (int i = 0; i < _splitPoints.Count; i++)
        {
            double dist = Math.Abs(x - TimeToX(_splitPoints[i]));
            if (dist < bestDist)
            {
                bestDist = dist;
                closestIdx = i;
            }
        }

        if (closestIdx >= 0)
        {
            _splitPoints.RemoveAt(closestIdx);
            UpdateSummaryAndTimeline();
        }
    }

    private void OnTimelineMouseMove(object sender, MouseEventArgs e)
    {
        if (_durationSec <= 0) return;
        double x = e.GetPosition(TimelineCanvas).X;

        if (_timelineDrag == TimelineDragTarget.None)
        {
            bool nearHandle = Math.Abs(x - TimeToX(_inSec)) <= 10 || Math.Abs(x - TimeToX(_outSec)) <= 10;
            TimelineCanvas.Cursor = nearHandle ? Cursors.SizeWE : Cursors.Hand;
            return;
        }

        double t = XToTime(x);
        if (_timelineDrag == TimelineDragTarget.InHandle)
        {
            _inSec = Math.Clamp(t, 0, Math.Max(0, _outSec - 0.1));
            PruneOutOfRangeSplits();
            SeekTo(_inSec);
            UpdateSummaryAndTimeline();
        }
        else if (_timelineDrag == TimelineDragTarget.OutHandle)
        {
            _outSec = Math.Clamp(t, Math.Min(_durationSec, _inSec + 0.1), _durationSec);
            PruneOutOfRangeSplits();
            SeekTo(_outSec);
            UpdateSummaryAndTimeline();
        }
        else if (_timelineDrag == TimelineDragTarget.Playhead)
        {
            SeekTo(t);
        }
    }

    private void OnTimelineMouseUp(object sender, MouseButtonEventArgs e)
    {
        _timelineDrag = TimelineDragTarget.None;
        if (TimelineCanvas.IsMouseCaptured) TimelineCanvas.ReleaseMouseCapture();
    }

    private void OnTimelineLostCapture(object sender, MouseEventArgs e)
    {
        _timelineDrag = TimelineDragTarget.None;
    }

    private void UpdateTimecodeAndTimeline()
    {
        TimecodeText.Text = $"{VideoEditProcessor.FormatTime(_playheadSec)} / {VideoEditProcessor.FormatTime(_durationSec)}";
        DrawTimeline();
    }

    private void UpdateSummaryAndTimeline()
    {
        var segs = BuildSegments();
        ClearSplitsBtn.IsEnabled = _splitPoints.Count > 0;

        double totalKept = Math.Max(0, _outSec - _inSec);
        InOutReadout.Text = $"In: {VideoEditProcessor.FormatTime(_inSec)}   Out: {VideoEditProcessor.FormatTime(_outSec)}   (Selection: {VideoEditProcessor.FormatTime(totalKept)})";

        bool hasCrop = HasActiveCrop();
        bool hasRotation = HasUserRotation();
        string rotSuffix = hasRotation ? $"  |  {_userRotationCw}\u00B0" : "";
        SegmentBadge.Text = segs.Count > 1
            ? $"{segs.Count} split clip(s) ready{rotSuffix}"
            : hasCrop ? $"1 cropped clip ready{rotSuffix}"
            : hasRotation ? $"1 rotated clip ready{rotSuffix}"
            : "1 clip ready";
        ExportBtn.Content = segs.Count > 1 ? $"Export {segs.Count} Clips" : "Export Video";

        UpdateExportHint();
        UpdateTimecodeAndTimeline();
    }

    /// <summary>Paints the dark track bar, highlighted teal keep-range, orange split cuts, teal end handles, and white playhead needle.</summary>
    private void DrawTimeline()
    {
        TimelineCanvas.Children.Clear();
        double w = TimelineCanvas.ActualWidth;
        double h = TimelineCanvas.ActualHeight;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 30 || h <= 10) return;

        double trackX = TimelinePadX;
        double trackW = w - TimelinePadX * 2;
        double barY = 14;
        double barH = 24;

        var bg = new Rectangle
        {
            Width = trackW,
            Height = barH,
            RadiusX = 4,
            RadiusY = 4,
            Fill = new SolidColorBrush(Color.FromRgb(26, 31, 42)),
            Stroke = new SolidColorBrush(Color.FromRgb(45, 52, 69)),
            StrokeThickness = 1
        };
        Canvas.SetLeft(bg, trackX);
        Canvas.SetTop(bg, barY);
        TimelineCanvas.Children.Add(bg);

        if (_durationSec <= 0) return;

        double inX = TimeToX(_inSec);
        double outX = TimeToX(_outSec);
        double playX = TimeToX(_playheadSec);

        // Teal shaded window representing the trimmed selection we will keep
        var active = new Rectangle
        {
            Width = Math.Max(2, outX - inX),
            Height = barH,
            Fill = new SolidColorBrush(Color.FromArgb(70, 64, 196, 214)),
            Stroke = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
            StrokeThickness = 1.5
        };
        Canvas.SetLeft(active, inX);
        Canvas.SetTop(active, barY);
        TimelineCanvas.Children.Add(active);

        // Orange dashed vertical lines for each Split cut point
        foreach (var cut in _splitPoints)
        {
            double cx = TimeToX(cut);
            TimelineCanvas.Children.Add(new Line
            {
                X1 = cx, X2 = cx,
                Y1 = barY - 6, Y2 = barY + barH + 6,
                Stroke = new SolidColorBrush(Color.FromRgb(255, 138, 43)),
                StrokeThickness = 2.5,
                StrokeDashArray = new DoubleCollection { 3, 2 }
            });
        }

        // Left & right draggable teal trim brackets
        DrawRangeHandle(inX, barY, barH, isStart: true);
        DrawRangeHandle(outX, barY, barH, isStart: false);

        // White vertical playhead needle with a downward-pointing triangle cap
        TimelineCanvas.Children.Add(new Line
        {
            X1 = playX, X2 = playX,
            Y1 = 4, Y2 = h - 4,
            Stroke = Brushes.White,
            StrokeThickness = 2
        });
        var head = new Polygon
        {
            Points = [new Point(playX - 5, 3), new Point(playX + 5, 3), new Point(playX, 11)],
            Fill = Brushes.White
        };
        TimelineCanvas.Children.Add(head);
    }

    private void DrawRangeHandle(double x, double barY, double barH, bool isStart)
    {
        var handle = new Border
        {
            Width = 10,
            Height = barH + 8,
            Background = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
            CornerRadius = isStart ? new CornerRadius(4, 0, 0, 4) : new CornerRadius(0, 4, 4, 0)
        };
        Canvas.SetLeft(handle, isStart ? x - 10 : x);
        Canvas.SetTop(handle, barY - 4);
        TimelineCanvas.Children.Add(handle);
    }

    // =========================================================================
    // VISUAL CROP OVERLAY & INTERACTION
    // =========================================================================
    private bool HasActiveCrop() =>
        _cropNorm.X > 0.002 || _cropNorm.Y > 0.002 || _cropNorm.Width < 0.996 || _cropNorm.Height < 0.996;

    private Point ToStageNorm(Point pos)
    {
        double w = double.IsNaN(VideoStage.Width) ? 1 : Math.Max(1, VideoStage.Width);
        double h = double.IsNaN(VideoStage.Height) ? 1 : Math.Max(1, VideoStage.Height);
        return new Point(Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));
    }

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_activeTab != VideoEditTab.Crop) return;
        var pos = e.GetPosition(VideoStage);
        _cropHandle = HitTestCropHandle(pos);
        _cropDragStartNorm = ToStageNorm(pos);
        _cropAtDragStart = _cropNorm;
        _isCropping = true;
        VideoStage.CaptureMouse();
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (_activeTab != VideoEditTab.Crop) return;
        var pos = e.GetPosition(VideoStage);

        if (!_isCropping)
        {
            VideoStage.Cursor = HitTestCropHandle(pos) switch
            {
                CropDragHandle.NW or CropDragHandle.SE => Cursors.SizeNWSE,
                CropDragHandle.NE or CropDragHandle.SW => Cursors.SizeNESW,
                CropDragHandle.N or CropDragHandle.S   => Cursors.SizeNS,
                CropDragHandle.E or CropDragHandle.W   => Cursors.SizeWE,
                CropDragHandle.Move                    => Cursors.SizeAll,
                _                                      => Cursors.Cross
            };
            return;
        }

        UpdateCropDrag(ToStageNorm(pos));
        RedrawCropOverlay();
        UpdateCropReadout();
        UpdateSummaryAndTimeline();
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isCropping) return;
        _isCropping = false;
        if (VideoStage.IsMouseCaptured) VideoStage.ReleaseMouseCapture();
    }

    private void OnStageLostCapture(object sender, MouseEventArgs e) => _isCropping = false;

    private CropDragHandle HitTestCropHandle(Point pos)
    {
        double w = VideoStage.Width;
        double h = VideoStage.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 1 || h <= 1) return CropDragHandle.None;

        var r = new Rect(_cropNorm.X * w, _cropNorm.Y * h, _cropNorm.Width * w, _cropNorm.Height * h);
        const double tol = 12;

        bool nearL = Math.Abs(pos.X - r.Left) <= tol;
        bool nearR = Math.Abs(pos.X - r.Right) <= tol;
        bool nearT = Math.Abs(pos.Y - r.Top) <= tol;
        bool nearB = Math.Abs(pos.Y - r.Bottom) <= tol;

        if (nearL && nearT) return CropDragHandle.NW;
        if (nearR && nearT) return CropDragHandle.NE;
        if (nearL && nearB) return CropDragHandle.SW;
        if (nearR && nearB) return CropDragHandle.SE;
        if (nearT && pos.X >= r.Left && pos.X <= r.Right) return CropDragHandle.N;
        if (nearB && pos.X >= r.Left && pos.X <= r.Right) return CropDragHandle.S;
        if (nearL && pos.Y >= r.Top && pos.Y <= r.Bottom) return CropDragHandle.W;
        if (nearR && pos.Y >= r.Top && pos.Y <= r.Bottom) return CropDragHandle.E;
        if (r.Contains(pos)) return CropDragHandle.Move;
        return CropDragHandle.New;
    }

    private void UpdateCropDrag(Point norm)
    {
        const double minSpan = 0.05;
        double dx = norm.X - _cropDragStartNorm.X;
        double dy = norm.Y - _cropDragStartNorm.Y;

        if (_cropHandle == CropDragHandle.Move)
        {
            double nx = Math.Clamp(_cropAtDragStart.X + dx, 0, 1.0 - _cropAtDragStart.Width);
            double ny = Math.Clamp(_cropAtDragStart.Y + dy, 0, 1.0 - _cropAtDragStart.Height);
            _cropNorm = new Rect(nx, ny, _cropAtDragStart.Width, _cropAtDragStart.Height);
            return;
        }

        double l = _cropAtDragStart.Left;
        double t = _cropAtDragStart.Top;
        double r = _cropAtDragStart.Right;
        double b = _cropAtDragStart.Bottom;

        if (_cropHandle == CropDragHandle.New)
        {
            l = Math.Min(_cropDragStartNorm.X, norm.X);
            t = Math.Min(_cropDragStartNorm.Y, norm.Y);
            r = Math.Max(_cropDragStartNorm.X, norm.X);
            b = Math.Max(_cropDragStartNorm.Y, norm.Y);
        }
        else
        {
            if (_cropHandle is CropDragHandle.W or CropDragHandle.NW or CropDragHandle.SW)
                l = Math.Clamp(_cropAtDragStart.Left + dx, 0, r - minSpan);
            if (_cropHandle is CropDragHandle.E or CropDragHandle.NE or CropDragHandle.SE)
                r = Math.Clamp(_cropAtDragStart.Right + dx, l + minSpan, 1);
            if (_cropHandle is CropDragHandle.N or CropDragHandle.NW or CropDragHandle.NE)
                t = Math.Clamp(_cropAtDragStart.Top + dy, 0, b - minSpan);
            if (_cropHandle is CropDragHandle.S or CropDragHandle.SW or CropDragHandle.SE)
                b = Math.Clamp(_cropAtDragStart.Bottom + dy, t + minSpan, 1);
        }

        double cw = Math.Max(minSpan, r - l);
        double ch = Math.Max(minSpan, b - t);

        if (_lockedAspect.HasValue && _srcHeight > 0)
        {
            double vidAspect = (double)_srcWidth / _srcHeight;
            double normAspect = _lockedAspect.Value / vidAspect;
            ch = cw / normAspect;
            if (t + ch > 1.0) { ch = 1.0 - t; cw = ch * normAspect; }
            if (l + cw > 1.0) { cw = 1.0 - l; ch = cw / normAspect; }
        }

        double cl = Math.Clamp(l, 0, 1.0 - minSpan);
        double ct = Math.Clamp(t, 0, 1.0 - minSpan);
        _cropNorm = new Rect(cl, ct, Math.Clamp(cw, minSpan, 1.0 - cl), Math.Clamp(ch, minSpan, 1.0 - ct));
    }

    private void OnAspectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        string tag = (AspectCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "free";
        _lockedAspect = tag switch
        {
            "16:9" => 16.0 / 9.0,
            "9:16" => 9.0 / 16.0,
            "1:1"  => 1.0,
            "4:3"  => 4.0 / 3.0,
            "4:5"  => 4.0 / 5.0,
            _      => null
        };

        if (_lockedAspect.HasValue && _srcHeight > 0)
        {
            double vidAspect = (double)_srcWidth / _srcHeight;
            double normAspect = _lockedAspect.Value / vidAspect;
            double cx = _cropNorm.X + _cropNorm.Width / 2.0;
            double cy = _cropNorm.Y + _cropNorm.Height / 2.0;
            double w = _cropNorm.Width;
            double h = w / normAspect;
            if (h > 1.0) { h = 1.0; w = h * normAspect; }
            if (w > 1.0) { w = 1.0; h = w / normAspect; }
            _cropNorm = new Rect(Math.Clamp(cx - w / 2.0, 0, 1.0 - w), Math.Clamp(cy - h / 2.0, 0, 1.0 - h), w, h);

            RedrawCropOverlay();
            UpdateCropReadout();
            UpdateSummaryAndTimeline();
        }
    }

    private void OnResetCropClick(object sender, RoutedEventArgs e)
    {
        AspectCombo.SelectedIndex = 0;
        _lockedAspect = null;
        _cropNorm = new Rect(0, 0, 1, 1);
        RedrawCropOverlay();
        UpdateCropReadout();
        UpdateSummaryAndTimeline();
    }

    private void UpdateCropReadout()
    {
        var (_, _, cw, ch) = VideoEditProcessor.ComputeEvenCropPixels(_cropNorm, _srcWidth, _srcHeight);
        CropDimsText.Text = $"Output: {cw} x {ch} px";
    }

    /// <summary>Draws the dimmed outer mask, rule-of-thirds grid, teal border, and 8 grab handles (or a subtle dashed reminder in Trim mode).</summary>
    private void RedrawCropOverlay()
    {
        CropOverlayCanvas.Children.Clear();
        double w = VideoStage.Width;
        double h = VideoStage.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 1 || h <= 1) return;

        double cx = _cropNorm.X * w;
        double cy = _cropNorm.Y * h;
        double cw = _cropNorm.Width * w;
        double ch = _cropNorm.Height * h;

        if (_activeTab == VideoEditTab.Crop)
        {
            var dimBrush = new SolidColorBrush(Color.FromArgb(145, 10, 12, 18));
            AddMaskRect(0, 0, w, cy, dimBrush);
            AddMaskRect(0, cy + ch, w, Math.Max(0, h - (cy + ch)), dimBrush);
            AddMaskRect(0, cy, cx, ch, dimBrush);
            AddMaskRect(cx + cw, cy, Math.Max(0, w - (cx + cw)), ch, dimBrush);

            var gridBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255));
            for (int k = 1; k <= 2; k++)
            {
                CropOverlayCanvas.Children.Add(new Line { X1 = cx + cw * k / 3.0, X2 = cx + cw * k / 3.0, Y1 = cy, Y2 = cy + ch, Stroke = gridBrush, StrokeThickness = 1 });
                CropOverlayCanvas.Children.Add(new Line { X1 = cx, X2 = cx + cw, Y1 = cy + ch * k / 3.0, Y2 = cy + ch * k / 3.0, Stroke = gridBrush, StrokeThickness = 1 });
            }

            var frame = new Rectangle { Width = cw, Height = ch, Stroke = new SolidColorBrush(Color.FromRgb(64, 196, 214)), StrokeThickness = 2 };
            Canvas.SetLeft(frame, cx);
            Canvas.SetTop(frame, cy);
            CropOverlayCanvas.Children.Add(frame);

            Point[] handles =
            [
                new(cx, cy), new(cx + cw / 2, cy), new(cx + cw, cy),
                new(cx, cy + ch / 2), new(cx + cw, cy + ch / 2),
                new(cx, cy + ch), new(cx + cw / 2, cy + ch), new(cx + cw, cy + ch)
            ];
            foreach (var hp in handles)
            {
                var dot = new Rectangle
                {
                    Width = 9, Height = 9,
                    Fill = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                    Stroke = new SolidColorBrush(Color.FromRgb(11, 13, 18)),
                    StrokeThickness = 1.5
                };
                Canvas.SetLeft(dot, hp.X - 4.5);
                Canvas.SetTop(dot, hp.Y - 4.5);
                CropOverlayCanvas.Children.Add(dot);
            }
        }
        else if (HasActiveCrop())
        {
            var outline = new Rectangle
            {
                Width = cw, Height = ch,
                Stroke = new SolidColorBrush(Color.FromArgb(145, 64, 196, 214)),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 5, 4 }
            };
            Canvas.SetLeft(outline, cx);
            Canvas.SetTop(outline, cy);
            CropOverlayCanvas.Children.Add(outline);
        }
    }

    private void AddMaskRect(double x, double y, double rw, double rh, Brush fill)
    {
        if (rw <= 0 || rh <= 0) return;
        var rect = new Rectangle { Width = rw, Height = rh, Fill = fill };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        CropOverlayCanvas.Children.Add(rect);
    }

    // =========================================================================
    // KEYBOARD SHORTCUTS & DIALOG LIFECYCLE
    // =========================================================================
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) { OnPlayPauseClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.I) { OnSetInClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.O) { OnSetOutClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.S) { OnAddSplitClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.R)
        {
            ApplyUserRotation(Keyboard.Modifiers == ModifierKeys.Shift ? -90 : 90);
            e.Handled = true;
        }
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

    /// <summary>Stops timers, cancels background FFmpeg frame grabs, and releases the MediaElement file handle cleanly.</summary>
    private void Cleanup()
    {
        _playbackTimer.Stop();
        _fallbackScrubDebounce.Stop();
        _frameGrabCts?.Cancel();
        _frameGrabCts?.Dispose();
        _cts.Cancel();
        _cts.Dispose();
        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Close();
            VideoPlayer.Source = null;
        }
        catch { }
    }
}