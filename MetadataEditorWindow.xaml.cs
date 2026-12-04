// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// MetadataEditorWindow.xaml.cs is the brain behind Metadata Studio.
//
// It adapts automatically depending on whether you dropped 1 file or
// a whole batch of files:
//   - Single-File Mode (ShowEditor):
//       Reads every existing tag from that file, highlights any GPS/Device/PII
//       warnings in red or orange, and lets you edit, add custom tags, strip
//       sensitive fields, or wipe everything clean.
//   - Batch Mode (ShowBatchEditor):
//       Scans all dropped files, shows a privacy summary for each file on the
//       right, and lets you either apply shared tags across the whole batch
//       (while leaving blank boxes untouched!) or scrub the entire batch in
//       one click.
//
// Just like every other Clementine studio, it NEVER overwrites your originals—
// it returns a MetadataEditSpec recipe so MetadataEngine saves clean copies.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Path = System.IO.Path;

namespace Clementine;

public partial class MetadataEditorWindow : Window
{
    /// <summary>Keeps track of one editable row's Key textbox, Value textbox, and whether the user added it as a custom tag.</summary>
    private sealed class EditableRow
    {
        public required TextBox KeyBox { get; init; }
        public required TextBox ValueBox { get; init; }
        public required bool IsCustom { get; init; }
    }

    private readonly string[] _files;
    private readonly FileCategory _singleCategory;
    private readonly bool _isBatchMode;
    private readonly CancellationTokenSource _cts = new(); // Cancels background scanning if user closes window early

    private MetadataSnapshot? _singleSnapshot;    // Original scanned metadata for 1 file (also used by Reset button)
    private BatchMetadataPreview? _batchPreview;  // Original scanned summary for multiple files
    private readonly List<EditableRow> _rows = new();

    private bool _scrubAllArmed;        // True when the user clicked "Scrub All Metadata"
    private bool _stripSensitiveArmed;  // True when the user clicked "Strip GPS & Device Info"
    private bool _isReadOnly;           // True for formats like .txt or .zip that cannot store embedded metadata

