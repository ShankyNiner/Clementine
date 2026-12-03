using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Clementine;

public partial class ProgressWindow : Window
{
    private Action? _onCancel;
    private string? _targetPath;
    private bool _isFinished;
    private bool _autoDismiss = true;
    private readonly DispatcherTimer _autoCloseTimer;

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

    public void PositionBottomRight()
    {
        try
        {
            var cursor = Forms.Cursor.Position;
            var screen = Forms.Screen.FromPoint(cursor);
            var areaPx = screen.WorkingArea;

            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double rightDip = areaPx.Right / scaleX;
            double bottomDip = areaPx.Bottom / scaleY;
            double h = ActualHeight > 10 ? ActualHeight : 148;

            Left = rightDip - Width - 10;
            Top = bottomDip - h - 10;
        }
        catch
        {
            var workArea = SystemParameters.WorkArea;
            double h = ActualHeight > 10 ? ActualHeight : 148;
            Left = workArea.Right - Width - 12;
            Top = workArea.Bottom - h - 12;
        }
    }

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
        JobBar.IsIndeterminate = true;
        JobBar.Value = 0;
        JobBar.Foreground = new SolidColorBrush(Color.FromRgb(255, 138, 43));
        ActionBtn.Content = "Cancel";
        ActionBtn.IsEnabled = true;
        CompleteActionsPanel.Visibility = Visibility.Collapsed;
        Show();
        PositionBottomRight();
    }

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

    private void OnToastSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible) PositionBottomRight();
    }

    private void OnToastMouseEnter(object sender, MouseEventArgs e)
    {
        _autoCloseTimer.Stop();
    }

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