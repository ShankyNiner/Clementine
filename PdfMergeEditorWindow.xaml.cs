// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// PdfMergeEditorWindow.xaml.cs is the brain behind our 3-in-1 visual PDF & Image
// Page Organizer.
//
//   1. Renders Page Thumbnails in a Temp Folder:
//
//        - For PDFs:
//			  Quietly asks Ghostscript to draw every page as a 96-DPI PNG
//            into a temporary folder (and deletes that temp folder on Close!).
//        - For Images (Build PDF):
//			  Decodes them natively or via ImageMagick.
//
//   2. Five Ways to Reorder & Edit Pages:
//
//        - Drag a card onto another card's middle -> SWAP places.
//        - Drag a card onto the gap between cards -> INSERT between. 
//            - With curtain shift AND automatic horizontal edge-scrolling
//              when you have tons of pages.
//        - Type a new page number right inside the card's little number box.
//        - Click "×" / "+" to Omit or Re-include pages.
//        - Add orange Split markers in Split Mode to chop one PDF into
//          multiple PDF files.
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
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Clementine;

/// <summary>Identifies one exact page inside a source PDF (1-based page number, e.g. Page 1, Page 2).</summary>
public sealed record PdfPageSpec(string SourceFile, int PageNumber);

public partial class PdfMergeEditorWindow : Window
{
    private enum DropMode { None, Swap, Insert }

    /// <summary>Holds one page card's source file, page number, rendered preview bitmap, and Included/Omitted switch.</summary>
    private sealed class PageItem
    {
        public required string SourceFile { get; init; }
        public required int SourcePageNumber { get; init; }
        public required BitmapImage Preview { get; init; }
        public bool Included { get; set; } = true;
    }

    /// <summary>Links a PageItem to its visual Border card and animated horizontal TranslateTransform.</summary>
    private sealed class CardVisual
    {
        public required PageItem Item { get; init; }
        public required Border Element { get; init; }
        public required TranslateTransform Transform { get; init; }
    }

    // Horizontal filmstrip card measurements & smooth-shift animation settings
    private const double CardWidth = 114;
    private const double CardHeight = 148;
    private const double CardGap = 14;
    private const double TrayPad = 20;
    private const double CurtainSpread = 14;
    private const int HoverDwellMs = 160;

    private static readonly Duration ShiftDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly IEasingFunction ShiftEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly string[] _inputFiles;
    private readonly AppSettings _settings;
    private readonly bool _isImageMode;                  // True when building a PDF from multiple photos
    private readonly bool _isSplitMode;                  // True when organizing/splitting 1 PDF into multiple PDFs
    private readonly HashSet<int> _splitAfter = new();   // Stores card indexes that have an orange scissor cut AFTER them
    private readonly string _tempDir;                    // Temporary folder holding rendered page PNG previews
    private readonly CancellationTokenSource _renderCts = new(); // Stops Ghostscript immediately if user closes early
    private readonly DispatcherTimer _hoverDwellTimer;
    private List<PageItem> _pages = new();
    private readonly List<CardVisual> _cards = new();

    private int _selectedIndex = -1;

    // Active drag tracking state
    private int _pressedIndex = -1;
    private Point _pressPoint;
    private Point _ghostOffset;
    private bool _isDragging;
    private List<PageItem> _baseOrder = new();
    private List<PageItem> _previewOrder = new();
    private Border? _ghostElement;
    private Border? _ghostSwapBadge;

    // Committed (animated) vs. pending (waiting 160ms) drop target
    private DropMode _activeMode = DropMode.None;
    private int _activeTarget = -1;
    private DropMode _pendingMode = DropMode.None;
    private int _pendingTarget = -1;

