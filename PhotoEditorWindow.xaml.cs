// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// PhotoEditorWindow.xaml.cs is the interactive desk inside Photo Studio.
//
// Instead of editing a giant 24-megapixel photo directly and tanking performance,
// Photo Studio uses two optimization methods:
//
//   1. Fast Preview Copy: 
//        Loads a ~960px preview so sliders, rotations, and pixelation update 
//        almost instantly while you work.
//   2. Percentage ("Normalized") Coordinates (0.0 to 1.0):
//        Every crop box, arrow, pen line, text label, and redaction box is saved
//        as percentages (e.g. "0.50 = halfway across") instead of raw screen
//        pixels. That way:
//
//          - Resizing the studio window keeps every drawing locked in place.
//          - When you click "Apply & Save", PhotoEditEngine.cs replays your exact
//            changes onto the ORIGINAL full-resolution photo all at once.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Clementine;

public partial class PhotoEditorWindow : Window
{
    /// <summary>Which edge, corner, or area of the crop box the user grabbed with the mouse.</summary>
    private enum CropDragHandle { None, Move, New, N, S, E, W, NW, NE, SW, SE }

    /// <summary>A saved "Polaroid snapshot" of all annotations and redactions for Undo/Redo.</summary>
    private sealed record UndoSnapshot(
        List<PhotoAnnotation> Annotations,
        List<PhotoRedaction> Redactions);

    // The 7 clickable marker colors shown in the Annotate tab
    private static readonly string[] SwatchHexes =
    [
        "#FF4D4F", "#FF8A2B", "#F5D042", "#9ECE6A", "#40C4D6", "#FFFFFF", "#0B0D12"
    ];

    private readonly string _imagePath;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _loadCts = new(); // Cancels image loading if user closes the window early
    private readonly DispatcherTimer _adjustDebounce;          // 25ms pause timer so dragging sliders stays silky smooth

    private BitmapSource? _rawPreview;      // Original ~960px preview before rotations/flips
    private BitmapSource? _orientedPreview; // Preview AFTER rotations/flips (used as input for color & redactions)
    private int _origPixelWidth;            // Full-resolution photo width (for accurate "Output: W x H px" readout)
    private int _origPixelHeight;           // Full-resolution photo height

    private PhotoEditTab _activeTab;
    private readonly List<ImageTransformOp> _transforms = new(); // Ordered list of Rotate/Flip clicks
    private Rect _cropNorm = new(0, 0, 1, 1);                    // Full image (0%..100%) until user drags a crop box
    private double? _lockedAspect;                               // Locked width/height ratio (e.g. 16/9), or null for Freeform

    private AnnotationKind _annotationTool = AnnotationKind.Arrow;
    private string _selectedColorHex = "#FF4D4F";
    private RedactionKind _redactionTool = RedactionKind.Pixelate;

    private List<PhotoAnnotation> _annotations = new();
    private List<PhotoRedaction> _redactions = new();

    // Two classic Undo/Redo stacks (like two piles of cards: Ctrl+Z pops from Undo onto Redo!)
    private readonly Stack<UndoSnapshot> _undoStack = new();
    private readonly Stack<UndoSnapshot> _redoStack = new();

    // Live mouse-dragging state
    private bool _isDragging;
    private CropDragHandle _cropHandle = CropDragHandle.None;
    private Point _dragStartNorm;
    private Rect _cropAtDragStart;
    private List<Point>? _activePenPoints; // Points collected so far during a freehand Pen stroke
    private Point _drawEndNorm;            // Current mouse endpoint while dragging an Arrow, Box, or Redaction
    private TextBox? _inlineTextBox;       // Temporary typing box floating over the image for the Text tool
    private Point _inlineTextNorm;

    private PhotoEditorWindow(string imagePath, PhotoEditTab initialTab, AppSettings settings)
    {
        InitializeComponent();
        _imagePath = imagePath;
        _settings = settings;
        _activeTab = initialTab;

        Title = $"Clementine — Photo Studio ({Path.GetFileName(imagePath)})";
        FooterStatusText.Text = Path.GetFileName(imagePath);

        // "Debounce" means: wait 25 milliseconds after the slider stops wiggling before repainting pixels
        _adjustDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _adjustDebounce.Tick += (_, _) =>
        {
            _adjustDebounce.Stop();
            RefreshRenderedPreview();
        };

        BuildColorSwatches();
        SetActiveTab(initialTab);
        UpdateToolButtonStyles();

        Loaded += async (_, _) => await LoadPreviewAsync();
        Closed += (_, _) =>
        {
            _adjustDebounce.Stop();
            _loadCts.Cancel();
            _loadCts.Dispose();
        };
    }