    private MetadataEditorWindow(string[] files, FileCategory singleCategory, bool isBatchMode)
    {
        InitializeComponent();
        _files = files;
        _singleCategory = singleCategory;
        _isBatchMode = isBatchMode;

        if (_isBatchMode)
        {
            Title = $"Clementine — Batch Metadata Studio ({files.Length} files)";
            HeaderTitleText.Text = "BATCH METADATA STUDIO";
            FileSubtitleText.Text = $"{files.Length} files selected — exports will be placed into a Batch folder";
            LeftPaneTitleText.Text = "SHARED TAGS TO APPLY";
            RightPaneTitleText.Text = "BATCH FILES & PRIVACY SCAN";
            BatchHintBorder.Visibility = Visibility.Visible;
        }
        else
        {
            Title = $"Clementine — Metadata Studio ({Path.GetFileName(files[0])})";
            FileSubtitleText.Text = $"{Path.GetFileName(files[0])}  |  {singleCategory}";
            // Only images carry hidden EXIF camera baggage outside the editable fields
            if (singleCategory != FileCategory.Image)
                StripHiddenCheck.Visibility = Visibility.Collapsed;
        }

        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
        };
    }

    /// <summary>Opens Metadata Studio for a single file and returns the edit recipe (or null if canceled).</summary>
    public static MetadataEditSpec? ShowEditor(string filePath, FileCategory category)
    {
        var win = new MetadataEditorWindow([filePath], category, isBatchMode: false);
        return ShowAndBuildSpec(win);
    }

    /// <summary>Opens Batch Metadata Studio for multiple files and returns the batch recipe (or null if canceled).</summary>
    public static MetadataEditSpec? ShowBatchEditor(string[] files)
    {
        var win = new MetadataEditorWindow(files, FileCategory.Unknown, isBatchMode: true);
        return ShowAndBuildSpec(win);
    }

    /// <summary>Shows the dialog and translates all user inputs into a clean MetadataEditSpec for MetadataEngine.</summary>
    private static MetadataEditSpec? ShowAndBuildSpec(MetadataEditorWindow win)
    {
        if (win.ShowDialog() != true) return null;

        var fields = win._rows
            .Select(r => new MetadataEntry(r.KeyBox.Text.Trim(), r.ValueBox.Text, IsCustom: r.IsCustom))
            .Where(e => !string.IsNullOrWhiteSpace(e.Key))
            .ToList();

        bool stripHidden = win._scrubAllArmed || win._stripSensitiveArmed || win.StripHiddenCheck.IsChecked == true;
        var mode = win._scrubAllArmed
            ? MetadataEditMode.ScrubAll
            : win._isBatchMode
                ? MetadataEditMode.BatchMerge
                : MetadataEditMode.ReplaceAll;

        string suffix = win._scrubAllArmed
            ? "_scrubbed"
            : win._stripSensitiveArmed ? "_cleaned" : "_meta";

        return new MetadataEditSpec(
            ScrubAll: win._scrubAllArmed,
            StripHiddenExtras: stripHidden,
            Fields: fields,
            OutputSuffix: suffix,
            Mode: mode,
            StripSensitiveTags: win._stripSensitiveArmed);
    }

    /// <summary>Runs the metadata scan in the background right after the window opens so the UI never freezes.</summary>
    private async Task LoadAsync()
    {
        try
        {
            if (_isBatchMode)
            {
                _batchPreview = await MetadataProcessor.ReadBatchPreviewAsync(_files, _cts.Token);
                PopulateFromBatch(_batchPreview);
            }
            else
            {
                _singleSnapshot = await MetadataProcessor.ReadAsync(_files[0], _singleCategory, _cts.Token);
                PopulateFromSingle(_singleSnapshot);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Fills both columns and the top Privacy Badge for a single file.</summary>
    private void PopulateFromSingle(MetadataSnapshot snap)
    {
        _scrubAllArmed = false;
        _stripSensitiveArmed = false;
        _isReadOnly = !snap.IsEditable;

        AddFieldBtn.Visibility = snap.SupportsCustomKeys ? Visibility.Visible : Visibility.Collapsed;

        SetPrivacyBadge(snap.HasGpsData, snap.HasSensitiveData, _isReadOnly,
            gpsText: "GPS LOCATION DETECTED",
            sensText: "DEVICE / AUTHOR TAGS FOUND",
            cleanText: "NO GPS / SENSITIVE TAGS");

        FieldsStack.Children.Clear();
        _rows.Clear();

        if (_isReadOnly)
        {
            ShowReadOnlyMessage("This file format does not support embedded metadata editing.\nRead-only file properties are shown on the right.");
        }
        else
        {
            ScrubAllBtn.IsEnabled = true;
            StripSensitiveBtn.IsEnabled = true;
            SaveBtn.IsEnabled = true;

            foreach (var entry in snap.EditableFields)
                AddEditableRow(entry.Key, entry.Value, isCustom: entry.IsCustom, entry.SensitivityTag);
        }

        PopulateRightDetails(snap.RawDetails);
        UpdateActionBannerAndSaveButton();
    }

    /// <summary>Fills both columns and the top Privacy Badge for a multi-file batch scan.</summary>
    private void PopulateFromBatch(BatchMetadataPreview batch)
    {
        _scrubAllArmed = false;
        _stripSensitiveArmed = false;
        _isReadOnly = batch.EditableCount == 0;

        StripHiddenCheck.Visibility = batch.ContainsImages ? Visibility.Visible : Visibility.Collapsed;
        AddFieldBtn.Visibility = _isReadOnly ? Visibility.Collapsed : Visibility.Visible;

        string skippedNote = batch.EditableCount < batch.TotalFiles
            ? $" ({batch.TotalFiles - batch.EditableCount} read-only skipped)"
            : "";
        FileSubtitleText.Text = $"{batch.EditableCount} editable file(s){skippedNote} — exports saved to a Batch folder";

        SetPrivacyBadge(batch.GpsFileCount > 0, batch.SensitiveFileCount > 0, _isReadOnly,
            gpsText: $"GPS FOUND IN {batch.GpsFileCount}/{batch.EditableCount} FILE(S)",
            sensText: $"SENSITIVE TAGS IN {batch.SensitiveFileCount}/{batch.EditableCount} FILE(S)",
            cleanText: $"ALL {batch.EditableCount} FILE(S) CLEAN");

        FieldsStack.Children.Clear();
        _rows.Clear();

        if (_isReadOnly)
        {
            BatchHintBorder.Visibility = Visibility.Collapsed;
            ShowReadOnlyMessage("None of the selected files support embedded metadata editing.");
        }
        else
        {
            ScrubAllBtn.IsEnabled = true;
            StripSensitiveBtn.IsEnabled = true;
            SaveBtn.IsEnabled = true;

            foreach (var entry in batch.SuggestedFields)
                AddEditableRow(entry.Key, entry.Value, isCustom: false, entry.SensitivityTag);
        }

        PopulateRightDetails(batch.FileSummaries);
        UpdateActionBannerAndSaveButton();
    }

    /// <summary>Disables editing buttons cleanly when inspecting a format that only has read-only file info.</summary>
    private void ShowReadOnlyMessage(string text)
    {
        FieldsStack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 160, 178)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        ScrubAllBtn.IsEnabled = false;
        StripSensitiveBtn.IsEnabled = false;
        SaveBtn.IsEnabled = false;
        SaveBtn.Content = "Read-Only";
    }

    /// <summary>Colors the top-right Privacy Badge: Red for GPS, Orange for Device/Author PII, Green for Clean, Gray for Read-Only.</summary>
    private void SetPrivacyBadge(bool hasGps, bool hasSens, bool isReadOnly, string gpsText, string sensText, string cleanText)
    {
        if (isReadOnly)
        {
            PrivacyBadge.Background = new SolidColorBrush(Color.FromRgb(28, 33, 44));
            PrivacyBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(45, 52, 69));
            PrivacyBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(148, 160, 178));
            PrivacyBadgeText.Text = "READ-ONLY FILE INFO";
        }
        else if (hasGps)
        {
            PrivacyBadge.Background = new SolidColorBrush(Color.FromRgb(58, 28, 36));
            PrivacyBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(180, 68, 92));
            PrivacyBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(255, 160, 176));
            PrivacyBadgeText.Text = gpsText;
        }
        else if (hasSens)
        {
            PrivacyBadge.Background = new SolidColorBrush(Color.FromRgb(52, 38, 22));
            PrivacyBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(150, 96, 36));
            PrivacyBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(255, 168, 88));
            PrivacyBadgeText.Text = sensText;
        }
        else
        {
            PrivacyBadge.Background = new SolidColorBrush(Color.FromRgb(24, 42, 34));
            PrivacyBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(58, 108, 82));
            PrivacyBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(158, 206, 106));
            PrivacyBadgeText.Text = cleanText;
        }
    }

    /// <summary>Renders the right-hand list of raw EXIF/stream details (or batch file summaries) with optional GPS/DEVICE/PII pills.</summary>
    private void PopulateRightDetails(IReadOnlyList<MetadataEntry> items)
    {
        RawDetailsStack.Children.Clear();
        foreach (var raw in items)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

            if (!string.IsNullOrEmpty(raw.SensitivityTag))
            {
                var pill = new Border
                {
                    Background = raw.SensitivityTag == "GPS"
                        ? new SolidColorBrush(Color.FromRgb(74, 30, 42))
                        : new SolidColorBrush(Color.FromRgb(58, 42, 22)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = raw.SensitivityTag,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = raw.SensitivityTag == "GPS"
                            ? new SolidColorBrush(Color.FromRgb(255, 160, 176))
                            : new SolidColorBrush(Color.FromRgb(255, 168, 88))
                    }
                };
                DockPanel.SetDock(pill, Dock.Left);
                row.Children.Add(pill);
            }

            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = raw.Key,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(132, 145, 168))
            });
            content.Children.Add(new TextBlock
            {
                Text = raw.Value,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(220, 226, 236)),
                TextWrapping = TextWrapping.Wrap
            });
            row.Children.Add(content);

            RawDetailsStack.Children.Add(row);
        }
    }

    /// <summary>
    /// Adds one editable metadata row to the left column:
    ///   [ Tag Name (read-only unless custom) ]  [ Value Input Box ]  [ × Clear/Remove ]
    /// If the user starts typing a value after arming "Scrub All", we automatically disarm Scrub All
    /// so their newly typed tag won't get wiped out!
    /// </summary>
    private void AddEditableRow(string key, string value, bool isCustom, string? sensitivityTag)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

        var keyBox = new TextBox
        {
            Text = key,
            IsReadOnly = !isCustom,
            Padding = new Thickness(6, 5, 6, 5),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Background = isCustom
                ? new SolidColorBrush(Color.FromRgb(15, 18, 25))
                : new SolidColorBrush(Color.FromRgb(20, 24, 34)),
            Foreground = sensitivityTag == "GPS"
                ? new SolidColorBrush(Color.FromRgb(255, 160, 176))
                : sensitivityTag != null
                    ? new SolidColorBrush(Color.FromRgb(255, 180, 102))
                    : new SolidColorBrush(Color.FromRgb(166, 178, 198)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 49, 66)),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(keyBox, 0);

        var valBox = new TextBox
        {
            Text = value,
            Padding = new Thickness(7, 5, 7, 5),
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(15, 18, 25)),
            Foreground = new SolidColorBrush(Color.FromRgb(232, 236, 242)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(48, 56, 74)),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        valBox.TextChanged += (_, _) =>
        {
            if (_scrubAllArmed && !string.IsNullOrWhiteSpace(valBox.Text))
            {
                _scrubAllArmed = false;
                UpdateActionBannerAndSaveButton();
            }
        };
        Grid.SetColumn(valBox, 2);

        var clearBtn = new Button
        {
            Content = "\u00D7",
            Width = 24,
            Height = 24,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Color.FromRgb(40, 26, 34)),
            Foreground = new SolidColorBrush(Color.FromRgb(247, 178, 189)),
            BorderBrush = Brushes.Transparent,
            ToolTip = isCustom ? "Remove field" : "Clear value"
        };
        Grid.SetColumn(clearBtn, 3);

        var rowModel = new EditableRow { KeyBox = keyBox, ValueBox = valBox, IsCustom = isCustom };
        _rows.Add(rowModel);

        clearBtn.Click += (_, _) =>
        {
            if (isCustom)
            {
                _rows.Remove(rowModel);
                FieldsStack.Children.Remove(grid);
            }
            else
            {
                valBox.Text = string.Empty;
            }
        };

        grid.Children.Add(keyBox);
        grid.Children.Add(valBox);
        grid.Children.Add(clearBtn);
        FieldsStack.Children.Add(grid);
    }

    // =========================================================================
    // ACTION BUTTON HANDLERS (SCRUB ALL / STRIP SENSITIVE / ADD / RESET / SAVE)
    // =========================================================================

    /// <summary>Clears every visible textbox and arms Full Scrub mode (wipes all embedded tags on save).</summary>
    private void OnScrubAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
            row.ValueBox.Text = string.Empty;

        _scrubAllArmed = true;
        _stripSensitiveArmed = false;
        StripHiddenCheck.IsChecked = true;
        UpdateActionBannerAndSaveButton();
    }

    /// <summary>Clears only privacy-sensitive fields (GPS, camera/device, author/software) while leaving Title/Description intact.</summary>
    private void OnStripSensitiveClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            var (sens, _) = MetadataProcessor.ClassifySensitivity(row.KeyBox.Text);
            if (sens) row.ValueBox.Text = string.Empty;
        }
        _scrubAllArmed = false;
        _stripSensitiveArmed = true;
        StripHiddenCheck.IsChecked = true;
        UpdateActionBannerAndSaveButton();
    }

    /// <summary>Appends a brand-new custom key/value row and highlights "custom_tag" so you can type a name right away.</summary>
    private void OnAddFieldClick(object sender, RoutedEventArgs e)
    {
        AddEditableRow("custom_tag", "", isCustom: true, sensitivityTag: null);
        _rows[^1].KeyBox.Focus();
        _rows[^1].KeyBox.SelectAll();
    }

    /// <summary>Undoes all unsaved edits in the window by reloading the original scanned snapshot.</summary>
    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (_isBatchMode && _batchPreview != null)
            PopulateFromBatch(_batchPreview);
        else if (_singleSnapshot != null)
            PopulateFromSingle(_singleSnapshot);
    }

    /// <summary>Updates the warning banner and colors the Save button orange when a scrub/strip operation is armed.</summary>
    private void UpdateActionBannerAndSaveButton()
    {
        if (_isReadOnly) return;

        if (_scrubAllArmed)
        {
            ActionBannerText.Visibility = Visibility.Visible;
            ActionBannerText.Foreground = new SolidColorBrush(Color.FromRgb(247, 178, 189));
            ActionBannerText.Text = _isBatchMode ? "BATCH FULL SCRUB ARMED" : "FULL SCRUB ARMED";
            SaveBtn.Content = _isBatchMode
                ? $"Scrub {_batchPreview?.EditableCount ?? _files.Length} File(s)"
                : "Scrub & Save Copy";
            SaveBtn.Background = new SolidColorBrush(Color.FromRgb(255, 138, 43));
            SaveBtn.BorderBrush = SaveBtn.Background;
        }
        else if (_stripSensitiveArmed)
        {
            ActionBannerText.Visibility = Visibility.Visible;
            ActionBannerText.Foreground = new SolidColorBrush(Color.FromRgb(255, 168, 88));
            ActionBannerText.Text = "STRIP GPS & DEVICE ARMED";
            SaveBtn.Content = _isBatchMode
                ? $"Clean {_batchPreview?.EditableCount ?? _files.Length} File(s)"
                : "Clean & Save Copy";
            SaveBtn.Background = new SolidColorBrush(Color.FromRgb(255, 138, 43));
            SaveBtn.BorderBrush = SaveBtn.Background;
        }
        else
        {
            ActionBannerText.Visibility = Visibility.Collapsed;
            SaveBtn.Content = _isBatchMode
                ? $"Apply to {_batchPreview?.EditableCount ?? _files.Length} File(s)"
                : "Save Metadata Copy";
            SaveBtn.Background = new SolidColorBrush(Color.FromRgb(64, 196, 214));
            SaveBtn.BorderBrush = SaveBtn.Background;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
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