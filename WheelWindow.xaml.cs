using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Clementine;

public partial class WheelWindow : Window
{
    private const double SizePx = 340;
    private const double Center = SizePx / 2.0;
    private const double InnerRadius = 52;
    private const double OuterRadius = 156;
    private const double LabelRadius = 108;

    private WheelMode _mode = WheelMode.Convert;
    private string[] _draggedFiles = Array.Empty<string>();
    private IReadOnlyList<WheelSlice> _slices = Array.Empty<WheelSlice>();
    private readonly List<Path> _slicePaths = new();
    private int _hoveredIndex = -1;

    private static readonly SolidColorBrush SliceIdleFill = new(Color.FromArgb(228, 22, 25, 32));
    private static readonly SolidColorBrush SliceBorderBrush = new(Color.FromArgb(180, 52, 58, 72));
    private static readonly SolidColorBrush ConvertAccent = new(Color.FromRgb(255, 138, 43));
    private static readonly SolidColorBrush ToolsAccent = new(Color.FromRgb(64, 196, 214));
    private static readonly SolidColorBrush ConvertHoverFill = new(Color.FromArgb(245, 255, 138, 43));
    private static readonly SolidColorBrush ToolsHoverFill = new(Color.FromArgb(245, 64, 196, 214));

    public event Action<WheelMode, WheelSlice, string[]>? SliceDropped;
    public event Action? WheelClosed;

    public WheelWindow()
    {
        InitializeComponent();
        SliceIdleFill.Freeze();
        SliceBorderBrush.Freeze();
        ConvertAccent.Freeze();
        ToolsAccent.Freeze();
        ConvertHoverFill.Freeze();
        ToolsHoverFill.Freeze();
    }

    public void ShowAtCursor(WheelMode mode)
    {
        _mode = mode;
        _draggedFiles = Array.Empty<string>();
        _hoveredIndex = -1;

        var (cx, cy) = NativeMethods.GetCursorDipPosition();
        Left = cx - Center;
        Top = cy - Center;

        RebuildWheel();
        Show();
    }

    public void SwitchMode(WheelMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        _hoveredIndex = -1;
        RebuildWheel();
    }

    public void Dismiss()
    {
        if (IsVisible)
        {
            Hide();
            _draggedFiles = Array.Empty<string>();
            _hoveredIndex = -1;
            WheelClosed?.Invoke();
        }
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _draggedFiles = (string[])e.Data.GetData(DataFormats.FileDrop) ?? Array.Empty<string>();
            RebuildWheel();
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_draggedFiles.Length == 0)
        {
            _draggedFiles = (string[])e.Data.GetData(DataFormats.FileDrop) ?? Array.Empty<string>();
            RebuildWheel();
        }

        var pt = e.GetPosition(RootGrid);
        int idx = HitTestSlice(pt);
        if (idx != _hoveredIndex)
        {
            _hoveredIndex = idx;
            UpdateHighlight();
        }

        e.Effects = _hoveredIndex >= 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        _hoveredIndex = -1;
        UpdateHighlight();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var files = _draggedFiles.Length > 0
            ? _draggedFiles
            : (e.Data.GetDataPresent(DataFormats.FileDrop)
                ? (string[])e.Data.GetData(DataFormats.FileDrop) ?? Array.Empty<string>()
                : Array.Empty<string>());

        var pt = e.GetPosition(RootGrid);
        int idx = HitTestSlice(pt);

