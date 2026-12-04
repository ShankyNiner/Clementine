// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// WheelWindow.xaml.cs stages the positioning and shape-shifting layout of
// Clementine's radial slice-wheel.
//
//   1. When KeyboardDragHook says "Open", this file centers the 340x340 window
//      right underneath your mouse pointer.
//   2. It asks WheelCatalog.cs which slices to show, then uses circle geometry
//      (like slicing a pie into equal wedges) to draw every slice and label.
//   3. As you wiggle your mouse while dragging a file, it measures the distance
//      and clock-hand angle from the center to figure out which slice you're
//      pointing at, lights it up orange (Convert) or teal (Tools), and fires
//      "SliceDropped" the instant you let go.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Clementine;

public partial class WheelWindow : Window
{
    // -------------------------------------------------------------------------
    // WHEEL GEOMETRY MEASUREMENTS (in WPF Device-Independent Pixels)
    // Picture a dartboard / donut sitting inside a 340x340 square:
    //   - Center:      (170, 170) — the bullseye right under your mouse
    //   - InnerRadius: 52 px      — edge of the center "Cancel" hole
    //   - LabelRadius: 108 px     — ring where slice text labels sit nicely centered
    //   - OuterRadius: 156 px     — outer rim of the wheel slices
    // -------------------------------------------------------------------------
    private const double SizePx = 340;
    private const double Center = SizePx / 2.0;
    private const double InnerRadius = 52;
    private const double OuterRadius = 156;
    private const double LabelRadius = 108;

    // Live state while the wheel is open
    private WheelMode _mode = WheelMode.Convert;
    private string[] _draggedFiles = Array.Empty<string>();
    private IReadOnlyList<WheelSlice> _slices = Array.Empty<WheelSlice>();
    private readonly List<Path> _slicePaths = new(); // The drawn wedge shapes so we can quickly recolor them on hover
    private int _hoveredIndex = -1;                  // -1 means no slice is hovered (cursor is in the center or outside)

    // Pre-made paint brushes for dark idle slices, borders, and glowing Convert (orange) / Tools (teal) accents
    private static readonly SolidColorBrush SliceIdleFill = new(Color.FromArgb(228, 22, 25, 32));
    private static readonly SolidColorBrush SliceBorderBrush = new(Color.FromArgb(180, 52, 58, 72));
    private static readonly SolidColorBrush ConvertAccent = new(Color.FromRgb(255, 138, 43));
    private static readonly SolidColorBrush ToolsAccent = new(Color.FromRgb(64, 196, 214));
    private static readonly SolidColorBrush ConvertHoverFill = new(Color.FromArgb(245, 255, 138, 43));
    private static readonly SolidColorBrush ToolsHoverFill = new(Color.FromArgb(245, 64, 196, 214));

    // Events that notify App.xaml.cs when a file is dropped on a slice or when the wheel closes
    public event Action<WheelMode, WheelSlice, string[]>? SliceDropped;
    public event Action? WheelClosed;

    public WheelWindow()
    {
        InitializeComponent();

        // Calling .Freeze() locks these brushes so they never change—WPF draws frozen brushes much faster!
        SliceIdleFill.Freeze();
        SliceBorderBrush.Freeze();
        ConvertAccent.Freeze();
        ToolsAccent.Freeze();
        ConvertHoverFill.Freeze();
        ToolsHoverFill.Freeze();
    }

    /// <summary>
    /// Pops the wheel open right around your mouse cursor (adjusted for 4K / high-DPI monitors).
    /// </summary>
    public void ShowAtCursor(WheelMode mode)
    {
        _mode = mode;
        _draggedFiles = Array.Empty<string>();
        _hoveredIndex = -1;

        // Place the top-left corner half a wheel left and half a wheel up so the CENTER lands on the cursor
        var (cx, cy) = NativeMethods.GetCursorDipPosition();
        Left = cx - Center;
        Top = cy - Center;

        RebuildWheel();
        Show();
    }

    /// <summary>
    /// Instantly flips the open wheel between Convert (orange) and Tools (teal)
    /// when you press or release a modifier key (like Alt) mid-drag.
    /// </summary>
    public void SwitchMode(WheelMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        _hoveredIndex = -1;
        RebuildWheel();
    }

    /// <summary>
    /// Hides the wheel cleanly and clears its temporary drag memory.
    /// </summary>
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

    /// <summary>
    /// Fires the moment your dragged file(s) enter the wheel window.
    /// Reads the list of dragged file paths from Windows and redraws the wheel with matching slices!
    /// </summary>
    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _draggedFiles = (string[])e.Data.GetData(DataFormats.FileDrop) ?? Array.Empty<string>();
            RebuildWheel();
            e.Effects = DragDropEffects.Copy; // Shows the friendly "+" drop cursor instead of a "no" circle
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    /// <summary>
    /// Fires continuously as you move the dragged file around inside the wheel.
    /// Figures out which slice your cursor is pointing at and highlights it live.
    /// </summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        // Safety fallback: if the wheel opened directly under the cursor, OnDragEnter may have been missed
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

        // Only show the "Copy / Drop allowed" cursor when pointing at a valid slice (not the center Cancel zone)
        e.Effects = _hoveredIndex >= 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// Clears any highlighted slice if you drag your mouse completely outside the wheel.
    /// </summary>
    private void OnDragLeave(object sender, DragEventArgs e)
    {
        _hoveredIndex = -1;
        UpdateHighlight();
    }

