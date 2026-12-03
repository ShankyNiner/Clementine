using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Clementine;

public partial class QuickToolDialog : Window
{
    private string? _selectedChoice;
    private string? _openUrl;

    private QuickToolDialog()
    {
        InitializeComponent();
    }

    public static long? AskTargetSizeBytes(string title, long originalBytes, bool defaultKb)
    {
        var dlg = new QuickToolDialog();
        dlg.HeaderText.Text = title.ToUpperInvariant();
        dlg.SubText.Text = $"Original size: {FormatBytes(originalBytes)}. Enter your target file size:";
        dlg.SizePanel.Visibility = Visibility.Visible;

        if (defaultKb)
        {
            dlg.UnitCombo.SelectedIndex = 0; // KB
            long suggestedKb = Math.Max(50, (long)Math.Round(originalBytes / 1024.0 * 0.45));
            dlg.SizeInput.Text = suggestedKb.ToString(CultureInfo.InvariantCulture);
            dlg.AddSizePresets([("100 KB", "100", 0), ("250 KB", "250", 0), ("500 KB", "500", 0), ("1 MB", "1", 1)]);
        }
        else
        {
            dlg.UnitCombo.SelectedIndex = 1; // MB
            double suggestedMb = Math.Max(0.5, Math.Round(originalBytes / (1024.0 * 1024.0) * 0.45, 1));
            dlg.SizeInput.Text = suggestedMb.ToString("0.#", CultureInfo.InvariantCulture);
            dlg.AddSizePresets([("2 MB", "2", 1), ("8 MB", "8", 1), ("10 MB", "10", 1), ("25 MB", "25", 1)]);
        }

        dlg.SizeInput.SelectAll();
        dlg.SizeInput.Focus();

        if (dlg.ShowDialog() == true &&
            double.TryParse(dlg.SizeInput.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
            val > 0)
        {
            long mult = dlg.UnitCombo.SelectedIndex == 0 ? 1024L : 1024L * 1024L;
            return Math.Max(8192L, (long)(val * mult));
        }
        return null;
    }

    public static string? AskChoice(string title, string subtitle, IReadOnlyList<(string Id, string Label)> options)
    {
        var dlg = new QuickToolDialog();
        dlg.HeaderText.Text = title.ToUpperInvariant();
        dlg.SubText.Text = subtitle;
        dlg.ChoicePanel.Visibility = Visibility.Visible;
        dlg.OkBtn.Visibility = Visibility.Collapsed;

        foreach (var (id, label) in options)
        {
            var btn = new Button
            {
                Content = label,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Color.FromRgb(26, 31, 42)),
                Foreground = new SolidColorBrush(Color.FromRgb(232, 236, 242)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(46, 54, 71)),
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                dlg._selectedChoice = id;
                dlg.DialogResult = true;
                dlg.Close();
            };
            dlg.ChoicePanel.Children.Add(btn);
        }

        return dlg.ShowDialog() == true ? dlg._selectedChoice : null;
    }

    public static void ShowQrResult(string decodedText, string? firstUrl)
    {
        var dlg = new QuickToolDialog();
        dlg.HeaderText.Text = "QR CODE DECODED";
        dlg.SubText.Text = "Copied to clipboard automatically.";
        dlg.QrPanel.Visibility = Visibility.Visible;
        dlg.QrResultBox.Text = decodedText;
        dlg.CancelBtn.Visibility = Visibility.Collapsed;
        dlg.OkBtn.Content = "Close";

        if (!string.IsNullOrWhiteSpace(firstUrl))
        {
            dlg._openUrl = firstUrl;
            dlg.ExtraBtn.Visibility = Visibility.Visible;
        }

        try { Clipboard.SetText(decodedText); } catch { }
        dlg.ShowDialog();
    }

    private void AddSizePresets(IEnumerable<(string Label, string Value, int UnitIdx)> presets)
    {
        foreach (var (label, val, unitIdx) in presets)
        {
            var chip = new Button
            {
                Content = label,
                Background = new SolidColorBrush(Color.FromRgb(28, 33, 44)),
                Foreground = new SolidColorBrush(Color.FromRgb(184, 192, 204)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(45, 52, 69)),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 11,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            chip.Click += (_, _) =>
            {
                SizeInput.Text = val;
                UnitCombo.SelectedIndex = unitIdx;
            };
            PresetWrap.Children.Add(chip);
        }
    }

    private void OnExtraClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_openUrl))
        {
            Process.Start(new ProcessStartInfo(_openUrl) { UseShellExecute = true });
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / 1024.0:F1} KB";
    }
}