    /// <summary>
    /// Opens Photo Studio as a modal window and returns the completed PhotoEditSpec recipe
    /// when the user clicks "Apply &amp; Save" (or null if they clicked Cancel).
    /// </summary>
    public static PhotoEditSpec? ShowEditor(string imagePath, PhotoEditTab initialTab, AppSettings settings)
    {
        var win = new PhotoEditorWindow(imagePath, initialTab, settings);
        if (win.ShowDialog() == true)
        {
            string suffix = initialTab switch
            {
                PhotoEditTab.Crop     => "_cropped",
                PhotoEditTab.Adjust   => "_adjusted",
                PhotoEditTab.Annotate => "_annotated",
                PhotoEditTab.Redact   => "_redacted",
                _                     => "_edited"
            };
            return new PhotoEditSpec(
                win._transforms.ToList(),
                win._cropNorm,
                win.ReadAdjustments(),
                win._annotations.ToList(),
                win._redactions.ToList(),
                suffix);
        }
        return null;
    }

    /// <summary>
    /// Reads the original photo's full dimensions (for the pixel readout) and decodes a fast
    /// 960px preview so the studio feels instant even on huge camera files.
    /// </summary>
    private async Task LoadPreviewAsync()
    {
        try
        {
            // Probe original dimensions first if natively readable, otherwise fallback to preview size
            var fullNative = PhotoEditProcessor.TryLoadNative(_imagePath, maxDecodeDimension: null);
            if (fullNative != null)
            {
                _origPixelWidth = fullNative.PixelWidth;
                _origPixelHeight = fullNative.PixelHeight;
            }

            _rawPreview = await PhotoEditProcessor.LoadBitmapAsync(_imagePath, maxDecodeDimension: 960, _settings, _loadCts.Token);
            if (_rawPreview == null)
            {
                LoadingText.Text = "Could not load image preview.";
                return;
            }

            if (_origPixelWidth == 0)
            {
                _origPixelWidth = _rawPreview.PixelWidth;
                _origPixelHeight = _rawPreview.PixelHeight;
            }

            _orientedPreview = _rawPreview;
            LoadingText.Visibility = Visibility.Collapsed;
            ImageStage.Visibility = Visibility.Visible;
            SaveBtn.IsEnabled = true;

            FitStageToContainer();
            RefreshRenderedPreview();
            UpdateCropDimensionsReadout();
        }
        catch (OperationCanceledException) { }
    }

    // =========================================================================
    // TAB & TOOL SELECTION
    // =========================================================================
    private void SetActiveTab(PhotoEditTab tab)
    {
        CommitInlineTextIfOpen();
        _activeTab = tab;

        CropPanel.Visibility     = tab == PhotoEditTab.Crop ? Visibility.Visible : Visibility.Collapsed;
        AdjustPanel.Visibility   = tab == PhotoEditTab.Adjust ? Visibility.Visible : Visibility.Collapsed;
        AnnotatePanel.Visibility = tab == PhotoEditTab.Annotate ? Visibility.Visible : Visibility.Collapsed;
        RedactPanel.Visibility   = tab == PhotoEditTab.Redact ? Visibility.Visible : Visibility.Collapsed;

        StyleTabButton(TabCropBtn, tab == PhotoEditTab.Crop);
        StyleTabButton(TabAdjustBtn, tab == PhotoEditTab.Adjust);
        StyleTabButton(TabAnnotateBtn, tab == PhotoEditTab.Annotate);
        StyleTabButton(TabRedactBtn, tab == PhotoEditTab.Redact);

        // Pick a helpful mouse cursor shape for the current tool (crosshair, I-beam text cursor, or arrow)
        ImageStage.Cursor = tab switch
        {
            PhotoEditTab.Crop     => Cursors.Cross,
            PhotoEditTab.Annotate => _annotationTool == AnnotationKind.Text ? Cursors.IBeam : Cursors.Cross,
            PhotoEditTab.Redact   => Cursors.Cross,
            _                     => Cursors.Arrow
        };

        RedrawOverlays();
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

    private void UpdateToolButtonStyles()
    {
        StyleChoiceBtn(ToolPenBtn, _annotationTool == AnnotationKind.Pen, isOrange: false);
        StyleChoiceBtn(ToolArrowBtn, _annotationTool == AnnotationKind.Arrow, isOrange: false);
        StyleChoiceBtn(ToolRectBtn, _annotationTool == AnnotationKind.Rect, isOrange: false);
        StyleChoiceBtn(ToolTextBtn, _annotationTool == AnnotationKind.Text, isOrange: false);

        StyleChoiceBtn(RedactBlackBtn, _redactionTool == RedactionKind.Blackout, isOrange: true);
        StyleChoiceBtn(RedactPixelBtn, _redactionTool == RedactionKind.Pixelate, isOrange: true);
        StyleChoiceBtn(RedactBlurBtn, _redactionTool == RedactionKind.Blur, isOrange: true);
    }

    private static void StyleChoiceBtn(Button btn, bool active, bool isOrange)
    {
        var accent = isOrange ? Color.FromRgb(255, 138, 43) : Color.FromRgb(64, 196, 214);
        btn.Background = active
            ? new SolidColorBrush(Color.FromArgb(45, accent.R, accent.G, accent.B))
            : new SolidColorBrush(Color.FromRgb(28, 33, 44));
        btn.Foreground = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(210, 216, 226));
        btn.BorderBrush = active
            ? new SolidColorBrush(accent)
            : new SolidColorBrush(Color.FromRgb(45, 52, 69));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    /// <summary>Creates the row of clickable color squares in the Annotate panel, highlighting the chosen one.</summary>
    private void BuildColorSwatches()
    {
        ColorSwatches.Children.Clear();
        foreach (var hex in SwatchHexes)
        {
            bool selected = hex.Equals(_selectedColorHex, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(0, 0, 6, 6),
                Background = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!,
                BorderBrush = selected ? Brushes.Cyan : new SolidColorBrush(Color.FromRgb(75, 84, 102)),
                BorderThickness = new Thickness(selected ? 2.5 : 1),
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                _selectedColorHex = hex;
                BuildColorSwatches();
            };
            ColorSwatches.Children.Add(btn);
        }
    }

    private void OnTabCropClick(object sender, RoutedEventArgs e) => SetActiveTab(PhotoEditTab.Crop);
    private void OnTabAdjustClick(object sender, RoutedEventArgs e) => SetActiveTab(PhotoEditTab.Adjust);
    private void OnTabAnnotateClick(object sender, RoutedEventArgs e) => SetActiveTab(PhotoEditTab.Annotate);
    private void OnTabRedactClick(object sender, RoutedEventArgs e) => SetActiveTab(PhotoEditTab.Redact);

    private void OnSelectPenClick(object sender, RoutedEventArgs e) { _annotationTool = AnnotationKind.Pen; UpdateToolButtonStyles(); ImageStage.Cursor = Cursors.Cross; }
    private void OnSelectArrowClick(object sender, RoutedEventArgs e) { _annotationTool = AnnotationKind.Arrow; UpdateToolButtonStyles(); ImageStage.Cursor = Cursors.Cross; }
    private void OnSelectRectClick(object sender, RoutedEventArgs e) { _annotationTool = AnnotationKind.Rect; UpdateToolButtonStyles(); ImageStage.Cursor = Cursors.Cross; }
    private void OnSelectTextClick(object sender, RoutedEventArgs e) { _annotationTool = AnnotationKind.Text; UpdateToolButtonStyles(); ImageStage.Cursor = Cursors.IBeam; }

    private void OnSelectBlackoutClick(object sender, RoutedEventArgs e) { _redactionTool = RedactionKind.Blackout; UpdateToolButtonStyles(); }
    private void OnSelectPixelateClick(object sender, RoutedEventArgs e) { _redactionTool = RedactionKind.Pixelate; UpdateToolButtonStyles(); }
    private void OnSelectBlurClick(object sender, RoutedEventArgs e) { _redactionTool = RedactionKind.Blur; UpdateToolButtonStyles(); }

    // =========================================================================
    // STAGE LAYOUT & LIVE RENDERING
    // =========================================================================
    private void OnStageContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitStageToContainer();
        RedrawOverlays();
    }