    private PdfMergeEditorWindow(string[] inputFiles, AppSettings settings, bool isImageMode, bool isSplitMode = false)
    {
        InitializeComponent();
        _inputFiles = inputFiles;
        _settings = settings;
        _isImageMode = isImageMode;
        _isSplitMode = isSplitMode;
        _tempDir = Path.Combine(Path.GetTempPath(), $"clementine_pdfprev_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _hoverDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverDwellMs) };
        _hoverDwellTimer.Tick += OnTrayHoverDwellTick;

        // Customize titles and visible buttons for whichever of the 3 studio modes was opened
        if (_isImageMode)
        {
            Title = "Clementine — Build PDF from Images";
            HeaderTitleText.Text = "BUILD PDF & PAGE ORDER";
            MergeBtn.Content = "Build PDF";
        }
        else if (_isSplitMode)
        {
            Title = "Clementine — Split & Organize PDF";
            HeaderTitleText.Text = "PDF SPLIT & ORGANIZE";
            MergeBtn.Content = "Export Split PDFs";
            SplitHereBtn.Visibility = Visibility.Visible;
            SplitAllBtn.Visibility = Visibility.Visible;
            ClearSplitsBtn.Visibility = Visibility.Visible;
        }

        Loaded += async (_, _) => await RenderAllPagesAsync();
        Closed += (_, _) => Cleanup();
    }

    // -------------------------------------------------------------------------
    // THREE STATIC ENTRY POINTS (ONE FOR EACH MODE)
    // -------------------------------------------------------------------------

    /// <summary>Mode 1: Merge multiple PDFs -> returns one flat ordered list of included pages.</summary>
    public static IReadOnlyList<PdfPageSpec>? ShowEditor(string[] pdfFiles, AppSettings settings)
    {
        var win = new PdfMergeEditorWindow(pdfFiles, settings, isImageMode: false);
        if (win.ShowDialog() == true)
        {
            return win._pages
                .Where(p => p.Included)
                .Select(p => new PdfPageSpec(p.SourceFile, p.SourcePageNumber))
                .ToList();
        }
        return null;
    }

    /// <summary>Mode 2: Build PDF from Images -> returns the ordered array of included image paths.</summary>
    public static string[]? ShowImagePdfEditor(string[] imageFiles, AppSettings settings)
    {
        var win = new PdfMergeEditorWindow(imageFiles, settings, isImageMode: true);
        if (win.ShowDialog() == true)
        {
            return win._pages
                .Where(p => p.Included)
                .Select(p => p.SourceFile)
                .ToArray();
        }
        return null;
    }

    /// <summary>
    /// Mode 3: Split &amp; Organize PDF -> slices the included pages wherever an orange split marker
    /// sits in _splitAfter, returning a list of page groups (1 output PDF per group!).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<PdfPageSpec>>? ShowSplitEditor(string pdfFile, AppSettings settings)
    {
        var win = new PdfMergeEditorWindow([pdfFile], settings, isImageMode: false, isSplitMode: true);
        if (win.ShowDialog() == true)
        {
            var groups = new List<IReadOnlyList<PdfPageSpec>>();
            var current = new List<PdfPageSpec>();

            for (int i = 0; i < win._pages.Count; i++)
            {
                var p = win._pages[i];
                if (p.Included)
                {
                    current.Add(new PdfPageSpec(p.SourceFile, p.SourcePageNumber));
                }

                // Reached an orange scissor cut line -> close out this PDF part and start a new bucket!
                if (win._splitAfter.Contains(i) && current.Count > 0)
                {
                    groups.Add(current);
                    current = new List<PdfPageSpec>();
                }
            }

            if (current.Count > 0)
            {
                groups.Add(current);
            }

            return groups.Count > 0 ? groups : null;
        }
        return null;
    }

    // =========================================================================
    // BACKGROUND THUMBNAIL RENDERING (IMAGES OR GHOSTSCRIPT PDF PAGES)
    // =========================================================================
    private async Task RenderAllPagesAsync()
    {
        try
        {
            if (_isImageMode) await LoadImagePreviewsAsync();
            else await LoadPdfPreviewsAsync();

            if (_pages.Count > 0)
            {
                _selectedIndex = 0;
                StatusBadge.Text = "Ready";
                StatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));
                RebuildTray();
                UpdateLargePreview();
            }
            else
            {
                StatusBadge.Text = "No pages could be rendered.";
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Loads 900px previews for each dropped image (falling back to ImageMagick for HEIC/WebP/SVG).</summary>
    private async Task LoadImagePreviewsAsync()
    {
        var magick = EngineLocator.Find(EngineKind.ImageMagick);

        for (int i = 0; i < _inputFiles.Length; i++)
        {
            _renderCts.Token.ThrowIfCancellationRequested();
            string imgPath = _inputFiles[i];
            StatusBadge.Text = $"Loading {Path.GetFileName(imgPath)} ({i + 1}/{_inputFiles.Length})...";

            BitmapImage? bmp = LoadBitmap(imgPath, decodeWidth: 900);

            if (bmp == null && magick != null)
            {
                string tempPng = Path.Combine(_tempDir, $"img_{i:D4}.png");
                var res = await ProcessRunner.RunAsync(
                    magick,
                    [imgPath, "-auto-orient", "-thumbnail", "900x900>", tempPng],
                    _settings,
                    _renderCts.Token);

                if (res.ExitCode == 0 && File.Exists(tempPng))
                    bmp = LoadBitmap(tempPng);
            }

            if (bmp != null)
            {
                _pages.Add(new PageItem
                {
                    SourceFile = imgPath,
                    SourcePageNumber = 1,
                    Preview = bmp,
                    Included = true
                });
            }
        }
    }

    /// <summary>Uses Ghostscript at 96 DPI to render every page of every dropped PDF into PNG preview thumbnails.</summary>
    private async Task LoadPdfPreviewsAsync()
    {
        var gs = EngineLocator.Find(EngineKind.Ghostscript);
        if (gs == null)
        {
            StatusBadge.Text = "Ghostscript missing in engines\\";
            return;
        }

        for (int fIdx = 0; fIdx < _inputFiles.Length; fIdx++)
        {
            _renderCts.Token.ThrowIfCancellationRequested();
            string pdf = _inputFiles[fIdx];
            StatusBadge.Text = $"Rendering {Path.GetFileName(pdf)} ({fIdx + 1}/{_inputFiles.Length})...";

            // "%04d" tells Ghostscript to number pages 0001, 0002, 0003... so alphabetical order = exact page order
            string pattern = Path.Combine(_tempDir, $"f{fIdx:D3}_p%04d.png");
            var args = new[]
            {
                "-q", "-dNOPAUSE", "-dBATCH", "-dSAFER",
                "-sDEVICE=png16m", "-r96",
                $"-sOutputFile={pattern}",
                pdf
            };

            var res = await ProcessRunner.RunAsync(gs, args, _settings, _renderCts.Token);
            if (res.ExitCode != 0) continue;

            var renderedFiles = Directory.GetFiles(_tempDir, $"f{fIdx:D3}_p*.png").OrderBy(p => p).ToList();
            for (int p = 0; p < renderedFiles.Count; p++)
            {
                var bmp = LoadBitmap(renderedFiles[p]);
                if (bmp != null)
                {
                    _pages.Add(new PageItem
                    {
                        SourceFile = pdf,
                        SourcePageNumber = p + 1,
                        Preview = bmp,
                        Included = true
                    });
                }
            }
        }
    }

    // =========================================================================
    // HORIZONTAL PAGE TRAY & INTERACTIVE CARDS
    // =========================================================================
    private static double GetSlotX(int slotIndex) => TrayPad + slotIndex * (CardWidth + CardGap);

    /// <summary>Rebuilds the bottom horizontal filmstrip of page cards, divider/split lines, and footer summary.</summary>
    private void RebuildTray()
    {
        TrayCanvas.Children.Clear();
        TrayOverlayCanvas.Children.Clear();
        TrayGhostCanvas.Children.Clear();
        _cards.Clear();

        double totalW = Math.Max(360, TrayPad * 2 + _pages.Count * CardWidth + Math.Max(0, _pages.Count - 1) * CardGap);
        TrayHost.Width = totalW;
        TrayCanvas.Width = totalW;
        TrayOverlayCanvas.Width = totalW;
        TrayGhostCanvas.Width = totalW;

        for (int i = 0; i < _pages.Count; i++)
        {
            int idx = i;
            var page = _pages[i];
            var transform = new TranslateTransform(GetSlotX(idx), 4);
            var card = BuildCardElement(page, idx, transform, isGhost: false);

            card.PreviewMouseLeftButtonDown += (_, e) =>
            {
                // Don't start dragging if the user clicked the tiny position TextBox or the ×/+ Omit button!
                if (IsInsideInteractiveControl(e.OriginalSource as DependencyObject, card)) return;
                _selectedIndex = idx;
                _pressedIndex = idx;
                _pressPoint = e.GetPosition(TrayHost);
                _ghostOffset = e.GetPosition(card);
                UpdateLargePreview();
                HighlightSelectedCard();
            };

            TrayCanvas.Children.Add(card);
            _cards.Add(new CardVisual
            {
                Item = page,
                Element = card,
                Transform = transform
            });
        }

        DrawTrayDividerLines(isDragging: false);

        int includedCount = _pages.Count(p => p.Included);
        if (_isSplitMode)
        {
            int partCount = CountOutputParts();
            SummaryText.Text = $"{includedCount} of {_pages.Count} page(s) -> {partCount} output PDF(s)";
        }
        else
        {
            SummaryText.Text = _isImageMode
                ? $"{includedCount} of {_pages.Count} image(s) included in PDF"
                : $"{includedCount} of {_pages.Count} page(s) included in merge";
        }
        MergeBtn.IsEnabled = includedCount > 0;
    }

    /// <summary>
    /// Builds one 114x148 page card containing:
    ///   - Top bar: editable position number box (type a number + Enter to jump!) &amp; ×/+ Omit toggle button.
    ///   - Middle:  crisp page thumbnail.
    ///   - Bottom:  source filename and original page number.
    /// </summary>
    private Border BuildCardElement(PageItem page, int idx, TranslateTransform? transform, bool isGhost)
    {
        bool isSelected = idx == _selectedIndex;
        var card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            Padding = new Thickness(5),
            Background = new SolidColorBrush(Color.FromRgb(22, 26, 35)),
            BorderBrush = isSelected
                ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
                : new SolidColorBrush(Color.FromRgb(45, 52, 69)),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            CornerRadius = new CornerRadius(6),
            Opacity = page.Included ? 1.0 : 0.38,
            Cursor = Cursors.Hand,
            RenderTransform = transform
        };

        var rootGrid = new Grid();
        var stack = new DockPanel();

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(topBar, Dock.Top);

        var numBox = new TextBox
        {
            Text = (idx + 1).ToString(),
            Width = 34,
            Height = 20,
            Padding = new Thickness(2, 0, 2, 0),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
            Background = new SolidColorBrush(Color.FromRgb(14, 17, 23)),
            Foreground = new SolidColorBrush(Color.FromRgb(232, 236, 242)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(48, 56, 74)),
            ToolTip = "Type a new position number and press Enter"
        };

        // Typing e.g. "1" into page #5's box jumps page #5 straight to the front!
        void CommitRenumber()
        {
            if (int.TryParse(numBox.Text.Trim(), out int target1Based))
            {
                int targetIdx = Math.Clamp(target1Based - 1, 0, _pages.Count - 1);
                if (targetIdx != idx)
                {
                    MovePage(idx, targetIdx);
                    return;
                }
            }
            numBox.Text = (idx + 1).ToString();
        }

        numBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitRenumber();
                e.Handled = true;
            }
        };
        numBox.LostFocus += (_, _) => CommitRenumber();

