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
    private sealed class EditableRow
    {
        public required TextBox KeyBox { get; init; }
        public required TextBox ValueBox { get; init; }
        public required bool IsCustom { get; init; }
    }

    private readonly string[] _files;
    private readonly FileCategory _singleCategory;
    private readonly bool _isBatchMode;
    private readonly CancellationTokenSource _cts = new();

    private MetadataSnapshot? _singleSnapshot;
    private BatchMetadataPreview? _batchPreview;
    private readonly List<EditableRow> _rows = new();

    private bool _scrubAllArmed;
    private bool _stripSensitiveArmed;
    private bool _isReadOnly;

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

    public static MetadataEditSpec? ShowEditor(string filePath, FileCategory category)
    {
        var win = new MetadataEditorWindow([filePath], category, isBatchMode: false);
        return ShowAndBuildSpec(win);
    }

    public static MetadataEditSpec? ShowBatchEditor(string[] files)
    {
        var win = new MetadataEditorWindow(files, FileCategory.Unknown, isBatchMode: true);
        return ShowAndBuildSpec(win);
    }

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

    private void OnScrubAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
            row.ValueBox.Text = string.Empty;

        _scrubAllArmed = true;
        _stripSensitiveArmed = false;
        StripHiddenCheck.IsChecked = true;
        UpdateActionBannerAndSaveButton();
    }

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

    private void OnAddFieldClick(object sender, RoutedEventArgs e)
    {
        AddEditableRow("custom_tag", "", isCustom: true, sensitivityTag: null);
        _rows[^1].KeyBox.Focus();
        _rows[^1].KeyBox.SelectAll();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (_isBatchMode && _batchPreview != null)
            PopulateFromBatch(_batchPreview);
        else if (_singleSnapshot != null)
            PopulateFromSingle(_singleSnapshot);
    }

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