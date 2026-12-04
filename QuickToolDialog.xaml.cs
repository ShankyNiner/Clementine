// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// QuickToolDialog.xaml.cs is the quick-question selector behind our
// shape-shifting popup card.
// Notice its constructor is "private". Other files aren't meant to build this
// window manually. Instead, they call one of three static recipes:
//   1. QuickToolDialog.AskTargetSizeBytes(...) -> asks for a compression size in KB/MB
//   2. QuickToolDialog.AskChoice(...)          -> asks you to pick from a list of buttons
//   3. QuickToolDialog.ShowQrResult(...)       -> shows decoded QR text & copies it for you
// =============================================================================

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
    private string? _selectedChoice; // Stores the ID of whichever option button the user clicked
    private string? _openUrl;        // Stores the first web link found inside a scanned QR code

    // Private constructor forces callers to use our clean static helper methods below
    private QuickToolDialog()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Pops up the Target Size dialog (used by the Compress tool) and returns the chosen
    /// target size in raw bytes—or "null" if the user clicked Cancel.
    /// </summary>
    public static long? AskTargetSizeBytes(string title, long originalBytes, bool defaultKb)
    {
        var dlg = new QuickToolDialog();
        dlg.HeaderText.Text = title.ToUpperInvariant();
        dlg.SubText.Text = $"Original size: {FormatBytes(originalBytes)}. Enter your target file size:";
        dlg.SizePanel.Visibility = Visibility.Visible;

        if (defaultKb)
        {
            // Images default to KB and suggest ~45% of the original file size (at least 50 KB)
            dlg.UnitCombo.SelectedIndex = 0; // KB
            long suggestedKb = Math.Max(50, (long)Math.Round(originalBytes / 1024.0 * 0.45));
            dlg.SizeInput.Text = suggestedKb.ToString(CultureInfo.InvariantCulture);
            dlg.AddSizePresets([("100 KB", "100", 0), ("250 KB", "250", 0), ("500 KB", "500", 0), ("1 MB", "1", 1)]);
        }
        else
        {
            // Videos, Audio, and PDFs default to MB and suggest ~45% of the original size (at least 0.5 MB)
            dlg.UnitCombo.SelectedIndex = 1; // MB
            double suggestedMb = Math.Max(0.5, Math.Round(originalBytes / (1024.0 * 1024.0) * 0.45, 1));
            dlg.SizeInput.Text = suggestedMb.ToString("0.#", CultureInfo.InvariantCulture);
            // Handy presets like Discord's classic 8 MB / 10 MB and email's 25 MB upload limits
            dlg.AddSizePresets([("2 MB", "2", 1), ("8 MB", "8", 1), ("10 MB", "10", 1), ("25 MB", "25", 1)]);
        }

        // Highlight the suggested number right away so you can immediately type a new number or hit Enter
        dlg.SizeInput.SelectAll();
        dlg.SizeInput.Focus();

        // ShowDialog() pauses here until the user clicks Run (true) or Cancel (false)
        if (dlg.ShowDialog() == true &&
            double.TryParse(dlg.SizeInput.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
            val > 0)
        {
            // Convert KB (x 1,024) or MB (x 1,048,576) into exact bytes, enforcing an 8 KB safety floor
            long mult = dlg.UnitCombo.SelectedIndex == 0 ? 1024L : 1024L * 1024L;
            return Math.Max(8192L, (long)(val * mult));
        }
        return null;
    }

    /// <summary>
    /// Pops up a clean list of clickable option buttons (used by Video Speed and Audio Channels).
    /// Returns the chosen option's secret ID (e.g. "0.5" or "mono"), or null if canceled.
    /// </summary>
    public static string? AskChoice(string title, string subtitle, IReadOnlyList<(string Id, string Label)> options)
    {
        var dlg = new QuickToolDialog();
        dlg.HeaderText.Text = title.ToUpperInvariant();
        dlg.SubText.Text = subtitle;
        dlg.ChoicePanel.Visibility = Visibility.Visible;
        dlg.OkBtn.Visibility = Visibility.Collapsed; // No "Run" button needed — clicking any option runs it immediately!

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

    /// <summary>
    /// Displays the decoded message from a QR code image, automatically copies it to your
    /// Windows clipboard, and shows an "Open Link" button if a web URL was detected.
    /// </summary>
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

    /// <summary>
    /// Creates small clickable preset "chip" buttons (like "250 KB" or "8 MB") that fill in
    /// the size box and switch the KB/MB dropdown with a single click.
    /// </summary>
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

    /// <summary>Opens the scanned QR code's website in your default web browser.</summary>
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

    /// <summary>Turns a raw byte count (like 2,621,440) into friendly text ("2.50 MB" or "180.5 KB").</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / 1024.0:F1} KB";
    }
}