        Hide();
        if (idx >= 0 && idx < _slices.Count && files.Length > 0)
        {
            SliceDropped?.Invoke(_mode, _slices[idx], files);
        }
        else
        {
            WheelClosed?.Invoke();
        }
    }

    private int HitTestSlice(Point pt)
    {
        if (_slices.Count == 0) return -1;
        double dx = pt.X - Center;
        double dy = pt.Y - Center;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < InnerRadius || dist > OuterRadius + 16) return -1;

        // Angle 0 at top (-90 deg), clockwise 0..360
        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0;
        if (deg < 0) deg += 360.0;

        double step = 360.0 / _slices.Count;
        int idx = (int)(deg / step);
        return Math.Clamp(idx, 0, _slices.Count - 1);
    }

    private void RebuildWheel()
    {
        WheelCanvas.Children.Clear();
        _slicePaths.Clear();

        var accent = _mode == WheelMode.Convert ? ConvertAccent : ToolsAccent;
        CenterHub.BorderBrush = accent;
        HubTitle.Foreground = accent;
        HubTitle.Text = _mode == WheelMode.Convert ? "CONVERT" : "TOOLS";
        HubSub.Text = _draggedFiles.Length == 0
            ? "Move over wheel"
            : _draggedFiles.Length == 1
                ? "1 file"
                : $"{_draggedFiles.Length} files";

        _slices = WheelCatalog.GetSlices(_draggedFiles, _mode);
        if (_slices.Count == 0) return;

        double step = 360.0 / _slices.Count;
        double gap = _slices.Count > 1 ? 1.8 : 0;

        for (int i = 0; i < _slices.Count; i++)
        {
            double startDeg = i * step - 90.0 + gap / 2.0;
            double endDeg = (i + 1) * step - 90.0 - gap / 2.0;

            var path = new Path
            {
                Data = CreateAnnularSector(startDeg, endDeg, InnerRadius, OuterRadius),
                Fill = SliceIdleFill,
                Stroke = SliceBorderBrush,
                StrokeThickness = 1.2
            };
            WheelCanvas.Children.Add(path);
            _slicePaths.Add(path);

            double midRad = ((startDeg + endDeg) / 2.0) * Math.PI / 180.0;
            double lx = Center + Math.Cos(midRad) * LabelRadius;
            double ly = Center + Math.Sin(midRad) * LabelRadius;

            var stack = new StackPanel
            {
                Width = 76,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stack.Children.Add(new TextBlock
            {
                Text = _slices[i].Label,
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                TextAlignment = TextAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = _slices[i].SubLabel,
                Foreground = new SolidColorBrush(Color.FromArgb(200, 210, 218, 228)),
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 9.5,
                TextAlignment = TextAlignment.Center
            });

            Canvas.SetLeft(stack, lx - 38);
            Canvas.SetTop(stack, ly - 15);
            WheelCanvas.Children.Add(stack);
        }

        UpdateHighlight();
    }

    private void UpdateHighlight()
    {
        var hoverFill = _mode == WheelMode.Convert ? ConvertHoverFill : ToolsHoverFill;
        for (int i = 0; i < _slicePaths.Count; i++)
        {
            _slicePaths[i].Fill = i == _hoveredIndex ? hoverFill : SliceIdleFill;
        }

        if (_hoveredIndex >= 0 && _hoveredIndex < _slices.Count)
        {
            HubTitle.Text = _slices[_hoveredIndex].Label;
            HubSub.Text = "Release to run";
        }
        else
        {
            HubTitle.Text = _mode == WheelMode.Convert ? "CONVERT" : "TOOLS";
            HubSub.Text = _draggedFiles.Length > 0 ? "Cancel (center)" : "Drop on slice";
        }
    }

    private static PathGeometry CreateAnnularSector(double startDeg, double endDeg, double rIn, double rOut)
    {
        double a1 = startDeg * Math.PI / 180.0;
        double a2 = endDeg * Math.PI / 180.0;
        bool largeArc = (endDeg - startDeg) > 180.0;

        var p1 = new Point(Center + Math.Cos(a1) * rOut, Center + Math.Sin(a1) * rOut);
        var p2 = new Point(Center + Math.Cos(a2) * rOut, Center + Math.Sin(a2) * rOut);
        var p3 = new Point(Center + Math.Cos(a2) * rIn, Center + Math.Sin(a2) * rIn);
        var p4 = new Point(Center + Math.Cos(a1) * rIn, Center + Math.Sin(a1) * rIn);

        var fig = new PathFigure { StartPoint = p1, IsClosed = true };
        fig.Segments.Add(new ArcSegment(p2, new Size(rOut, rOut), 0, largeArc, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(p3, true));
        fig.Segments.Add(new ArcSegment(p4, new Size(rIn, rIn), 0, largeArc, SweepDirection.Counterclockwise, true));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }
}