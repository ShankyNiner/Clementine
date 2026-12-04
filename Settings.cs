// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// Settings.cs logs user setting preferences.
//
// Whenever you pick a speed mode (Eco, Balanced, Turbo), choose your favorite
// shortcut keys or mouse side-buttons, pick a custom save folder, or turn on
// "Start with Windows", this file remembers your choices, translates keyboard
// and mouse codes into friendly names like "Mouse 4", and saves everything to
// "settings.json" so Clementine remembers next time you start it.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace Clementine;

/// <summary>
/// Controls how hard Clementine pushes your computer's CPU when converting files.
/// An "enum" is simply a fixed multiple-choice list so we can't misspell an option.
/// </summary>
public enum PerformanceProfile
{
    Eco,      // Gentle & quiet: uses about 25% of your CPU cores
    Balanced, // Everyday default: uses about 50% of your CPU cores
    Turbo     // Full speed ahead: uses almost every CPU core except 1
}

/// <summary>
/// The preset button combos you can hold while dragging a file to pop open the wheel.
/// </summary>
public enum DragHotkeyScheme
{
    Shift_AltShift,         // Hold Shift to Convert, or Alt + Shift for Tools
    Ctrl_CtrlAlt,           // Hold Ctrl to Convert, or Ctrl + Alt for Tools
    Alt_CtrlAlt,            // Hold Alt to Convert, or Ctrl + Alt for Tools
    CtrlShift_CtrlAltShift, // Hold Ctrl + Shift to Convert, or Ctrl + Alt + Shift for Tools
    Custom                  // Use whatever keyboard keys or Mouse 4/5 buttons the user recorded
}

/// <summary>
/// Stores all user preferences and provides helper tools to save, load, and format them.
/// "sealed" means no other class needs to inherit from or alter this class.
/// </summary>
public sealed class AppSettings
{
    // -------------------------------------------------------------------------
    // WINDOWS VIRTUAL-KEY (VK) CODES
    // Every key on your keyboard and button on your mouse has an official ID
    // number inside Windows, written here in hexadecimal (base-16, starting with 0x).
    // Giving these numbers readable names prevents "magic numbers" in our code.
    // -------------------------------------------------------------------------
    public const int VkLButton = 0x01;   // Left mouse click
    public const int VkRButton = 0x02;   // Right mouse click
    public const int VkMButton = 0x04;   // Middle mouse (scroll wheel) click
    public const int VkXButton1 = 0x05;  // Extra side button 1 ("Mouse 4" / Back)
    public const int VkXButton2 = 0x06;  // Extra side button 2 ("Mouse 5" / Forward)
    public const int VkShift = 0x10;     // Either Shift key
    public const int VkControl = 0x11;   // Either Ctrl key
    public const int VkMenu = 0x12;      // Either Alt key (Windows calls Alt "Menu")
    public const int VkEscape = 0x1B;    // Escape key (used to cancel the wheel)
    public const int VkLWin = 0x5B;      // Left Windows key
    public const int VkRWin = 0x5C;      // Right Windows key

    // -------------------------------------------------------------------------
    // SAVED USER PREFERENCES
    // These properties are automatically converted to/from JSON when saving or loading.
    // -------------------------------------------------------------------------
    public PerformanceProfile Profile { get; set; } = PerformanceProfile.Balanced;
    public DragHotkeyScheme HotkeyScheme { get; set; } = DragHotkeyScheme.Shift_AltShift;

    // Default custom macros if the user switches to "Custom" before recording their own
    public List<int> CustomConvertKeys { get; set; } = [VkXButton1];
    public List<int> CustomToolsKeys { get; set; } = [VkXButton2];

    public bool UseCustomOutputFolder { get; set; }
    public string CustomOutputFolder { get; set; } = string.Empty;
    public bool UseBatchSubfolders { get; set; } = true;
    public bool ShowDropNotifications { get; set; } = true;
    public bool AutoDismissToast { get; set; } = true;

    // Where settings.json lives on disk (either next to the app in Portable mode, or in AppData)
    private static string SettingsPath => DiagnosticsService.GetDataFilePath("settings.json");

    // The exact address in the Windows Registry where Windows looks for startup apps
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Clementine";