    /// <summary>
    /// Fires the instant you let go of the left mouse button to drop your file(s)!
    /// </summary>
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
            // Hand the chosen mode, slice, and files over to App.xaml.cs to start the job!
            SliceDropped?.Invoke(_mode, _slices[idx], files);
        }
        else
        {
            // Dropped in the center hub or outside the ring -> safely cancel
            WheelClosed?.Invoke();
        }
    }

    /// <summary>
    /// Uses simple geometry to figure out which pizza slice a mouse point (X, Y) is touching.
    /// Returns the slice number (0, 1, 2, ...), or -1 if inside the center Cancel hole or too far outside.
    /// </summary>
    private int HitTestSlice(Point pt)
    {
        if (_slices.Count == 0) return -1;

        // Step 1: Measure distance from the center bullseye using the Pythagorean theorem: sqrt(dx^2 + dy^2)
        double dx = pt.X - Center;
        double dy = pt.Y - Center;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        // Inside the center hole (< 52px) or past the outer rim (+16px forgiveness margin) = no slice
        if (dist < InnerRadius || dist > OuterRadius + 16) return -1;

        // Step 2: Find the clock-hand angle around the center!
        // Math.Atan2 gives an angle in radians where 0 is 3 o'clock.
        // Converting to degrees (* 180 / PI) and adding 90 rotates 0 degrees to 12 o'clock (straight up),
        // sweeping clockwise from 0 to 360 degrees.
        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0;
        if (deg < 0) deg += 360.0;

        // Step 3: Divide the 360-degree circle into equal slices and see which wedge our angle lands in
        double step = 360.0 / _slices.Count;
        int idx = (int)(deg / step);
        return Math.Clamp(idx, 0, _slices.Count - 1);
    }

    /// <summary>
    /// Clears the canvas and paints every donut slice and its two-line text label from scratch.
    /// </summary>
    private void RebuildWheel()
    {
        WheelCanvas.Children.Clear();
        _slicePaths.Clear();

        // Paint the center hub ring orange (Convert) or teal (Tools) and update the file count
        var accent = _mode == WheelMode.Convert ? ConvertAccent : ToolsAccent;
        CenterHub.BorderBrush = accent;
        HubTitle.Foreground = accent;
        HubTitle.Text = _mode == WheelMode.Convert ? "CONVERT" : "TOOLS";
        HubSub.Text = _draggedFiles.Length == 0
            ? "Move over wheel"
            : _draggedFiles.Length == 1
                ? "1 file"
                : $"{_draggedFiles.Length} files";

        // Ask WheelCatalog which slices match the dragged files
        _slices = WheelCatalog.GetSlices(_draggedFiles, _mode);
        if (_slices.Count == 0) return;

        // Each slice gets an equal chunk of the 360-degree circle, with a tiny 1.8-degree gap between wedges
        double step = 360.0 / _slices.Count;
        double gap = _slices.Count > 1 ? 1.8 : 0;

        for (int i = 0; i < _slices.Count; i++)
        {
            // Subtract 90 degrees so slice #0 starts right at 12 o'clock (straight up)
            double startDeg = i * step - 90.0 + gap / 2.0;
            double endDeg = (i + 1) * step - 90.0 - gap / 2.0;

            // Create and place the donut-wedge shape
            var path = new Path
            {
                Data = CreateAnnularSector(startDeg, endDeg, InnerRadius, OuterRadius),
                Fill = SliceIdleFill,
                Stroke = SliceBorderBrush,
                StrokeThickness = 1.2
            };
            WheelCanvas.Children.Add(path);
            _slicePaths.Add(path);

            // Place the text label halfway between startDeg and endDeg, sitting on the LabelRadius ring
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

            // Offset by half the stack's width (38) and height (15) so the text is centered right on (lx, ly)
            Canvas.SetLeft(stack, lx - 38);
            Canvas.SetTop(stack, ly - 15);
            WheelCanvas.Children.Add(stack);
        }

        UpdateHighlight();
    }

    /// <summary>
    /// Lights up whichever slice your cursor is hovering over and updates the center hub preview text.
    /// </summary>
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

    /// <summary>
    /// Draws a single "donut slice" (an annular sector) between two angles and two circle sizes.
    /// Picture tracing 4 corners with a pencil without lifting it:
    ///   1. Start at outer corner p1 -> draw a curved outer arc clockwise to outer corner p2
    ///   2. Draw a straight line inward to inner corner p3
    ///   3. Draw a curved inner arc counter-clockwise back to inner corner p4
    ///   4. Close the shape straight back out to p1!
    /// </summary>
    private static PathGeometry CreateAnnularSector(double startDeg, double endDeg, double rIn, double rOut)
    {
        // Convert degrees into radians (the angle unit Math.Cos and Math.Sin expect)
        double a1 = startDeg * Math.PI / 180.0;
        double a2 = endDeg * Math.PI / 180.0;
        // If a slice is wider than half a circle (> 180 degrees), tell WPF to draw the "long way around" arc
        bool largeArc = (endDeg - startDeg) > 180.0;

        // Calculate the 4 corner coordinates of the donut wedge
        var p1 = new Point(Center + Math.Cos(a1) * rOut, Center + Math.Sin(a1) * rOut); // Outer-start
        var p2 = new Point(Center + Math.Cos(a2) * rOut, Center + Math.Sin(a2) * rOut); // Outer-end
        var p3 = new Point(Center + Math.Cos(a2) * rIn, Center + Math.Sin(a2) * rIn);   // Inner-end
        var p4 = new Point(Center + Math.Cos(a1) * rIn, Center + Math.Sin(a1) * rIn);   // Inner-start

        var fig = new PathFigure { StartPoint = p1, IsClosed = true };
        fig.Segments.Add(new ArcSegment(p2, new Size(rOut, rOut), 0, largeArc, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(p3, true));
        fig.Segments.Add(new ArcSegment(p4, new Size(rIn, rIn), 0, largeArc, SweepDirection.Counterclockwise, true));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze(); // Lock the geometry so WPF renders it at maximum speed
        return geo;
    }
}