    /// <summary>
    /// Shrinks or enlarges ImageStage (and all 3 overlay canvases) to fit neatly inside the window
    /// without ever stretching or squishing the photo's real proportions!
    /// </summary>
    private void FitStageToContainer()
    {
        if (_orientedPreview == null) return;
        double availW = Math.Max(80, StageContainer.ActualWidth - 28);
        double availH = Math.Max(80, StageContainer.ActualHeight - 28);
        double imgW = _orientedPreview.PixelWidth;
        double imgH = _orientedPreview.PixelHeight;

        double scale = Math.Min(availW / imgW, availH / imgH);
        double stageW = Math.Max(40, Math.Round(imgW * scale));
        double stageH = Math.Max(40, Math.Round(imgH * scale));

        ImageStage.Width = stageW;
        ImageStage.Height = stageH;
        AnnotationCanvas.Width = stageW;
        AnnotationCanvas.Height = stageH;
        CropOverlayCanvas.Width = stageW;
        CropOverlayCanvas.Height = stageH;
        InlineTextCanvas.Width = stageW;
        InlineTextCanvas.Height = stageH;
    }

    /// <summary>Applies current color sliders and permanent pixel redactions onto the live preview image.</summary>
    private void RefreshRenderedPreview()
    {
        if (_orientedPreview == null) return;
        var adj = ReadAdjustments();
        PreviewImage.Source = PhotoEditProcessor.ApplyAdjustmentsAndRedactions(_orientedPreview, adj, _redactions);
        RedrawOverlays();
    }

    private PhotoAdjustments ReadAdjustments() => new(
        Brightness: BrightnessSlider.Value,
        Contrast: ContrastSlider.Value,
        Saturation: SaturationSlider.Value,
        Gamma: GammaSlider.Value,
        Warmth: WarmthSlider.Value,
        Grayscale: GrayscaleCheck.IsChecked == true);

    private void OnAdjustSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        BrightnessVal.Text = $"{BrightnessSlider.Value:0}";
        ContrastVal.Text = $"{ContrastSlider.Value:0}";
        SaturationVal.Text = $"{SaturationSlider.Value:0}";
        GammaVal.Text = $"{GammaSlider.Value:0.00}";
        WarmthVal.Text = $"{WarmthSlider.Value:0}";