    /// <summary>
    /// Reads settings.json from the computer when Clementine starts.
    /// If the file doesn't exist yet (first launch) or got scrambled, returns safe defaults.
    /// </summary>
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                // Turn the JSON text back into a live AppSettings object
                var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                loaded.SanitizeCustomBindings();
                return loaded;
            }
        }
        catch
        {
            // Fall back to defaults if file is unreadable
        }
        return new AppSettings();
    }

    /// <summary>
    /// Writes your current settings out to settings.json so they survive after closing the app.
    /// </summary>
    public void Save()
    {
        try
        {
            SanitizeCustomBindings();

            // Make sure the folder exists before trying to save a file inside it
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // "WriteIndented = true" makes the JSON neat and easy for humans to read in Notepad
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors on read-only media (like a locked USB drive)
        }
    }

    /// <summary>
    /// Cleans up custom key lists so they are never empty or full of forbidden keys.
    /// </summary>
    private void SanitizeCustomBindings()
    {
        CustomConvertKeys = NormalizeBinding(CustomConvertKeys);
        CustomToolsKeys = NormalizeBinding(CustomToolsKeys);
        if (CustomConvertKeys.Count == 0) CustomConvertKeys = [VkXButton1];
        if (CustomToolsKeys.Count == 0) CustomToolsKeys = [VkXButton2];
    }

    /// <summary>
    /// Returns the exact list of key/button IDs that currently trigger Convert Mode and Tools Mode.
    /// </summary>
    public (int[] ConvertKeys, int[] ToolsKeys) GetActiveBindings() => HotkeyScheme switch
    {
        DragHotkeyScheme.Ctrl_CtrlAlt =>
            ([VkControl], [VkControl, VkMenu]),
        DragHotkeyScheme.Alt_CtrlAlt =>
            ([VkMenu], [VkControl, VkMenu]),
        DragHotkeyScheme.CtrlShift_CtrlAltShift =>
            ([VkControl, VkShift], [VkControl, VkMenu, VkShift]),
        DragHotkeyScheme.Custom =>
            (NormalizeBinding(CustomConvertKeys).DefaultIfEmpty(VkXButton1).ToArray(),
             NormalizeBinding(CustomToolsKeys).DefaultIfEmpty(VkXButton2).ToArray()),
        _ => // Default fallback: Shift_AltShift
            ([VkShift], [VkMenu, VkShift])
    };

    /// <summary>
    /// Builds friendly display strings (like "Shift" and "Alt + Shift") for the UI and tray tooltip.
    /// </summary>
    public (string ConvertKeys, string ToolsKeys, string TrayTooltip) GetHotkeyLabels()
    {
        var (conv, tools) = GetActiveBindings();
        string convLabel = FormatBinding(conv);
        string toolsLabel = FormatBinding(tools);
        return (convLabel, toolsLabel, $"Clementine — {convLabel}+Drag Convert | {toolsLabel} Tools");
    }

    /// <summary>
    /// Windows gives Left Shift (0xA0) and Right Shift (0xA1) separate IDs.
    /// This merges Left/Right Shift, Ctrl, and Alt into one shared ID so either side of the keyboard works!
    /// </summary>
    public static int NormalizeVk(int vk) => vk switch
    {
        0xA0 or 0xA1 => VkShift,   // Left Shift or Right Shift -> Shift
        0xA2 or 0xA3 => VkControl, // Left Ctrl or Right Ctrl   -> Ctrl
        0xA4 or 0xA5 => VkMenu,    // Left Alt or Right Alt     -> Alt
        _            => vk         // Every other key stays as-is
    };

    /// <summary>
    /// Returns true if the key is a "helper" modifier key (Shift, Ctrl, or Alt).
    /// </summary>
    public static bool IsModifierVk(int vk) =>
        NormalizeVk(vk) is VkShift or VkControl or VkMenu;

    /// <summary>
    /// Blocks buttons that should NEVER be used as wheel triggers:
    /// Left/Right/Middle click (needed for dragging & menus), Escape (cancels wheel), and Windows keys.
    /// </summary>
    public static bool IsForbiddenMacroVk(int vk)
    {
        int norm = NormalizeVk(vk);
        return norm is <= 0 or VkLButton or VkRButton or VkMButton or VkEscape or VkLWin or VkRWin;
    }

    /// <summary>
    /// Tidies up a recorded key combo: merges left/right modifiers, removes forbidden keys,
    /// deletes duplicates, and sorts them into a tidy order (like "Ctrl + Shift + Mouse 4").
    /// </summary>
    public static List<int> NormalizeBinding(IEnumerable<int>? keys)
    {
        if (keys == null) return [];
        var unique = keys
            .Select(NormalizeVk)
            .Where(vk => !IsForbiddenMacroVk(vk))
            .Distinct()
            .ToList();

        unique.Sort((a, b) => GetSortRank(a).CompareTo(GetSortRank(b)));
        return unique;
    }

    /// <summary>
    /// Checks whether two key combos are identical (so we can stop Convert and Tools from sharing the exact same trigger).
    /// </summary>
    public static bool BindingsEqual(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        var na = NormalizeBinding(a);
        var nb = NormalizeBinding(b);
        return na.Count == nb.Count && na.SequenceEqual(nb);
    }

    /// <summary>
    /// Turns a list of key IDs into a clean label like "Ctrl + Mouse 4".
    /// </summary>
    public static string FormatBinding(IReadOnlyList<int> keys)
    {
        var ordered = NormalizeBinding(keys);
        if (ordered.Count == 0) return "(Unset)";
        return string.Join(" + ", ordered.Select(FormatSingleVk));
    }

    /// <summary>
    /// Assigns a "line-up order" so combos always read naturally: Ctrl first, then Alt, Shift, Mouse buttons, then regular keys.
    /// </summary>
    private static int GetSortRank(int vk) => vk switch
    {
        VkControl  => 1,
        VkMenu     => 2,
        VkShift    => 3,
        VkXButton1 => 10,
        VkXButton2 => 11,
        _          => 100 + vk
    };

    /// <summary>
    /// Translates a single Windows key number (like 0x05 or 0x70) into a human name (like "Mouse 4" or "F1").
    /// </summary>
    public static string FormatSingleVk(int vk)
    {
        int n = NormalizeVk(vk);
        if (n == VkControl) return "Ctrl";
        if (n == VkMenu) return "Alt";
        if (n == VkShift) return "Shift";
        if (n == VkXButton1) return "Mouse 4";
        if (n == VkXButton2) return "Mouse 5";
        if (n == 0x20) return "Space";
        if (n == 0x09) return "Tab";
        if (n == 0x14) return "CapsLock";
        if (n == 0xC0) return "`";
        if (n is >= 0x70 and <= 0x87) return $"F{n - 0x6F}";     // Function keys F1 through F24
        if (n is >= 0x30 and <= 0x39) return ((char)n).ToString(); // Number keys 0-9
        if (n is >= 0x41 and <= 0x5A) return ((char)n).ToString(); // Letter keys A-Z
        if (n is >= 0x60 and <= 0x69) return $"Num{n - 0x60}";     // Number pad 0-9

        // If it's another special key (like Home or PageUp), ask WPF for its official name
        try
        {
            var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey(n);
            if (key != System.Windows.Input.Key.None)
                return key.ToString();
        }
        catch { }

        // Last-resort fallback: show the raw hex ID so the user still sees something meaningful
        return $"Key 0x{n:X2}";
    }

    /// <summary>
    /// Decides which folder a converted file should be saved into:
    /// either the user's custom output folder, or right next to the original file they dragged.
    /// </summary>
    public string ResolveOutputDirectory(string referenceInputPath)
    {
        if (UseCustomOutputFolder && !string.IsNullOrWhiteSpace(CustomOutputFolder))
        {
            try
            {
                Directory.CreateDirectory(CustomOutputFolder);
                return CustomOutputFolder;
            }
            catch
            {
                // Fall back to source directory if custom output folder is unavailable (e.g. unplugged drive)
            }
        }

        // If the user dragged an entire folder, save right beside that folder (in its parent folder)
        if (Directory.Exists(referenceInputPath))
        {
            var trimmed = referenceInputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetDirectoryName(trimmed) ?? AppContext.BaseDirectory;
        }

        // Otherwise, save in the same folder where the original file lives
        return Path.GetDirectoryName(referenceInputPath) ?? AppContext.BaseDirectory;
    }

    /// <summary>
    /// Calculates how many CPU worker threads FFmpeg and other engines are allowed to use
    /// based on whether you picked Eco, Balanced, or Turbo.
    /// </summary>
    public int GetMaxWorkerThreads()
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        return Profile switch
        {
            PerformanceProfile.Eco => Math.Max(1, cores / 4),      // 1/4 of CPU cores (at least 1)
            PerformanceProfile.Balanced => Math.Max(1, cores / 2), // Half of CPU cores (at least 1)
            PerformanceProfile.Turbo => Math.Max(1, cores - 1),    // All cores except 1 (keeps Windows responsive)
            _ => Math.Max(1, cores / 2)
        };
    }

    /// <summary>
    /// Checks the Windows Registry to see if Clementine is currently set to launch when Windows boots.
    /// </summary>
    public static bool IsStartWithWindowsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Adds or removes Clementine from Windows' auto-start list.
    /// Notice "--minimized": when Windows starts up, Clementine launches quietly in the system tray.
    /// </summary>
    public static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (key == null) return;

        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
                key.SetValue(RunValueName, $"\"{exePath}\" --minimized");
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }
}