        // "\u00D7" is a clean multiplication cross (×) for Omit; "+" restores an omitted page
        var omitBtn = new Button
        {
            Content = page.Included ? "\u00D7" : "+",
            Width = 22,
            Height = 20,
            Padding = new Thickness(0),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Background = page.Included
                ? new SolidColorBrush(Color.FromRgb(46, 30, 38))
                : new SolidColorBrush(Color.FromRgb(28, 52, 40)),
            Foreground = page.Included
                ? new SolidColorBrush(Color.FromRgb(247, 178, 189))
                : new SolidColorBrush(Color.FromRgb(158, 206, 106)),
            BorderBrush = Brushes.Transparent,
            ToolTip = page.Included ? "Omit this page" : "Include this page"
        };
        DockPanel.SetDock(omitBtn, Dock.Right);
        omitBtn.Click += (_, e) =>
        {
            e.Handled = true;
            page.Included = !page.Included;
            RebuildTray();
            UpdateLargePreview();
        };

        topBar.Children.Add(omitBtn);
        topBar.Children.Add(numBox);
        stack.Children.Add(topBar);

        var footer = new TextBlock
        {
            Text = _isImageMode
                ? Path.GetFileName(page.SourceFile)
                : $"{Path.GetFileNameWithoutExtension(page.SourceFile)} p.{page.SourcePageNumber}",
            FontSize = 9.5,
            Foreground = new SolidColorBrush(Color.FromRgb(165, 174, 189)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        stack.Children.Add(footer);

        stack.Children.Add(new Image
        {
            Source = page.Preview,
            Stretch = Stretch.Uniform
        });

        rootGrid.Children.Add(stack);

        if (isGhost)
        {
            _ghostSwapBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 15, 17, 22)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "SWAP",
                    Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                    FontFamily = new FontFamily("Consolas"),
                    FontWeight = FontWeights.Bold,
                    FontSize = 12
                }
            };
            rootGrid.Children.Add(_ghostSwapBadge);
        }

        card.Child = rootGrid;
        return card;
    }

    // =========================================================================
    // TRAY DRAG-TO-SWAP & DRAG-TO-INSERT (WITH AUTO EDGE-SCROLL)
    // =========================================================================
    private void OnTrayMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pressedIndex = -1;
            return;
        }

        var pos = e.GetPosition(TrayHost);

        if (!_isDragging)
        {
            if (_pressedIndex < 0) return;
            if (Math.Abs(pos.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            BeginTrayDrag(_pressedIndex, pos);
        }

        UpdateTrayDrag(pos, e.GetPosition(TrayScroll));
    }

    private void BeginTrayDrag(int index, Point pos)
    {
        _isDragging = true;
        _baseOrder = _pages.ToList();
        _previewOrder = _pages.ToList();
        _activeMode = DropMode.None;
        _activeTarget = -1;
        _pendingMode = DropMode.None;
        _pendingTarget = -1;
        _hoverDwellTimer.Stop();

        _cards[index].Element.Opacity = 0.22;

        _ghostElement = BuildCardElement(_pages[index], index, null, isGhost: true);
        _ghostElement.IsHitTestVisible = false;
        _ghostElement.Opacity = 0.92;
        _ghostElement.BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214));
        _ghostElement.BorderThickness = new Thickness(2);
        _ghostElement.Effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Opacity = 0.5,
            BlurRadius = 16,
            ShadowDepth = 5
        };
        Canvas.SetLeft(_ghostElement, pos.X - _ghostOffset.X);
        Canvas.SetTop(_ghostElement, 2);
        TrayGhostCanvas.Children.Add(_ghostElement);

        TrayHost.CaptureMouse();
        DrawTrayDividerLines(isDragging: true);
    }

    private void UpdateTrayDrag(Point hostPos, Point scrollViewportPos)
    {
        if (_ghostElement != null)
        {
            Canvas.SetLeft(_ghostElement, hostPos.X - _ghostOffset.X);
        }

        // Auto-scroll the horizontal tray smoothly when you drag near the left or right 48px edges!
        if (scrollViewportPos.X < 48)
            TrayScroll.ScrollToHorizontalOffset(Math.Max(0, TrayScroll.HorizontalOffset - 12));
        else if (scrollViewportPos.X > TrayScroll.ViewportWidth - 48)
            TrayScroll.ScrollToHorizontalOffset(TrayScroll.HorizontalOffset + 12);

        var (mode, target) = HitTestTray(hostPos.X);
        if (mode == _pendingMode && target == _pendingTarget) return;

        _pendingMode = mode;
        _pendingTarget = target;
        _hoverDwellTimer.Stop();

        if (_pendingMode != _activeMode || _pendingTarget != _activeTarget)
        {
            _hoverDwellTimer.Start();
        }
    }

    private void OnTrayHoverDwellTick(object? sender, EventArgs e)
    {
        _hoverDwellTimer.Stop();
        if (!_isDragging) return;

        _activeMode = _pendingMode;
        _activeTarget = _pendingTarget;
        ApplyLiveTrayPreview();
        DrawTrayDividerLines(isDragging: true);
        UpdateGhostSwapBadge();
    }

    private void UpdateGhostSwapBadge()
    {
        if (_ghostSwapBadge != null)
        {
            _ghostSwapBadge.Visibility = _activeMode == DropMode.Swap
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    /// <summary>Checks whether X lands on a card's left/right 23% Insert zone or its middle 54% Swap zone.</summary>
    private (DropMode Mode, int Target) HitTestTray(double x)
    {
        int n = _baseOrder.Count;
        if (n <= 1) return (DropMode.None, -1);

        double step = CardWidth + CardGap;
        double relX = x - TrayPad;

        if (relX < CardWidth * 0.22)
            return 0 == _pressedIndex || 0 == _pressedIndex + 1 ? (DropMode.None, -1) : (DropMode.Insert, 0);
        if (relX > (n - 1) * step + CardWidth * 0.78)
            return n == _pressedIndex || n == _pressedIndex + 1 ? (DropMode.None, -1) : (DropMode.Insert, n);

        int slot = Math.Clamp((int)Math.Floor(relX / step), 0, n - 1);
        double localX = relX - slot * step;

        if (localX < CardWidth * 0.23)
            return slot == _pressedIndex || slot == _pressedIndex + 1 ? (DropMode.None, -1) : (DropMode.Insert, slot);
        if (localX > CardWidth * 0.77)
            return (slot + 1) == _pressedIndex || (slot + 1) == _pressedIndex + 1 ? (DropMode.None, -1) : (DropMode.Insert, slot + 1);

        return slot == _pressedIndex ? (DropMode.None, -1) : (DropMode.Swap, slot);
    }

    /// <summary>Parts cards left/right like curtains for Insert, or slides the target card over for Swap.</summary>
    private void ApplyLiveTrayPreview()
    {
        var next = _baseOrder.ToList();

        if (_activeMode == DropMode.Swap && _activeTarget >= 0 && _activeTarget < next.Count && _activeTarget != _pressedIndex)
        {
            (next[_pressedIndex], next[_activeTarget]) = (next[_activeTarget], next[_pressedIndex]);
        }
        else if (_activeMode == DropMode.Insert && _activeTarget >= 0 && _activeTarget <= next.Count)
        {
            if (_activeTarget != _pressedIndex && _activeTarget != _pressedIndex + 1)
            {
                var dragged = next[_pressedIndex];
                next.RemoveAt(_pressedIndex);
                int destIdx = _activeTarget > _pressedIndex ? _activeTarget - 1 : _activeTarget;
                next.Insert(destIdx, dragged);
            }
        }

        _previewOrder = next;

        if (_activeMode == DropMode.Insert && _activeTarget >= 0)
        {
            for (int baseSlot = 0; baseSlot < _baseOrder.Count; baseSlot++)
            {
                var card = _cards.First(c => ReferenceEquals(c.Item, _baseOrder[baseSlot]));
                double offset = baseSlot < _activeTarget ? -CurtainSpread : CurtainSpread;
                double targetX = GetSlotX(baseSlot) + offset;
                card.Transform.BeginAnimation(
                    TranslateTransform.XProperty,
                    new DoubleAnimation(targetX, ShiftDuration) { EasingFunction = ShiftEase });
            }
        }
        else
        {
            for (int newSlot = 0; newSlot < _previewOrder.Count; newSlot++)
            {
                var item = _previewOrder[newSlot];
                var card = _cards.First(c => ReferenceEquals(c.Item, item));
                double targetX = GetSlotX(newSlot);
                card.Transform.BeginAnimation(
                    TranslateTransform.XProperty,
                    new DoubleAnimation(targetX, ShiftDuration) { EasingFunction = ShiftEase });
            }
        }
    }

    /// <summary>Paints subtle divider ticks, bright orange Split cut lines, active Insert bars, and Swap rings.</summary>
    private void DrawTrayDividerLines(bool isDragging)
    {
        TrayOverlayCanvas.Children.Clear();
        int n = _pages.Count;
        if (n == 0) return;

        var idleBrush = new SolidColorBrush(Color.FromArgb(65, 90, 102, 128));
        var dragGuideBrush = new SolidColorBrush(Color.FromArgb(145, 64, 196, 214));
        var activeBrush = new SolidColorBrush(Color.FromRgb(255, 138, 43));

        int startGap = isDragging ? 0 : 1;
        int endGap = isDragging ? n : n - 1;

        for (int gap = startGap; gap <= endGap; gap++)
        {
            bool isActive = isDragging && _activeMode == DropMode.Insert && _activeTarget == gap;
            bool isSplitCut = _isSplitMode && !isDragging && gap > 0 && gap < n && _splitAfter.Contains(gap - 1);
            double x = gap == 0
                ? TrayPad - 6
                : gap == n
                    ? TrayPad + n * CardWidth + (n - 1) * CardGap + 6
                    : TrayPad + gap * (CardWidth + CardGap) - CardGap / 2.0;

            TrayOverlayCanvas.Children.Add(new Line
            {
                X1 = x,
                X2 = x,
                Y1 = (isActive || isSplitCut) ? 4 : 14,
                Y2 = (isActive || isSplitCut) ? 152 : 142,
                Stroke = (isActive || isSplitCut) ? activeBrush : (isDragging ? dragGuideBrush : idleBrush),
                StrokeThickness = isActive ? 4 : (isSplitCut ? 3 : (isDragging ? 1.5 : 1)),
                StrokeDashArray = isActive ? null : ((isDragging || isSplitCut) ? new DoubleCollection { 4, 3 } : null)
            });
        }

        if (isDragging && _activeMode == DropMode.Swap && _activeTarget >= 0 && _activeTarget < n)
        {
            var ring = new Border
            {
                Width = CardWidth,
                Height = CardHeight,
                BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                BorderThickness = new Thickness(2.5),
                Background = new SolidColorBrush(Color.FromArgb(35, 64, 196, 214)),
                CornerRadius = new CornerRadius(6)
            };
            Canvas.SetLeft(ring, GetSlotX(_activeTarget));
            Canvas.SetTop(ring, 4);
            TrayOverlayCanvas.Children.Add(ring);
        }
    }

    private void OnTrayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging) FinishTrayDrag(commit: true);
        _pressedIndex = -1;
    }

    private void OnTrayLostCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging) FinishTrayDrag(commit: false);
        _pressedIndex = -1;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isDragging)
        {
            FinishTrayDrag(commit: false);
            e.Handled = true;
        }
    }

    private void FinishTrayDrag(bool commit)
    {
        _hoverDwellTimer.Stop();
        var draggedItem = _pressedIndex >= 0 && _pressedIndex < _baseOrder.Count ? _baseOrder[_pressedIndex] : null;
        _isDragging = false;
        TrayHost.ReleaseMouseCapture();
        TrayGhostCanvas.Children.Clear();
        _ghostElement = null;
        _ghostSwapBadge = null;

        _pages = commit ? _previewOrder.ToList() : _baseOrder.ToList();
        if (draggedItem != null)
        {
            _selectedIndex = _pages.IndexOf(draggedItem);
        }

        RebuildTray();
        UpdateLargePreview();
    }

    /// <summary>Walks up from the clicked element to check if the click landed inside a TextBox or Button on the card.</summary>
    private static bool IsInsideInteractiveControl(DependencyObject? source, DependencyObject stopAt)
    {
        var cur = source;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is TextBox or Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void HighlightSelectedCard()
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            bool sel = i == _selectedIndex;
            _cards[i].Element.BorderBrush = sel
                ? new SolidColorBrush(Color.FromRgb(64, 196, 214))
                : new SolidColorBrush(Color.FromRgb(45, 52, 69));
            _cards[i].Element.BorderThickness = new Thickness(sel ? 2 : 1);
        }
    }

    private void MovePage(int fromIdx, int toIdx)
    {
        if (fromIdx < 0 || fromIdx >= _pages.Count || toIdx < 0 || toIdx >= _pages.Count) return;
        var item = _pages[fromIdx];
        _pages.RemoveAt(fromIdx);
        _pages.Insert(toIdx, item);
        _selectedIndex = toIdx;
        RebuildTray();
        UpdateLargePreview();
    }

    // =========================================================================
    // LARGE PREVIEW & SPLIT CONTROLS
    // =========================================================================
    private void UpdateLargePreview()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _pages.Count)
        {
            LargePreviewImage.Source = null;
            PreviewMetaText.Text = string.Empty;
            return;
        }

        var page = _pages[_selectedIndex];
        LargePreviewImage.Source = page.Preview;
        LargePreviewImage.Opacity = page.Included ? 1.0 : 0.38;
        string sourceInfo = _isImageMode
            ? Path.GetFileName(page.SourceFile)
            : $"{Path.GetFileName(page.SourceFile)} (Page {page.SourcePageNumber})";
        PreviewMetaText.Text = $"Position {_selectedIndex + 1}/{_pages.Count}  |  {sourceInfo}"
                               + (page.Included ? "" : "  [OMITTED]");
        ToggleOmitBtn.Content = page.Included ? "Omit Page" : "Include Page";

        if (_isSplitMode)
        {
            bool canSplit = _selectedIndex >= 0 && _selectedIndex < _pages.Count - 1;
            SplitHereBtn.IsEnabled = canSplit;
            SplitHereBtn.Content = _splitAfter.Contains(_selectedIndex)
                ? "Remove Split After Page"
                : "\u2702 Split After Page";
        }
    }

    private void OnToggleSelectedOmitClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _pages.Count) return;
        _pages[_selectedIndex].Included = !_pages[_selectedIndex].Included;
        RebuildTray();
        UpdateLargePreview();
    }

    private void OnMoveLeftClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex > 0) MovePage(_selectedIndex, _selectedIndex - 1);
    }

    private void OnMoveRightClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex >= 0 && _selectedIndex < _pages.Count - 1) MovePage(_selectedIndex, _selectedIndex + 1);
    }

    /// <summary>Counts how many non-empty output PDF files the current split markers will create.</summary>
    private int CountOutputParts()
    {
        int parts = 0;
        bool hasInCurrent = false;
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].Included) hasInCurrent = true;
            if (_splitAfter.Contains(i) && hasInCurrent)
            {
                parts++;
                hasInCurrent = false;
            }
        }
        if (hasInCurrent) parts++;
        return parts;
    }

    private void OnToggleSplitAfterClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _pages.Count - 1) return;
        // HashSet.Add returns false if the item was already in the set -> toggles cleanly in 2 lines!
        if (!_splitAfter.Add(_selectedIndex))
            _splitAfter.Remove(_selectedIndex);
        RebuildTray();
        UpdateLargePreview();
    }

    private void OnSplitAllClick(object sender, RoutedEventArgs e)
    {
        _splitAfter.Clear();
        for (int i = 0; i < _pages.Count - 1; i++)
            _splitAfter.Add(i);
        RebuildTray();
        UpdateLargePreview();
    }

    private void OnClearSplitsClick(object sender, RoutedEventArgs e)
    {
        _splitAfter.Clear();
        RebuildTray();
        UpdateLargePreview();
    }

    private void OnMergeClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>Loads a PNG/image into memory cleanly via MemoryStream so temp files can be deleted right away.</summary>
    private static BitmapImage? LoadBitmap(string path, int? decodeWidth = null)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth.HasValue) bmp.DecodePixelWidth = decodeWidth.Value;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Stops any running Ghostscript preview job and deletes our temporary preview PNG folder.</summary>
    private void Cleanup()
    {
        _hoverDwellTimer.Stop();
        _renderCts.Cancel();
        _renderCts.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}