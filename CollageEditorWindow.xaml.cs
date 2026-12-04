// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// CollageEditorWindow.xaml.cs manages the UX of the Collage Editor Window.
//
// It makes arranging photos feel physical and smooth using four methods:
//
//   1. Responsive Sizing: 
//		  Automatically shrinks or grows the square tiles and right-hand Omitted
//		  Tray whenever you resize the window so the collage stays centered and
//		  never encroaches upon the Omitted tray.
//   2. Smart Drop Zones (Swap vs. Insert vs. Omit):
//        - Hover near the CENTER of a tile -> "SWAP" trades places with it.
//        - Hover near the EDGE/GAP between tiles -> "INSERT" parts the
//          neighboring tiles like theater curtains to make room.
//        - Drag into the right tray (or double-click) -> "OMIT" parks the photo
//          safely on the bench, remembering its original spot if you restore it.
//   3. Hover Dwell Timer (160ms):
//		  Waits a tiny fraction of a second before animating tiles out of the way
//		  so passing across the grid never causes jittery chaos.
//   4. Thumbnail Caching:
//		  Loads 300px preview thumbnails once into memory so rebuilding the
//		  layout is instantaneous.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

/// <summary>The final answer returned when the user clicks "Build Collage": ordered photo paths + grid layout ID.</summary>
public sealed record CollageResult(string[] OrderedFiles, string Layout);

public partial class CollageEditorWindow : Window
{
    /// <summary>Tracks whether a drag started from the main Collage Grid or from the right-hand Omitted Tray.</summary>
    private enum DragOrigin { None, Grid, Omitted }

    /// <summary>What will happen if the user lets go of the mouse right now.</summary>
    private enum DropMode { None, Swap, Insert, Omit }

    /// <summary>Represents one photo, along with its remembered slot so double-clicking to restore puts it back neatly.</summary>
    private sealed class CollageItem
    {
        public required string FilePath { get; init; }
        public int OriginalIndex { get; set; }
    }

    /// <summary>Links a CollageItem to its drawn WPF Border and its animated (X, Y) TranslateTransform.</summary>
    private sealed class TileVisual
    {
        public required CollageItem Item { get; init; }
        public required Border Element { get; init; }
        public required TranslateTransform Transform { get; init; }
    }

    // Sizing limits and animation timing constants
    private const double MaxTileSize = 164;
    private const double MinTileSize = 48;
    private const double MaxTrayWidth = 148;
    private const double MinTrayWidth = 102;
    private const int HoverDwellMs = 160; // Wait 160ms over a target before triggering curtain/swap animation

    private static readonly Duration ShiftDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly IEasingFunction ShiftEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    private List<CollageItem> _included;                                  // Photos currently on the collage matte
    private readonly List<CollageItem> _omitted = new();                  // Photos parked in the right tray (index 0 = newest)
    private readonly Dictionary<string, BitmapImage?> _thumbCache = new(); // Cached 300px thumbnails so we only read disk once
    private readonly List<TileVisual> _tiles = new();
    private readonly DispatcherTimer _hoverDwellTimer;

    private int _cols = 1;
    private int _rows = 1;

    // Responsive dimensions (recomputed automatically on layout switch or window resize)
    private double _tileSize = MaxTileSize;
    private double _tileGap = 12;
    private double _stagePad = 20;
    private double _curtainSpread = 14; // How many pixels neighbors slide apart to preview an Insert
    private double _trayWidth = MaxTrayWidth;
    private double _omittedThumbSize = 96;

    // Active mouse-drag tracking state
    private DragOrigin _pressOrigin = DragOrigin.None;
    private int _pressedIndex = -1;
    private CollageItem? _draggedItem;
    private Point _pressPoint;  // Where the mouse button went down (to detect real drag vs. click)
    private Point _ghostOffset; // Where inside the tile you grabbed it, so it doesn't snap awkwardly under your finger
    private bool _isDragging;

    private List<CollageItem> _baseOrder = new();    // Snapshot of the grid order when the drag began (for Esc cancel)
    private List<CollageItem> _previewOrder = new(); // Live reordered list shown while dragging
    private Border? _ghostElement;                   // Floating translucent copy of the tile following the mouse
    private Border? _ghostBadge;                     // Small "SWAP" or "OMIT" pill stamped on the ghost tile
    private TextBlock? _ghostBadgeText;

