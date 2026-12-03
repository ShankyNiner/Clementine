using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Clementine;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _recentMenu;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _ecoItem;
    private readonly ToolStripMenuItem _balancedItem;
    private readonly ToolStripMenuItem _turboItem;

    public event Action? OpenRequested;
    public event Action? QuitRequested;
    public event Action? ClearHistoryRequested;
    public event Action<PerformanceProfile>? ProfileChanged;
    public event Action<bool>? StartupToggled;

    public TrayService(AppSettings settings)
    {
        var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? string.Empty) ?? SystemIcons.Application;

        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Open Clementine", null, (_, _) => OpenRequested?.Invoke())
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        menu.Items.Add(openItem);

        _recentMenu = new ToolStripMenuItem("Recent Jobs");
        menu.Items.Add(_recentMenu);
        menu.Items.Add(new ToolStripSeparator());

        var perfMenu = new ToolStripMenuItem("Performance Profile");
        _ecoItem = new ToolStripMenuItem("Eco (25% threads + EcoQoS)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Eco));
        _balancedItem = new ToolStripMenuItem("Balanced (50% threads)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Balanced));
        _turboItem = new ToolStripMenuItem("Turbo (Max threads)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Turbo));
        perfMenu.DropDownItems.AddRange([_ecoItem, _balancedItem, _turboItem]);
        menu.Items.Add(perfMenu);

        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = AppSettings.IsStartWithWindowsEnabled()
        };
        _startupItem.Click += (_, _) => StartupToggled?.Invoke(_startupItem.Checked);
        menu.Items.Add(_startupItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit Clementine", null, (_, _) => QuitRequested?.Invoke()));

        _notifyIcon = new NotifyIcon
        {
            Icon = icon,
            Text = TruncateTooltip(settings.GetHotkeyLabels().TrayTooltip),
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();

        SyncState(settings, _startupItem.Checked);
        UpdateRecentJobs([]);
    }

    public void SyncState(AppSettings settings, bool startWithWindows)
    {
        _ecoItem.Checked = settings.Profile == PerformanceProfile.Eco;
        _balancedItem.Checked = settings.Profile == PerformanceProfile.Balanced;
        _turboItem.Checked = settings.Profile == PerformanceProfile.Turbo;
        _startupItem.Checked = startWithWindows;
        _notifyIcon.Text = TruncateTooltip(settings.GetHotkeyLabels().TrayTooltip);
    }

    public void UpdateRecentJobs(IReadOnlyList<JobHistoryEntry> entries)
    {
        _recentMenu.DropDownItems.Clear();

        if (entries.Count == 0)
        {
            _recentMenu.DropDownItems.Add(new ToolStripMenuItem("(No recent jobs yet)") { Enabled = false });
            return;
        }

        foreach (var entry in entries.Take(10))
        {
            string prefix = entry.IsSuccess ? $"[{entry.Timestamp:HH:mm}]" : "[ERR]";
            string label = $"{prefix} {entry.ActionLabel} — {entry.Summary}";
            if (label.Length > 68) label = label[..65] + "...";

            var jobItem = new ToolStripMenuItem(label);

            if (JobHistoryStore.PathExists(entry.OutputPath))
            {
                string target = entry.OutputPath!;
                jobItem.DropDownItems.Add(new ToolStripMenuItem("Open", null, (_, _) => JobHistoryStore.OpenTarget(target)));
                jobItem.DropDownItems.Add(new ToolStripMenuItem("Reveal in Explorer", null, (_, _) => JobHistoryStore.RevealTarget(target)));
                jobItem.DropDownItems.Add(new ToolStripMenuItem("Copy Path", null, (_, _) =>
                {
                    try { Clipboard.SetText(target); } catch { }
                }));
            }
            else
            {
                jobItem.DropDownItems.Add(new ToolStripMenuItem(entry.IsSuccess ? "(Output moved or deleted)" : "(Job did not complete)") { Enabled = false });
            }

            _recentMenu.DropDownItems.Add(jobItem);
        }

        _recentMenu.DropDownItems.Add(new ToolStripSeparator());
        _recentMenu.DropDownItems.Add(new ToolStripMenuItem("Clear History", null, (_, _) => ClearHistoryRequested?.Invoke()));
    }

    public void ShowToast(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
    }

    private static string TruncateTooltip(string text) =>
        text.Length <= 62 ? text : text[..62];

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}