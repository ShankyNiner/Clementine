// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// TrayService.cs is the tiny orange clementine icon sitting down in the
// bottom-right corner of Windows (in the System Tray, next to the clock).
//
// Even when you close the main Clementine window, this tray icon stays awake:
//
//   - Double-click it -> opens the main Clementine Control Window
//   - Right-click it  -> shows a quick menu for Recent Jobs, Eco/Balanced/Turbo
//                        speed modes, "Start with Windows", and Quit
//   - Hover over it   -> reminds you of your current drag hotkeys
// =============================================================================

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Clementine;

/// <summary>
/// Manages Clementine's Windows System Tray icon and its right-click menu.
/// Uses Windows Forms' NotifyIcon because WPF does not include a built-in tray icon control.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;          // The actual little orange icon in the taskbar corner
    private readonly ToolStripMenuItem _recentMenu;   // Submenu listing the last 10 jobs
    private readonly ToolStripMenuItem _startupItem;  // Checkbox for "Start with Windows"
    private readonly ToolStripMenuItem _ecoItem;      // Checkmark option for Eco mode
    private readonly ToolStripMenuItem _balancedItem; // Checkmark option for Balanced mode
    private readonly ToolStripMenuItem _turboItem;    // Checkmark option for Turbo mode

    // Events that shout back to App.xaml.cs whenever the user clicks a tray menu item
    public event Action? OpenRequested;
    public event Action? QuitRequested;
    public event Action? ClearHistoryRequested;
    public event Action<PerformanceProfile>? ProfileChanged;
    public event Action<bool>? StartupToggled;

    /// <summary>
    /// Builds the tray icon and wires up every item in its right-click menu.
    /// </summary>
    public TrayService(AppSettings settings)
    {
        // Borrow the crisp clementine.ico already embedded inside Clementine.exe
        var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? string.Empty) ?? SystemIcons.Application;

        var menu = new ContextMenuStrip();

        // Top item: "Open Clementine" in bold so it stands out as the default action
        var openItem = new ToolStripMenuItem("Open Clementine", null, (_, _) => OpenRequested?.Invoke())
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        menu.Items.Add(openItem);

        // Submenu that will hold the last 10 conversions/tool runs
        _recentMenu = new ToolStripMenuItem("Recent Jobs");
        menu.Items.Add(_recentMenu);
        menu.Items.Add(new ToolStripSeparator());

        // Performance Profile submenu (Eco / Balanced / Turbo)
        var perfMenu = new ToolStripMenuItem("Performance Profile");
        _ecoItem = new ToolStripMenuItem("Eco (25% threads + EcoQoS)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Eco));
        _balancedItem = new ToolStripMenuItem("Balanced (50% threads)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Balanced));
        _turboItem = new ToolStripMenuItem("Turbo (Max threads)", null, (_, _) => ProfileChanged?.Invoke(PerformanceProfile.Turbo));
        perfMenu.DropDownItems.AddRange([_ecoItem, _balancedItem, _turboItem]);
        menu.Items.Add(perfMenu);

        // Toggle switch for launching Clementine quietly when Windows turns on
        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = AppSettings.IsStartWithWindowsEnabled()
        };
        _startupItem.Click += (_, _) => StartupToggled?.Invoke(_startupItem.Checked);
        menu.Items.Add(_startupItem);

        // Bottom item: cleanly exit the whole app
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit Clementine", null, (_, _) => QuitRequested?.Invoke()));

        // Create and show the icon in the Windows System Tray
        _notifyIcon = new NotifyIcon
        {
            Icon = icon,
            Text = TruncateTooltip(settings.GetHotkeyLabels().TrayTooltip),
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();

        // Make sure all checkmarks and the Recent Jobs list start in sync
        SyncState(settings, _startupItem.Checked);
        UpdateRecentJobs([]);
    }

    /// <summary>
    /// Updates the checkmarks and hover tooltip whenever settings change in the Control Window.
    /// </summary>
    public void SyncState(AppSettings settings, bool startWithWindows)
    {
        _ecoItem.Checked = settings.Profile == PerformanceProfile.Eco;
        _balancedItem.Checked = settings.Profile == PerformanceProfile.Balanced;
        _turboItem.Checked = settings.Profile == PerformanceProfile.Turbo;
        _startupItem.Checked = startWithWindows;
        _notifyIcon.Text = TruncateTooltip(settings.GetHotkeyLabels().TrayTooltip);
    }

    /// <summary>
    /// Rebuilds the "Recent Jobs" submenu so you can jump straight to your latest 10 outputs
    /// without even opening the main Clementine window.
    /// </summary>
    public void UpdateRecentJobs(IReadOnlyList<JobHistoryEntry> entries)
    {
        _recentMenu.DropDownItems.Clear();

        if (entries.Count == 0)
        {
            _recentMenu.DropDownItems.Add(new ToolStripMenuItem("(No recent jobs yet)") { Enabled = false });
            return;
        }

        // Show up to the 10 newest jobs so the right-click menu never gets too tall
        foreach (var entry in entries.Take(10))
        {
            string prefix = entry.IsSuccess ? $"[{entry.Timestamp:HH:mm}]" : "[ERR]";
            string label = $"{prefix} {entry.ActionLabel} — {entry.Summary}";
            // Trim very long filenames with "..." so the menu stays neat
            if (label.Length > 68) label = label[..65] + "...";

            var jobItem = new ToolStripMenuItem(label);

            // If the output file or Batch folder is still on disk, offer quick actions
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
                // Otherwise let the user know why it can't be opened
                jobItem.DropDownItems.Add(new ToolStripMenuItem(entry.IsSuccess ? "(Output moved or deleted)" : "(Job did not complete)") { Enabled = false });
            }

            _recentMenu.DropDownItems.Add(jobItem);
        }

        _recentMenu.DropDownItems.Add(new ToolStripSeparator());
        _recentMenu.DropDownItems.Add(new ToolStripMenuItem("Clear History", null, (_, _) => ClearHistoryRequested?.Invoke()));
    }

    /// <summary>
    /// Pops up a standard Windows notification bubble from the tray icon
    /// (used as a fallback if floating progress pills are turned off in Settings).
    /// </summary>
    public void ShowToast(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
    }

    /// <summary>
    /// Windows' NotifyIcon crashes if its hover tooltip is longer than 63 characters!
    /// This safely clips the text at 62 characters so long custom macros never cause an error.
    /// </summary>
    private static string TruncateTooltip(string text) =>
        text.Length <= 62 ? text : text[..62];

    /// <summary>
    /// Hides and deletes the tray icon when Clementine shuts down so a "ghost icon" isn't left behind.
    /// </summary>
    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}