        // Restart the 25ms countdown so fast slider drags don't queue up dozens of redraws
        _adjustDebounce.Stop();
        _adjustDebounce.Start();
    }

    private void OnGrayscaleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshRenderedPreview();
    }

    private void OnResetAdjustClick(object sender, RoutedEventArgs e)
    {
        BrightnessSlider.Value = 0;
        ContrastSlider.Value = 0;
        SaturationSlider.Value = 0;
        GammaSlider.Value = 1.0;
        WarmthSlider.Value = 0;
        GrayscaleCheck.IsChecked = false;
        RefreshRenderedPreview();
    }

    private void OnStrokeSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        StrokeSizeVal.Text = StrokeSizeSlider.Value switch
        {
            <= 2 => "Thin",
            <= 5 => "Medium",
            <= 8 => "Thick",
            _    => "Bold"
        };
    }

    private void OnRedactStrengthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        RedactStrengthVal.Text = RedactStrengthSlider.Value switch
        {
            1 => "Light",
            2 => "Mild",
            3 => "Medium",
            4 => "Strong",
            _ => "Heavy"
        };
    }

    // =========================================================================
    // TRANSFORMS (ROTATE & FLIP)
    // When you rotate or flip the photo, we ALSO rotate/flip your existing crop
    // box, annotations, and redactions so everything stays glued to the right spots!
    // =========================================================================
    private void ApplyTransformOp(ImageTransformOp op)
    {
        if (_rawPreview == null) return;
        CommitInlineTextIfOpen();

        _transforms.Add(op);
        // Rotating 90 degrees swaps width and height!
        if (op is ImageTransformOp.Rotate90Cw or ImageTransformOp.Rotate90Ccw)
            (_origPixelWidth, _origPixelHeight) = (_origPixelHeight, _origPixelWidth);

        _cropNorm = PhotoEditProcessor.TransformNormalizedRect(_cropNorm, op);

        _annotations = _annotations.Select(a => a with
        {
            NormalizedPoints = a.NormalizedPoints.Select(p => PhotoEditProcessor.TransformNormalizedPoint(p, op)).ToList()
        }).ToList();

        _redactions = _redactions.Select(r => r with
        {
            NormalizedRect = PhotoEditProcessor.TransformNormalizedRect(r.NormalizedRect, op)
        }).ToList();

        _orientedPreview = PhotoEditProcessor.ApplyTransforms(_rawPreview, _transforms);
        FitStageToContainer();
        RefreshRenderedPreview();
        UpdateCropDimensionsReadout();
    }

    private void OnRotateLeftClick(object sender, RoutedEventArgs e) => ApplyTransformOp(ImageTransformOp.Rotate90Ccw);
    private void OnRotateRightClick(object sender, RoutedEventArgs e) => ApplyTransformOp(ImageTransformOp.Rotate90Cw);
    private void OnFlipHClick(object sender, RoutedEventArgs e) => ApplyTransformOp(ImageTransformOp.FlipH);
    private void OnFlipVClick(object sender, RoutedEventArgs e) => ApplyTransformOp(ImageTransformOp.FlipV);

    private void OnAspectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _orientedPreview == null) return;
        string tag = (AspectCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "free";
        _lockedAspect = tag switch
        {
            "1:1"  => 1.0,
            "4:3"  => 4.0 / 3.0,
            "16:9" => 16.0 / 9.0,
            "3:2"  => 3.0 / 2.0,
            "9:16" => 9.0 / 16.0,
            _      => null
        };

        if (_lockedAspect.HasValue)
        {
            FitCropToAspect(_lockedAspect.Value);
            RedrawOverlays();
            UpdateCropDimensionsReadout();
        }
    }

    /// <summary>Reshapes the current crop box around its center to match a locked ratio like 1:1 or 16:9.</summary>
    private void FitCropToAspect(double targetAspect)
    {
        if (_orientedPreview == null) return;
        double imgAspect = (double)_orientedPreview.PixelWidth / _orientedPreview.PixelHeight;
        double normAspect = targetAspect / imgAspect; // Converts pixel ratio into normalized (0..1) width/height ratio

        double cx = _cropNorm.X + _cropNorm.Width / 2.0;
        double cy = _cropNorm.Y + _cropNorm.Height / 2.0;
        double w = _cropNorm.Width;
        double h = w / normAspect;

        if (h > 1.0)
        {
            h = 1.0;
            w = h * normAspect;
        }
        if (w > 1.0)
        {
            w = 1.0;
            h = w / normAspect;
        }

        double x = Math.Clamp(cx - w / 2.0, 0, 1.0 - w);
        double y = Math.Clamp(cy - h / 2.0, 0, 1.0 - h);
        _cropNorm = new Rect(x, y, w, h);
    }

    private void OnResetCropClick(object sender, RoutedEventArgs e)
    {
        AspectCombo.SelectedIndex = 0;
        _lockedAspect = null;
        _cropNorm = new Rect(0, 0, 1, 1);
        RedrawOverlays();
        UpdateCropDimensionsReadout();
    }

    /// <summary>Updates the green "Output: W x H px" box by scaling our percentage crop against the original full-res size.</summary>
    private void UpdateCropDimensionsReadout()
    {
        int outW = Math.Max(1, (int)Math.Round(_cropNorm.Width * _origPixelWidth));
        int outH = Math.Max(1, (int)Math.Round(_cropNorm.Height * _origPixelHeight));
        CropDimsText.Text = $"Output: {outW} x {outH} px";
        FooterStatusText.Text = $"{Path.GetFileName(_imagePath)}  |  {outW} x {outH} px";
    }

    // =========================================================================
    // STAGE MOUSE INTERACTION (CROP / ANNOTATE / REDACT)
    // =========================================================================

    /// <summary>Converts a mouse pixel coordinate on ImageStage into a 0.0..1.0 percentage coordinate.</summary>
    private Point ToNormalized(Point stagePos)
    {
        double w = double.IsNaN(ImageStage.Width) ? 1 : Math.Max(1, ImageStage.Width);
        double h = double.IsNaN(ImageStage.Height) ? 1 : Math.Max(1, ImageStage.Height);
        return new Point(Math.Clamp(stagePos.X / w, 0, 1), Math.Clamp(stagePos.Y / h, 0, 1));
    }

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_orientedPreview == null) return;
        // Let clicks inside an open inline TextBox behave normally (moving the text cursor)
        if (_inlineTextBox != null && ReferenceEquals(e.OriginalSource, _inlineTextBox)) return;
        CommitInlineTextIfOpen();

        var pos = e.GetPosition(ImageStage);
        var norm = ToNormalized(pos);

        if (_activeTab == PhotoEditTab.Crop)
        {
            _cropHandle = HitTestCropHandle(pos);
            _dragStartNorm = norm;
            _cropAtDragStart = _cropNorm;
            _isDragging = true;
            ImageStage.CaptureMouse(); // Keeps receiving mouse moves even if your cursor drifts past the image edge
            return;
        }

        if (_activeTab == PhotoEditTab.Annotate)
        {
            if (_annotationTool == AnnotationKind.Text)
            {
                OpenInlineTextInput(pos, norm);
                return;
            }

            _isDragging = true;
            _dragStartNorm = norm;
            _drawEndNorm = norm;
            _activePenPoints = _annotationTool == AnnotationKind.Pen ? [norm] : null;
            ImageStage.CaptureMouse();
            RedrawOverlays();
            return;
        }

        if (_activeTab == PhotoEditTab.Redact)
        {
            _isDragging = true;
            _dragStartNorm = norm;
            _drawEndNorm = norm;
            ImageStage.CaptureMouse();
            RedrawOverlays();
        }
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (_orientedPreview == null) return;
        var pos = e.GetPosition(ImageStage);

        // When hovering (not dragging) in Crop mode, swap the cursor to resize arrows over edges/corners
        if (!_isDragging)
        {
            if (_activeTab == PhotoEditTab.Crop)
            {
                ImageStage.Cursor = HitTestCropHandle(pos) switch
                {
                    CropDragHandle.NW or CropDragHandle.SE => Cursors.SizeNWSE,
                    CropDragHandle.NE or CropDragHandle.SW => Cursors.SizeNESW,
                    CropDragHandle.N or CropDragHandle.S   => Cursors.SizeNS,
                    CropDragHandle.E or CropDragHandle.W   => Cursors.SizeWE,
                    CropDragHandle.Move                    => Cursors.SizeAll,
                    _                                      => Cursors.Cross
                };
            }
            return;
        }

        var norm = ToNormalized(pos);

        if (_activeTab == PhotoEditTab.Crop)
        {
            UpdateCropDrag(norm);
            RedrawOverlays();
            UpdateCropDimensionsReadout();
        }
        else if (_activeTab == PhotoEditTab.Annotate)
        {
            _drawEndNorm = norm;
            // Only record a new freehand Pen point once the mouse moves a tiny distance (keeps strokes smooth & lightweight)
            if (_annotationTool == AnnotationKind.Pen && _activePenPoints != null)
            {
                var last = _activePenPoints[^1];
                if ((norm - last).Length > 0.003)
                    _activePenPoints.Add(norm);
            }
            RedrawOverlays();
        }
        else if (_activeTab == PhotoEditTab.Redact)
        {
            _drawEndNorm = norm;
            RedrawOverlays();
        }
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (ImageStage.IsMouseCaptured) ImageStage.ReleaseMouseCapture();

        if (_activeTab == PhotoEditTab.Annotate)
        {
            double relSize = 0.002 + StrokeSizeSlider.Value * 0.0012;
            if (_annotationTool == AnnotationKind.Pen && _activePenPoints is { Count: >= 2 })
            {
                PushUndo();
                _annotations.Add(new PhotoAnnotation(AnnotationKind.Pen, _selectedColorHex, relSize, _activePenPoints.ToList()));
            }
            else if (_annotationTool is AnnotationKind.Arrow or AnnotationKind.Rect && (_drawEndNorm - _dragStartNorm).Length > 0.01)
            {
                PushUndo();
                _annotations.Add(new PhotoAnnotation(_annotationTool, _selectedColorHex, relSize, [_dragStartNorm, _drawEndNorm]));
            }
            _activePenPoints = null;
            RedrawOverlays();
        }
        else if (_activeTab == PhotoEditTab.Redact)
        {
            var r = MakeNormalizedRect(_dragStartNorm, _drawEndNorm);
            if (r.Width > 0.01 && r.Height > 0.01)
            {
                PushUndo();
                double strength = 0.012 + RedactStrengthSlider.Value * 0.007;
                _redactions.Add(new PhotoRedaction(_redactionTool, r, strength));
                RefreshRenderedPreview();
            }
            else
            {
                RedrawOverlays();
            }
        }
    }

    private void OnStageLostCapture(object sender, MouseEventArgs e)
    {
        _isDragging = false;
        _activePenPoints = null;
        RedrawOverlays();
    }

    /// <summary>
    /// Checks if the mouse pointer is within 12 pixels of a crop corner, edge, inside the box (Move),
    /// or outside the box (start drawing a brand-new crop box).
    /// </summary>
    private CropDragHandle HitTestCropHandle(Point pos)
    {
        double w = ImageStage.Width;
        double h = ImageStage.Height;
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

    /// <summary>Moves or resizes the normalized crop rectangle while keeping it inside 0..1 bounds and honoring any locked aspect ratio.</summary>
    private void UpdateCropDrag(Point norm)
    {
        const double minSpan = 0.04; // Crop box can never collapse smaller than 4% of the image
        double dx = norm.X - _dragStartNorm.X;
        double dy = norm.Y - _dragStartNorm.Y;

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
            l = Math.Min(_dragStartNorm.X, norm.X);
            t = Math.Min(_dragStartNorm.Y, norm.Y);
            r = Math.Max(_dragStartNorm.X, norm.X);
            b = Math.Max(_dragStartNorm.Y, norm.Y);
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

        if (_lockedAspect.HasValue && _orientedPreview != null)
        {
            double imgAspect = (double)_orientedPreview.PixelWidth / _orientedPreview.PixelHeight;
            double normAspect = _lockedAspect.Value / imgAspect;
            ch = cw / normAspect;
            if (t + ch > 1.0)
            {
                ch = 1.0 - t;
                cw = ch * normAspect;
            }
            if (l + cw > 1.0)
            {
                cw = 1.0 - l;
                ch = cw / normAspect;
            }
        }

        _cropNorm = new Rect(
            Math.Clamp(l, 0, 1.0 - minSpan),
            Math.Clamp(t, 0, 1.0 - minSpan),
            Math.Clamp(cw, minSpan, 1.0 - Math.Clamp(l, 0, 1.0 - minSpan)),
            Math.Clamp(ch, minSpan, 1.0 - Math.Clamp(t, 0, 1.0 - minSpan)));
    }

    // =========================================================================
    // INLINE TEXT INPUT
    // Pops up a floating dark text box right where you clicked on the photo!
    // Press Enter (or click elsewhere) to stamp the label; press Esc to cancel.
    // =========================================================================
    private void OpenInlineTextInput(Point stagePos, Point normPos)
    {
        InlineTextCanvas.Children.Clear();
        _inlineTextNorm = normPos;

        _inlineTextBox = new TextBox
        {
            MinWidth = 110,
            Padding = new Thickness(6, 3, 6, 3),
            Background = new SolidColorBrush(Color.FromArgb(235, 14, 17, 23)),
            Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString(_selectedColorHex)!,
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
            BorderThickness = new Thickness(1.5),
            FontFamily = new FontFamily("Segoe UI"),
            FontWeight = FontWeights.Bold,
            FontSize = 14
        };

        _inlineTextBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitInlineTextIfOpen();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                InlineTextCanvas.Children.Clear();
                _inlineTextBox = null;
                e.Handled = true;
            }
        };

        Canvas.SetLeft(_inlineTextBox, Math.Clamp(stagePos.X, 4, Math.Max(4, ImageStage.Width - 130)));
        Canvas.SetTop(_inlineTextBox, Math.Clamp(stagePos.Y, 4, Math.Max(4, ImageStage.Height - 34)));
        InlineTextCanvas.Children.Add(_inlineTextBox);
        _inlineTextBox.Focus();
    }

    private void CommitInlineTextIfOpen()
    {
        if (_inlineTextBox == null) return;
        string text = _inlineTextBox.Text.Trim();
        InlineTextCanvas.Children.Clear();
        _inlineTextBox = null;

        if (!string.IsNullOrEmpty(text))
        {
            PushUndo();
            double relSize = 0.002 + StrokeSizeSlider.Value * 0.0012;
            _annotations.Add(new PhotoAnnotation(AnnotationKind.Text, _selectedColorHex, relSize, [_inlineTextNorm], text));
            RedrawOverlays();
        }
    }

    // =========================================================================
    // OVERLAY RENDERING (ANNOTATIONS + CROP MASK + LIVE DRAG PREVIEW)
    // =========================================================================
    private void RedrawOverlays()
    {
        AnnotationCanvas.Children.Clear();
        CropOverlayCanvas.Children.Clear();

        double w = ImageStage.Width;
        double h = ImageStage.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 1 || h <= 1) return;

        double minDim = Math.Min(w, h);

        // 1. Committed Annotations
        foreach (var ann in _annotations)
            DrawAnnotationOnCanvas(ann, w, h, minDim);

        // 2. Active in-progress drawing preview (while left mouse button is still held down)
        if (_isDragging && _activeTab == PhotoEditTab.Annotate)
        {
            double relSize = 0.002 + StrokeSizeSlider.Value * 0.0012;
            if (_annotationTool == AnnotationKind.Pen && _activePenPoints is { Count: >= 2 })
                DrawAnnotationOnCanvas(new PhotoAnnotation(AnnotationKind.Pen, _selectedColorHex, relSize, _activePenPoints), w, h, minDim);
            else if (_annotationTool is AnnotationKind.Arrow or AnnotationKind.Rect)
                DrawAnnotationOnCanvas(new PhotoAnnotation(_annotationTool, _selectedColorHex, relSize, [_dragStartNorm, _drawEndNorm]), w, h, minDim);
        }
        else if (_isDragging && _activeTab == PhotoEditTab.Redact)
        {
            var r = MakeNormalizedRect(_dragStartNorm, _drawEndNorm);
            var box = new Rectangle
            {
                Width = r.Width * w,
                Height = r.Height * h,
                Stroke = new SolidColorBrush(Color.FromRgb(255, 138, 43)),
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Fill = new SolidColorBrush(Color.FromArgb(65, 255, 138, 43))
            };
            Canvas.SetLeft(box, r.X * w);
            Canvas.SetTop(box, r.Y * h);
            AnnotationCanvas.Children.Add(box);
        }

        // 3. Crop Mask & Handles (darkens the 4 regions outside the crop box + draws rule-of-thirds & 8 handles)
        double cx = _cropNorm.X * w;
        double cy = _cropNorm.Y * h;
        double cw = _cropNorm.Width * w;
        double ch = _cropNorm.Height * h;

        bool hasCrop = _cropNorm.X > 0.001 || _cropNorm.Y > 0.001 || _cropNorm.Width < 0.999 || _cropNorm.Height < 0.999;

        if (_activeTab == PhotoEditTab.Crop)
        {
            var dimBrush = new SolidColorBrush(Color.FromArgb(145, 10, 12, 18));
            AddMaskRect(0, 0, w, cy, dimBrush);
            AddMaskRect(0, cy + ch, w, Math.Max(0, h - (cy + ch)), dimBrush);
            AddMaskRect(0, cy, cx, ch, dimBrush);
            AddMaskRect(cx + cw, cy, Math.Max(0, w - (cx + cw)), ch, dimBrush);

            // Rule-of-thirds composition guide lines (2 vertical + 2 horizontal)
            var gridBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255));
            for (int k = 1; k <= 2; k++)
            {
                CropOverlayCanvas.Children.Add(new Line { X1 = cx + cw * k / 3.0, X2 = cx + cw * k / 3.0, Y1 = cy, Y2 = cy + ch, Stroke = gridBrush, StrokeThickness = 1 });
                CropOverlayCanvas.Children.Add(new Line { X1 = cx, X2 = cx + cw, Y1 = cy + ch * k / 3.0, Y2 = cy + ch * k / 3.0, Stroke = gridBrush, StrokeThickness = 1 });
            }

            // Active crop border
            var frame = new Rectangle
            {
                Width = cw,
                Height = ch,
                Stroke = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                StrokeThickness = 2
            };
            Canvas.SetLeft(frame, cx);
            Canvas.SetTop(frame, cy);
            CropOverlayCanvas.Children.Add(frame);

            // 8 Grab Handles (4 corners + 4 edge midpoints)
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
                    Width = 9,
                    Height = 9,
                    Fill = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                    Stroke = new SolidColorBrush(Color.FromRgb(11, 13, 18)),
                    StrokeThickness = 1.5
                };
                Canvas.SetLeft(dot, hp.X - 4.5);
                Canvas.SetTop(dot, hp.Y - 4.5);
                CropOverlayCanvas.Children.Add(dot);
            }
        }
        else if (hasCrop)
        {
            // Subtle dashed crop boundary reminder while working on Adjust / Annotate / Redact tabs
            var outline = new Rectangle
            {
                Width = cw,
                Height = ch,
                Stroke = new SolidColorBrush(Color.FromArgb(140, 64, 196, 214)),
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

    /// <summary>Paints one Pen stroke, Box, Arrow (with 2 angled tip wings), or dark-pill Text badge onto AnnotationCanvas.</summary>
    private void DrawAnnotationOnCanvas(PhotoAnnotation ann, double w, double h, double minDim)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(ann.ColorHex)!;
        double thickness = Math.Max(2.0, ann.RelativeSize * minDim);

        if (ann.Kind == AnnotationKind.Pen && ann.NormalizedPoints.Count >= 2)
        {
            var poly = new Polyline
            {
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            foreach (var p in ann.NormalizedPoints)
                poly.Points.Add(new Point(p.X * w, p.Y * h));
            AnnotationCanvas.Children.Add(poly);
        }
        else if (ann.Kind == AnnotationKind.Rect && ann.NormalizedPoints.Count >= 2)
        {
            var r = MakeNormalizedRect(ann.NormalizedPoints[0], ann.NormalizedPoints[^1]);
            var rect = new Rectangle
            {
                Width = r.Width * w,
                Height = r.Height * h,
                Stroke = brush,
                StrokeThickness = thickness
            };
            Canvas.SetLeft(rect, r.X * w);
            Canvas.SetTop(rect, r.Y * h);
            AnnotationCanvas.Children.Add(rect);
        }
        else if (ann.Kind == AnnotationKind.Arrow && ann.NormalizedPoints.Count >= 2)
        {
            var p1 = new Point(ann.NormalizedPoints[0].X * w, ann.NormalizedPoints[0].Y * h);
            var p2 = new Point(ann.NormalizedPoints[^1].X * w, ann.NormalizedPoints[^1].Y * h);
            AnnotationCanvas.Children.Add(new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                Stroke = brush, StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });

            // Compute two arrowhead wings rotated +/- ~28 degrees backward from the tip (p2)
            var vec = p2 - p1;
            if (vec.Length > 1.0)
            {
                vec.Normalize();
                double headLen = Math.Max(10.0, thickness * 4.2);
                double angle = Math.PI / 6.5;
                double cos = Math.Cos(angle), sin = Math.Sin(angle);
                var left = new Vector((-vec.X) * cos - (-vec.Y) * sin, (-vec.X) * sin + (-vec.Y) * cos) * headLen;
                var right = new Vector((-vec.X) * cos + (-vec.Y) * sin, -(-vec.X) * sin + (-vec.Y) * cos) * headLen;

                AnnotationCanvas.Children.Add(new Line { X1 = p2.X, Y1 = p2.Y, X2 = p2.X + left.X, Y2 = p2.Y + left.Y, Stroke = brush, StrokeThickness = thickness, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                AnnotationCanvas.Children.Add(new Line { X1 = p2.X, Y1 = p2.Y, X2 = p2.X + right.X, Y2 = p2.Y + right.Y, Stroke = brush, StrokeThickness = thickness, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            }
        }
        else if (ann.Kind == AnnotationKind.Text && ann.NormalizedPoints.Count >= 1 && !string.IsNullOrWhiteSpace(ann.Text))
        {
            double fontSize = Math.Max(12.0, ann.RelativeSize * minDim * 4.5);
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 14, 17, 23)),
                CornerRadius = new CornerRadius(Math.Max(3, fontSize * 0.2)),
                Padding = new Thickness(fontSize * 0.35, fontSize * 0.18, fontSize * 0.35, fontSize * 0.18),
                Child = new TextBlock
                {
                    Text = ann.Text,
                    Foreground = brush,
                    FontFamily = new FontFamily("Segoe UI"),
                    FontWeight = FontWeights.Bold,
                    FontSize = fontSize
                }
            };
            Canvas.SetLeft(pill, ann.NormalizedPoints[0].X * w - fontSize * 0.35);
            Canvas.SetTop(pill, ann.NormalizedPoints[0].Y * h - fontSize * 0.18);
            AnnotationCanvas.Children.Add(pill);
        }
    }

    private static Rect MakeNormalizedRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        return new Rect(x, y, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }

    // =========================================================================
    // UNDO / REDO / CLEAR / SAVE
    // =========================================================================
    private void PushUndo()
    {
        _undoStack.Push(new UndoSnapshot(_annotations.ToList(), _redactions.ToList()));
        _redoStack.Clear(); // Doing a brand-new edit wipes out any old "future" Redo branch
        UpdateUndoButtons();
    }

    private void UpdateUndoButtons()
    {
        UndoBtn.IsEnabled = _undoStack.Count > 0;
        RedoBtn.IsEnabled = _redoStack.Count > 0;
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(new UndoSnapshot(_annotations.ToList(), _redactions.ToList()));
        var prev = _undoStack.Pop();
        _annotations = prev.Annotations;
        _redactions = prev.Redactions;
        UpdateUndoButtons();
        RefreshRenderedPreview();
    }

    private void OnRedoClick(object sender, RoutedEventArgs e)
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(new UndoSnapshot(_annotations.ToList(), _redactions.ToList()));
        var next = _redoStack.Pop();
        _annotations = next.Annotations;
        _redactions = next.Redactions;
        UpdateUndoButtons();
        RefreshRenderedPreview();
    }

    private void OnClearAnnotationsClick(object sender, RoutedEventArgs e)
    {
        if (_annotations.Count == 0) return;
        PushUndo();
        _annotations.Clear();
        RedrawOverlays();
    }

    private void OnClearRedactionsClick(object sender, RoutedEventArgs e)
    {
        if (_redactions.Count == 0) return;
        PushUndo();
        _redactions.Clear();
        RefreshRenderedPreview();
    }

    /// <summary>Supports familiar Ctrl+Z (Undo) and Ctrl+Y (Redo) keyboard shortcuts anywhere in Photo Studio.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            OnUndoClick(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            OnRedoClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        CommitInlineTextIfOpen();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}