    // "Active" = currently animated on screen; "Pending" = waiting for the 160ms dwell timer to confirm intent
    private DropMode _activeMode = DropMode.None;
    private int _activeTarget = -1;
    private int _activeRow = -1;
    private DropMode _pendingMode = DropMode.None;
    private int _pendingTarget = -1;
    private int _pendingRow = -1;

    private CollageEditorWindow(string[] files)
    {
        InitializeComponent();
        _included = files.Select((f, idx) => new CollageItem { FilePath = f, OriginalIndex = idx }).ToList();

        _hoverDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverDwellMs) };
        _hoverDwellTimer.Tick += OnHoverDwellTick;

        Closed += (_, _) => _hoverDwellTimer.Stop();
        RebuildAll();
    }

    /// <summary>Opens Collage Studio and returns the ordered files + layout (or null if canceled).</summary>
    public static CollageResult? ShowEditor(string[] files)
    {
        var win = new CollageEditorWindow(files);
        if (win.ShowDialog() == true && win._included.Count > 0)
        {
            return new CollageResult(win._included.Select(i => i.FilePath).ToArray(), win.GetSelectedLayout());
        }
        return null;
    }

    private string GetSelectedLayout()
    {
        if (LayoutCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "auto";
    }

    private void OnLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildAll();
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || _isDragging) return;
        RebuildAll();
    }

    /// <summary>
    /// Calculates the ideal grid columns/rows and tile size so the entire collage fits comfortably
    /// inside the window while keeping clear breathing room away from the right-side Omitted Tray.
    /// </summary>
    private void UpdateResponsiveMetrics()
    {
        string layout = GetSelectedLayout();
        if (_included.Count == 0)
        {
            _cols = 1;
            _rows = 1;
        }
        else
        {
            // "auto" takes the square root (e.g. 6 images -> 3 columns x 2 rows)
            _cols = layout switch
            {
                "horizontal" => Math.Max(1, _included.Count),
                "vertical"   => 1,
                "cols2"      => 2,
                "cols3"      => 3,
                _            => Math.Max(1, (int)Math.Ceiling(Math.Sqrt(_included.Count)))
            };
            _rows = Math.Max(1, (int)Math.Ceiling(_included.Count / (double)_cols));
        }

        double wsW = WorkspaceGrid.ActualWidth > 0 ? WorkspaceGrid.ActualWidth : 840;
        double wsH = WorkspaceGrid.ActualHeight > 0 ? WorkspaceGrid.ActualHeight : 480;

        // Scale the Omitted Tray proportionally with workspace width
        _trayWidth = Math.Round(Math.Clamp(wsW * 0.175, MinTrayWidth, MaxTrayWidth));
        _omittedThumbSize = Math.Round(Math.Clamp(_trayWidth - 46, 54, 96));
        OmittedTrayContainer.Width = _trayWidth;

        // Subtract 2x trayWidth so the centered matte stays symmetrical and never slides under the right tray
        double maxAllowedCollageW = Math.Max(160, wsW - (_trayWidth * 2.0) - 28.0);
        double maxAllowedCollageH = Math.Max(140, wsH - 28.0);

        // Two quick refinement passes solve the circular dependency between tile size and proportional gap/padding
        double candidate = MaxTileSize;
        for (int pass = 0; pass < 2; pass++)
        {
            double gap = Math.Max(6, Math.Round(candidate * 0.075));
            double pad = Math.Max(10, Math.Round(candidate * 0.12));

            double fitW = (maxAllowedCollageW - pad * 2.0 - Math.Max(0, _cols - 1) * gap) / Math.Max(1, _cols);
            double fitH = (maxAllowedCollageH - pad * 2.0 - Math.Max(0, _rows - 1) * gap) / Math.Max(1, _rows);
            candidate = Math.Clamp(Math.Floor(Math.Min(MaxTileSize, Math.Min(fitW, fitH))), MinTileSize, MaxTileSize);
        }

        _tileSize = candidate;
        _tileGap = Math.Max(6, Math.Round(_tileSize * 0.075));
        _stagePad = Math.Max(10, Math.Round(_tileSize * 0.12));
        _curtainSpread = Math.Max(8, Math.Round(_tileSize * 0.085));
    }

    /// <summary>Converts a flat slot number (0, 1, 2, 3...) into its exact (X, Y) pixel corner inside the grid.</summary>
    private Point GetSlotPosition(int slotIndex)
    {
        int col = slotIndex % _cols; // Remainder = column left-to-right
        int row = slotIndex / _cols; // Whole division = row top-to-bottom
        double x = _stagePad + col * (_tileSize + _tileGap);
        double y = _stagePad + row * (_tileSize + _tileGap);
        return new Point(x, y);
    }

    /// <summary>Redraws the collage grid, the omitted tray, and the footer count badge all together.</summary>
    private void RebuildAll()
    {
        UpdateResponsiveMetrics();
        RebuildGrid();
        RebuildOmittedTray();
        UpdateOmittedTrayVisibility();

        int total = _included.Count + _omitted.Count;
        CountText.Text = $"{_included.Count} of {total} image(s) included";
        BuildBtn.IsEnabled = _included.Count > 0;
    }

    /// <summary>Clears and recreates every tile on the white collage matte, wiring double-click omit and drag start.</summary>
    private void RebuildGrid()
    {
        TileCanvas.Children.Clear();
        OverlayCanvas.Children.Clear();
        GhostCanvas.Children.Clear();
        _tiles.Clear();

        if (_included.Count == 0)
        {
            StageGrid.Width = 260;
            StageGrid.Height = 180;
            TileCanvas.Width = 260;
            TileCanvas.Height = 180;
            OverlayCanvas.Width = 260;
            OverlayCanvas.Height = 180;
            CollageMatte.Background = new SolidColorBrush(Color.FromRgb(26, 31, 42));
            EmptyStageText.Visibility = Visibility.Visible;
            return;
        }

        CollageMatte.Background = Brushes.White;
        EmptyStageText.Visibility = Visibility.Collapsed;

        double totalW = _stagePad * 2 + _cols * _tileSize + Math.Max(0, _cols - 1) * _tileGap;
        double totalH = _stagePad * 2 + _rows * _tileSize + Math.Max(0, _rows - 1) * _tileGap;

        StageGrid.Width = totalW;
        StageGrid.Height = totalH;
        TileCanvas.Width = totalW;
        TileCanvas.Height = totalH;
        OverlayCanvas.Width = totalW;
        OverlayCanvas.Height = totalH;

        for (int i = 0; i < _included.Count; i++)
        {
            var item = _included[i];
            var pos = GetSlotPosition(i);
            var transform = new TranslateTransform(pos.X, pos.Y);

            var tile = CreateTileVisual(item, _tileSize, transform, isGhost: false);
            int captureIdx = i; // Copy loop variable so each tile's click handler remembers its own index
            tile.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    OmitFromGrid(captureIdx);
                    e.Handled = true;
                    return;
                }

                _pressOrigin = DragOrigin.Grid;
                _pressedIndex = captureIdx;
                _draggedItem = item;
                _pressPoint = e.GetPosition(WorkspaceGrid);
                _ghostOffset = e.GetPosition(tile);
                e.Handled = true;
            };

            TileCanvas.Children.Add(tile);
            _tiles.Add(new TileVisual
            {
                Item = item,
                Element = tile,
                Transform = transform
            });
        }
    }

    /// <summary>Populates the vertical right-hand tray with thumbnail cards for omitted photos.</summary>
    private void RebuildOmittedTray()
    {
        OmittedStack.Children.Clear();
        double cardMargin = Math.Max(6, Math.Round(_omittedThumbSize * 0.1));

        for (int i = 0; i < _omitted.Count; i++)
        {
            int captureIdx = i;
            var item = _omitted[i];

            var card = new Border
            {
                Width = _omittedThumbSize,
                Height = _omittedThumbSize,
                Margin = new Thickness(0, 0, 0, cardMargin),
                Background = new SolidColorBrush(Color.FromRgb(24, 28, 38)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(56, 65, 86)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Cursor = Cursors.Hand,
                ClipToBounds = true,
                ToolTip = $"{Path.GetFileName(item.FilePath)}\nDouble-click to restore, or drag onto the grid."
            };

            var thumb = LoadThumb(item.FilePath);
            if (thumb != null)
            {
                card.Child = new Image
                {
                    Source = thumb,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(3)
                };
            }
            else
            {
                card.Child = new TextBlock
                {
                    Text = Path.GetExtension(item.FilePath).ToUpperInvariant(),
                    Foreground = Brushes.Gray,
                    FontFamily = new FontFamily("Consolas"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            card.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    RestoreFromOmitted(item);
                    e.Handled = true;
                    return;
                }

                _pressOrigin = DragOrigin.Omitted;
                _pressedIndex = captureIdx;
                _draggedItem = item;
                _pressPoint = e.GetPosition(WorkspaceGrid);
                _ghostOffset = new Point(_tileSize / 2.0, _tileSize / 2.0);
                e.Handled = true;
            };

            OmittedStack.Children.Add(card);
        }

        OmittedDropPrompt.Visibility = _omitted.Count == 0 && _isDragging && _pressOrigin == DragOrigin.Grid
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Shows the Omitted Tray whenever at least one photo is omitted OR while you are dragging a tile.</summary>
    private void UpdateOmittedTrayVisibility()
    {
        bool show = _isDragging || _omitted.Count > 0;
        OmittedTrayContainer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OmittedHeaderText.Text = _omitted.Count > 0 ? $"OMITTED ({_omitted.Count})" : "OMITTED";
        OmittedDropPrompt.Visibility = _omitted.Count == 0 && _isDragging && _pressOrigin == DragOrigin.Grid
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Moves a photo out of the collage grid and places it at the top of the Omitted Tray.</summary>
    private void OmitFromGrid(int gridIndex)
    {
        if (gridIndex < 0 || gridIndex >= _included.Count) return;
        var item = _included[gridIndex];
        item.OriginalIndex = gridIndex;
        _included.RemoveAt(gridIndex);
        _omitted.Insert(0, item);
        ResetPressState();
        RebuildAll();
    }

    /// <summary>Puts an omitted photo back into the collage grid at its remembered original slot.</summary>
    private void RestoreFromOmitted(CollageItem item)
    {
        if (!_omitted.Remove(item)) return;
        int targetIdx = Math.Clamp(item.OriginalIndex, 0, _included.Count);
        _included.Insert(targetIdx, item);
        ResetPressState();
        RebuildAll();
    }

    /// <summary>Builds one square photo tile (and adds the hidden SWAP/OMIT badge if it's the dragged ghost copy).</summary>
    private Border CreateTileVisual(CollageItem item, double size, TranslateTransform? transform, bool isGhost)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            Background = new SolidColorBrush(Color.FromRgb(245, 245, 245)),
            CornerRadius = new CornerRadius(2),
            Cursor = Cursors.Hand,
            RenderTransform = transform,
            ClipToBounds = true
        };

        var grid = new Grid();
        var thumb = LoadThumb(item.FilePath);
        if (thumb != null)
        {
            grid.Children.Add(new Image
            {
                Source = thumb,
                Stretch = Stretch.Uniform
            });
        }
        else
        {
            grid.Children.Add(new TextBlock
            {
                Text = Path.GetExtension(item.FilePath).ToUpperInvariant(),
                Foreground = Brushes.DimGray,
                FontFamily = new FontFamily("Consolas"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (isGhost)
        {
            _ghostBadgeText = new TextBlock
            {
                Text = "SWAP",
                Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                FontSize = 12
            };
            _ghostBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 15, 17, 22)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = _ghostBadgeText
            };
            grid.Children.Add(_ghostBadge);
        }

        border.Child = grid;
        return border;
    }

    // =========================================================================
    // DRAG-AND-DROP LIFECYCLE (START -> MOVE -> DWELL -> ANIMATE -> DROP)
    // =========================================================================
    private void OnWorkspaceMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_isDragging)
            {
                FinishDrag(commit: true);
            }
            ResetPressState();
            return;
        }

        var wsPos = e.GetPosition(WorkspaceGrid);

        if (!_isDragging)
        {
            if (_pressOrigin == DragOrigin.None || _draggedItem == null) return;
            // Wait until mouse moves past Windows' official click-vs-drag threshold so double-clicks don't accidentally drag!
            if (Math.Abs(wsPos.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(wsPos.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            BeginDrag(wsPos);
        }

        UpdateDrag(wsPos, e.GetPosition(StageGrid));
    }

    /// <summary>Dims the original tile in place, spawns a floating ghost with a drop shadow, and reveals insertion guides.</summary>
    private void BeginDrag(Point wsPos)
    {
        if (_draggedItem == null) return;

        _isDragging = true;
        _baseOrder = _included.ToList();
        _previewOrder = _included.ToList();
        _activeMode = DropMode.None;
        _activeTarget = -1;
        _activeRow = -1;
        _pendingMode = DropMode.None;
        _pendingTarget = -1;
        _pendingRow = -1;
        _hoverDwellTimer.Stop();

        if (_pressOrigin == DragOrigin.Grid && _pressedIndex >= 0 && _pressedIndex < _tiles.Count)
        {
            _tiles[_pressedIndex].Element.Opacity = 0.20;
        }
        else if (_pressOrigin == DragOrigin.Omitted && _pressedIndex >= 0 && _pressedIndex < OmittedStack.Children.Count)
        {
            OmittedStack.Children[_pressedIndex].Opacity = 0.25;
        }

        _ghostElement = CreateTileVisual(_draggedItem, _tileSize, null, isGhost: true);
        _ghostElement.Opacity = 0.92;
        _ghostElement.BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214));
        _ghostElement.BorderThickness = new Thickness(2);
        _ghostElement.Effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Opacity = 0.45,
            BlurRadius = 18,
            ShadowDepth = 6
        };
        Canvas.SetLeft(_ghostElement, wsPos.X - _ghostOffset.X);
        Canvas.SetTop(_ghostElement, wsPos.Y - _ghostOffset.Y);
        GhostCanvas.Children.Add(_ghostElement);

        OverlayCanvas.Visibility = Visibility.Visible;
        UpdateOmittedTrayVisibility();
        WorkspaceGrid.CaptureMouse();
        RedrawOverlay();
    }

    /// <summary>Moves the floating ghost under the cursor and checks whether you're hovering over the Omitted Tray or a grid zone.</summary>
    private void UpdateDrag(Point wsPos, Point stagePos)
    {
        if (_ghostElement != null)
        {
            Canvas.SetLeft(_ghostElement, wsPos.X - _ghostOffset.X);
            Canvas.SetTop(_ghostElement, wsPos.Y - _ghostOffset.Y);
        }

        bool overOmittedTray = wsPos.X >= WorkspaceGrid.ActualWidth - _trayWidth;

        // Dragging over the right-hand Omitted Tray activates immediately (no dwell delay needed)
        if (overOmittedTray)
        {
            _hoverDwellTimer.Stop();
            var trayMode = _pressOrigin == DragOrigin.Grid ? DropMode.Omit : DropMode.None;
            _pendingMode = trayMode;
            _pendingTarget = -1;
            _pendingRow = -1;

            if (_activeMode != trayMode || _activeTarget != -1)
            {
                _activeMode = trayMode;
                _activeTarget = -1;
                _activeRow = -1;
                ApplyLivePreviewOrder();
                RedrawOverlay();
                UpdateGhostAndTrayVisuals();
            }
            return;
        }

        // Over the grid: wait 160ms on the same spot before shifting tiles around
        var (mode, target, row) = HitTestGrid(stagePos);
        if (mode == _pendingMode && target == _pendingTarget && row == _pendingRow) return;

        _pendingMode = mode;
        _pendingTarget = target;
        _pendingRow = row;
        _hoverDwellTimer.Stop();

        if (_pendingMode != _activeMode || _pendingTarget != _activeTarget || _pendingRow != _activeRow)
        {
            _hoverDwellTimer.Start();
        }
    }

    private void OnHoverDwellTick(object? sender, EventArgs e)
    {
        _hoverDwellTimer.Stop();
        if (!_isDragging) return;

        _activeMode = _pendingMode;
        _activeTarget = _pendingTarget;
        _activeRow = _pendingRow;
        ApplyLivePreviewOrder();
        RedrawOverlay();
        UpdateGhostAndTrayVisuals();
    }

    private void UpdateGhostAndTrayVisuals()
    {
        bool omitActive = _activeMode == DropMode.Omit;
        OmittedDropHighlight.Background = omitActive
            ? new SolidColorBrush(Color.FromArgb(40, 247, 118, 142))
            : Brushes.Transparent;

        if (_ghostBadge != null && _ghostBadgeText != null)
        {
            if (_activeMode == DropMode.Swap)
            {
                _ghostBadgeText.Text = "SWAP";
                _ghostBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 214));
                _ghostBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214));
                _ghostBadge.Visibility = Visibility.Visible;
            }
            else if (omitActive)
            {
                _ghostBadgeText.Text = "OMIT";
                _ghostBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(247, 178, 189));
                _ghostBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(247, 178, 189));
                _ghostBadge.Visibility = Visibility.Visible;
            }
            else
            {
                _ghostBadge.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// Decides what a mouse position over the collage grid means:
    ///   - Outer ~24% left/right (or top/bottom in Vertical Strip) edges of a tile -> INSERT in that gap.
    ///   - Middle ~52% of another tile -> SWAP places with it.
    ///   - Dragging onto your own starting slot or right beside it -> None (no-op).
    /// </summary>
    private (DropMode Mode, int Target, int Row) HitTestGrid(Point pos)
    {
        int n = _baseOrder.Count;
        bool fromGrid = _pressOrigin == DragOrigin.Grid;

        if (n == 0)
            return fromGrid ? (DropMode.None, -1, -1) : (DropMode.Insert, 0, 0);

        if (n == 1 && fromGrid)
            return (DropMode.None, -1, -1);

        double stepX = _tileSize + _tileGap;
        double stepY = _tileSize + _tileGap;
        bool verticalOnly = _cols == 1;

        bool IsNoOpInsert(int gap) => fromGrid && (gap == _pressedIndex || gap == _pressedIndex + 1);
        bool IsSelfSlot(int slot) => fromGrid && slot == _pressedIndex;

        if (verticalOnly)
        {
            double relY = pos.Y - _stagePad;
            int row = Math.Clamp((int)Math.Floor(relY / stepY), 0, n - 1);
            double localY = relY - row * stepY;

            if (localY < _tileSize * 0.26)
                return IsNoOpInsert(row) ? (DropMode.None, -1, -1) : (DropMode.Insert, row, row);
            if (localY > _tileSize * 0.74)
                return IsNoOpInsert(row + 1) ? (DropMode.None, -1, -1) : (DropMode.Insert, row + 1, row);

            return IsSelfSlot(row) ? (DropMode.None, -1, -1) : (DropMode.Swap, row, row);
        }

        double relX = pos.X - _stagePad;
        double relY2 = pos.Y - _stagePad;
        int r = Math.Clamp((int)Math.Floor(relY2 / stepY), 0, _rows - 1);
        int c = Math.Clamp((int)Math.Floor(relX / stepX), 0, _cols - 1);

        int slot = r * _cols + c;
        if (slot >= n)
        {
            return IsNoOpInsert(n) ? (DropMode.None, -1, -1) : (DropMode.Insert, n, r);
        }

        double localX = relX - c * stepX;
        if (localX < _tileSize * 0.24)
            return IsNoOpInsert(slot) ? (DropMode.None, -1, -1) : (DropMode.Insert, slot, r);
        if (localX > _tileSize * 0.76)
            return IsNoOpInsert(slot + 1) ? (DropMode.None, -1, -1) : (DropMode.Insert, slot + 1, r);

        return IsSelfSlot(slot) ? (DropMode.None, -1, -1) : (DropMode.Swap, slot, r);
    }

    /// <summary>
    /// Smoothly animates tiles into their live preview positions:
    ///   - In Insert mode, parts tiles left/right (or up/down) like curtains around the orange insertion line.
    ///   - In Swap mode, slides the target tile into the dragged tile's slot!
    /// </summary>
    private void ApplyLivePreviewOrder()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            bool isDraggedGridTile = _pressOrigin == DragOrigin.Grid && i == _pressedIndex;
            _tiles[i].Element.Opacity = isDraggedGridTile ? 0.20 : 1.0;
        }

        var next = _baseOrder.ToList();

        if (_pressOrigin == DragOrigin.Grid)
        {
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
        }
        else if (_pressOrigin == DragOrigin.Omitted && _activeMode == DropMode.Swap && _activeTarget >= 0 && _activeTarget < _tiles.Count)
        {
            // Slightly fade the grid tile that will be replaced when swapping an Omitted photo in
            _tiles[_activeTarget].Element.Opacity = 0.45;
        }

        _previewOrder = next;

        if (_activeMode == DropMode.Insert && _activeTarget >= 0 && _baseOrder.Count > 0)
        {
            bool verticalOnly = _cols == 1;

            for (int baseSlot = 0; baseSlot < _baseOrder.Count; baseSlot++)
            {
                var tile = _tiles.First(t => ReferenceEquals(t.Item, _baseOrder[baseSlot]));
                var basePos = GetSlotPosition(baseSlot);
                double dx = 0, dy = 0;

                if (verticalOnly)
                {
                    dy = baseSlot < _activeTarget ? -_curtainSpread : _curtainSpread;
                }
                else
                {
                    int slotRow = baseSlot / _cols;
                    int slotCol = baseSlot % _cols;
                    if (slotRow == _activeRow)
                    {
                        int gapCol = _activeTarget - (_activeRow * _cols);
                        dx = slotCol < gapCol ? -_curtainSpread : _curtainSpread;
                    }
                }

                AnimateTile(tile.Transform, new Point(basePos.X + dx, basePos.Y + dy));
            }
        }
        else
        {
            for (int newSlot = 0; newSlot < _previewOrder.Count; newSlot++)
            {
                var item = _previewOrder[newSlot];
                var tile = _tiles.First(t => ReferenceEquals(t.Item, item));
                AnimateTile(tile.Transform, GetSlotPosition(newSlot));
            }
        }
    }

    /// <summary>Glides a tile smoothly to its new (X, Y) coordinate over 140ms with a gentle ease-out curve.</summary>
    private static void AnimateTile(TranslateTransform transform, Point target)
    {
        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(target.X, ShiftDuration) { EasingFunction = ShiftEase });
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(target.Y, ShiftDuration) { EasingFunction = ShiftEase });
    }

    /// <summary>Paints dashed teal drop-zone guides between tiles, plus a solid orange bar for Insert or a glowing ring for Swap.</summary>
    private void RedrawOverlay()
    {
        OverlayCanvas.Children.Clear();
        int n = _baseOrder.Count;
        if (n == 0) return;

        bool verticalOnly = _cols == 1;
        var subtleBrush = new SolidColorBrush(Color.FromArgb(140, 64, 196, 214));
        var activeBrush = new SolidColorBrush(Color.FromRgb(255, 138, 43));

        if (verticalOnly)
        {
            for (int gap = 0; gap <= n; gap++)
            {
                bool isActive = _activeMode == DropMode.Insert && _activeTarget == gap;
                double y = _stagePad + gap * (_tileSize + _tileGap) - _tileGap / 2.0;
                if (gap == 0) y = _stagePad - 4;
                if (gap == n) y = _stagePad + n * _tileSize + (n - 1) * _tileGap + 4;

                OverlayCanvas.Children.Add(new Line
                {
                    X1 = _stagePad - 2,
                    X2 = _stagePad + _tileSize + 2,
                    Y1 = y,
                    Y2 = y,
                    Stroke = isActive ? activeBrush : subtleBrush,
                    StrokeThickness = isActive ? 4 : 1.5,
                    StrokeDashArray = isActive ? null : new DoubleCollection { 4, 3 }
                });
            }
        }
        else
        {
            for (int r = 0; r < _rows; r++)
            {
                int rowStart = r * _cols;
                int rowCount = Math.Min(_cols, n - rowStart);
                double yTop = _stagePad + r * (_tileSize + _tileGap);
                double yBot = yTop + _tileSize;

                for (int c = 0; c <= rowCount; c++)
                {
                    int gapIdx = rowStart + c;
                    bool isActive = _activeMode == DropMode.Insert && _activeRow == r && _activeTarget == gapIdx;
                    double x = c == 0
                        ? _stagePad - 5
                        : c == rowCount
                            ? _stagePad + rowCount * _tileSize + (rowCount - 1) * _tileGap + 5
                            : _stagePad + c * (_tileSize + _tileGap) - _tileGap / 2.0;

                    OverlayCanvas.Children.Add(new Line
                    {
                        X1 = x,
                        X2 = x,
                        Y1 = yTop - 2,
                        Y2 = yBot + 2,
                        Stroke = isActive ? activeBrush : subtleBrush,
                        StrokeThickness = isActive ? 4 : 1.5,
                        StrokeDashArray = isActive ? null : new DoubleCollection { 4, 3 }
                    });
                }
            }
        }

        if (_activeMode == DropMode.Swap && _activeTarget >= 0 && _activeTarget < n)
        {
            var slotPos = GetSlotPosition(_activeTarget);
            var ring = new Border
            {
                Width = _tileSize,
                Height = _tileSize,
                BorderBrush = new SolidColorBrush(Color.FromRgb(64, 196, 214)),
                BorderThickness = new Thickness(3),
                Background = new SolidColorBrush(Color.FromArgb(35, 64, 196, 214)),
                CornerRadius = new CornerRadius(4)
            };
            Canvas.SetLeft(ring, slotPos.X);
            Canvas.SetTop(ring, slotPos.Y);
            OverlayCanvas.Children.Add(ring);
        }
    }

    private void OnWorkspaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging) FinishDrag(commit: true);
        ResetPressState();
    }

    private void OnWorkspaceLostCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging) FinishDrag(commit: false);
    }

    /// <summary>Pressing Escape mid-drag cancels the drag and snaps every tile back to where it started.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isDragging)
        {
            FinishDrag(commit: false);
            ResetPressState();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Cleans up the ghost tile and overlay, then either commits the new order/swap/omit
    /// or rolls everything back to _baseOrder if canceled.
    /// </summary>
    private void FinishDrag(bool commit)
    {
        _hoverDwellTimer.Stop();

        var origin = _pressOrigin;
        var draggedItem = _draggedItem;
        int pressedIndex = _pressedIndex;

        // If you dropped super quickly before the 160ms dwell timer ticked, honor your pending target!
        if (commit && _activeMode == DropMode.None && _pendingMode != DropMode.None)
        {
            _activeMode = _pendingMode;
            _activeTarget = _pendingTarget;
            _activeRow = _pendingRow;
            ApplyLivePreviewOrder();
        }

        _isDragging = false;
        if (WorkspaceGrid.IsMouseCaptured)
        {
            WorkspaceGrid.ReleaseMouseCapture();
        }

        OverlayCanvas.Visibility = Visibility.Collapsed;
        OverlayCanvas.Children.Clear();
        GhostCanvas.Children.Clear();
        OmittedDropHighlight.Background = Brushes.Transparent;
        _ghostElement = null;
        _ghostBadge = null;
        _ghostBadgeText = null;

        if (commit && draggedItem != null)
        {
            if (origin == DragOrigin.Grid)
            {
                if (_activeMode == DropMode.Omit && pressedIndex >= 0 && pressedIndex < _baseOrder.Count)
                {
                    var item = _baseOrder[pressedIndex];
                    item.OriginalIndex = pressedIndex;
                    _included = _baseOrder.ToList();
                    _included.RemoveAt(pressedIndex);
                    _omitted.Insert(0, item);
                }
                else
                {
                    _included = _previewOrder.ToList();
                }
            }
            else if (origin == DragOrigin.Omitted)
            {
                if (_activeMode == DropMode.Insert && _activeTarget >= 0)
                {
                    _omitted.Remove(draggedItem);
                    int insertAt = Math.Clamp(_activeTarget, 0, _baseOrder.Count);
                    _included = _baseOrder.ToList();
                    _included.Insert(insertAt, draggedItem);
                }
                else if (_activeMode == DropMode.Swap && _activeTarget >= 0 && _activeTarget < _baseOrder.Count)
                {
                    // Swapping an omitted photo onto a grid tile puts the displaced grid photo into the Omitted Tray!
                    var displaced = _baseOrder[_activeTarget];
                    displaced.OriginalIndex = _activeTarget;
                    _omitted.Remove(draggedItem);
                    _included = _baseOrder.ToList();
                    _included[_activeTarget] = draggedItem;
                    _omitted.Insert(0, displaced);
                }
                else
                {
                    _included = _baseOrder.ToList();
                }
            }
        }
        else
        {
            _included = _baseOrder.ToList();
        }

        ResetPressState();
        RebuildAll();
    }

    private void ResetPressState()
    {
        _pressOrigin = DragOrigin.None;
        _pressedIndex = -1;
        _draggedItem = null;
    }

    /// <summary>Loads and caches a 300px thumbnail into memory (reading via MemoryStream so the file isn't locked on disk).</summary>
    private BitmapImage? LoadThumb(string path)
    {
        if (_thumbCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 300;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            _thumbCache[path] = bmp;
            return bmp;
        }
        catch
        {
            _thumbCache[path] = null;
            return null;
        }
    }

    private void OnBuildClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}