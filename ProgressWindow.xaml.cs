// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// ProgressWindow.xaml.cs powers the progress bar on the notification pill in the
// corner of your screen while Clementine works on your files.
//
// It goes through three visual phases:
//
//   1. Working (Orange): 
//   	  Shows the progress bar, file counter ("2 / 5"), and a Cancel button.
//   2. Done (Green):
//		  Fills the bar to 100%, reveals Open / Reveal / Copy Path buttons,
//        and starts a 4.2-second countdown to auto-close (which pauses the instant
//		  your mouse hovers over the card).
//   3. Error (Pink/Red):
//		  Shows what went wrong and stays on screen until you click Dismiss so you
//		  never miss an error message.
// =============================================================================

using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Clementine;

public partial class ProgressWindow : Window
{
    private Action? _onCancel;                 // Callback wired to App.xaml.cs's CancellationTokenSource.Cancel()
    private string? _targetPath;               // Finished file or Batch folder path for Open / Reveal / Copy Path
    private bool _isFinished;                  // True once the job completes (either success or error)
    private bool _autoDismiss = true;          // Mirrors user's Settings checkbox for auto-closing finished pills
    private readonly DispatcherTimer _autoCloseTimer; // 4.2-second countdown timer after a successful job

    public ProgressWindow()
    {
        InitializeComponent();
        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.2) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };
    }

    /// <summary>
    /// Pins the progress pill neatly into the bottom-right corner of whichever monitor
    /// your mouse cursor is on, staying cleanly above the Windows taskbar and adjusting
    /// for 4K / high-DPI display scaling.
    /// </summary>
    public void PositionBottomRight()
    {
        try
        {
            var cursor = Forms.Cursor.Position;
            var screen = Forms.Screen.FromPoint(cursor);
            // WorkingArea is the screen size MINUS the Windows taskbar so our pill never sits behind the clock
            var areaPx = screen.WorkingArea;

            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double rightDip = areaPx.Right / scaleX;
            double bottomDip = areaPx.Bottom / scaleY;
            double h = ActualHeight > 10 ? ActualHeight : 148;

            // Leave a tidy 10-pixel margin from the right and bottom edges
            Left = rightDip - Width - 10;
            Top = bottomDip - h - 10;
        }
        catch
        {
            // Fallback to the primary monitor's work area if multi-monitor detection fails
            var workArea = SystemParameters.WorkArea;
            double h = ActualHeight > 10 ? ActualHeight : 148;
            Left = workArea.Right - Width - 12;
            Top = workArea.Bottom - h - 12;
        }
    }

    /// <summary>
    /// Prepares the pill in its orange "Working..." state and shows it in the corner.
    /// </summary>
    public void BeginJob(string title, int totalFiles, Action onCancel, bool autoDismiss = true)
    {
        _onCancel = onCancel;
        _autoDismiss = autoDismiss;
        _isFinished = false;
        _targetPath = null;
        TitleText.Text = title;
        TitleText.Foreground = new SolidColorBrush(Color.FromRgb(255, 138, 43));
        CountText.Text = totalFiles > 1 ? $"1 / {totalFiles}" : "1 file";
        DetailText.Text = "Starting...";
        // "IsIndeterminate = true" makes the bar animate back and forth until we get an exact percentage
        JobBar.IsIndeterminate = true;
        JobBar.Value = 0;
        JobBar.Foreground = new SolidColorBrush(Color.FromRgb(255, 138, 43));
        ActionBtn.Content = "Cancel";
        ActionBtn.IsEnabled = true;
        CompleteActionsPanel.Visibility = Visibility.Collapsed;
        Show();
        PositionBottomRight();
    }

    /// <summary>
    /// Updates the progress bar and status message live while a conversion runs.
    /// Uses Dispatcher.BeginInvoke so background worker threads can safely update this UI window!
    /// </summary>
    public void UpdateProgress(JobProgress progress)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isFinished) return;
            DetailText.Text = progress.StatusText;
            CountText.Text = progress.TotalFiles > 1
                ? $"{progress.CurrentIndex} / {progress.TotalFiles}"
                : "1 file";

            if (progress.Percent.HasValue)
            {
                JobBar.IsIndeterminate = false;
                JobBar.Value = progress.Percent.Value;
            }
            else
            {
                JobBar.IsIndeterminate = true;
            }
        });
    }

    /// <summary>
    /// Switches the pill to green "DONE", reveals Open/Reveal/Copy Path buttons if an output
    /// file/folder exists, and begins the 4.2-second auto-dismiss timer (unless mouse is hovering).
    /// </summary>
    public void CompleteSuccess(string message, string? revealPath)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isFinished = true;
            _targetPath = revealPath;
            TitleText.Text = "DONE";
            TitleText.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));
            DetailText.Text = message;
            JobBar.IsIndeterminate = false;
            JobBar.Value = 100;
            JobBar.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));
            ActionBtn.Content = "Close";
            ActionBtn.IsEnabled = true;

            if (JobHistoryStore.PathExists(_targetPath))
            {
                CompleteActionsPanel.Visibility = Visibility.Visible;
            }

            if (_autoDismiss && !IsMouseOver)
            {
                _autoCloseTimer.Start();
            }
        });
    }

    /// <summary>
    /// Switches the pill to pink/red "ERROR". Notice we do NOT start the auto-close timer here
    /// so the user actually gets a chance to read what went wrong!
    /// </summary>
    public void CompleteError(string errorMessage)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isFinished = true;
            TitleText.Text = "ERROR";
            TitleText.Foreground = new SolidColorBrush(Color.FromRgb(247, 118, 142));
            DetailText.Text = errorMessage;
            JobBar.IsIndeterminate = false;
            JobBar.Value = 0;
            ActionBtn.Content = "Dismiss";
            ActionBtn.IsEnabled = true;
            CompleteActionsPanel.Visibility = Visibility.Collapsed;
        });
    }

    /// <summary>Re-pins the pill to the bottom-right corner if its height grows or shrinks.</summary>
    private void OnToastSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible) PositionBottomRight();
    }

    /// <summary>Pauses the auto-close countdown as soon as your mouse cursor hovers over the pill.</summary>
    private void OnToastMouseEnter(object sender, MouseEventArgs e)
    {
        _autoCloseTimer.Stop();
    }

    /// <summary>Resumes the auto-close countdown once your mouse leaves a finished green pill.</summary>
    private void OnToastMouseLeave(object sender, MouseEventArgs e)
    {
        if (_isFinished && _autoDismiss && TitleText.Text == "DONE")
        {
            _autoCloseTimer.Start();
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        JobHistoryStore.OpenTarget(_targetPath);
        Close();
    }

    private void OnRevealClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        JobHistoryStore.RevealTarget(_targetPath);
        Close();
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_targetPath)) return;
        try
        {
            Clipboard.SetText(_targetPath);
            CopyPathBtn.Content = "Copied!";
        }
        catch { }
    }

    /// <summary>
    /// Dual-purpose button: while a job is running, clicking it sends the Cancel signal to stop
    /// FFmpeg/ImageMagick; once the job is done, clicking it simply closes the pill.
    /// </summary>
    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        if (!_isFinished)
        {
            ActionBtn.IsEnabled = false;
            DetailText.Text = "Cancelling...";
            _onCancel?.Invoke();
        }
        else
        {
            Close();
        }
    }
}