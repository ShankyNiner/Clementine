using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace Clementine;

public enum PerformanceProfile
{
    Eco,
    Balanced,
    Turbo
}

public enum DragHotkeyScheme
{
    Shift_AltShift,
    Ctrl_CtrlAlt,
    Alt_CtrlAlt,
    CtrlShift_CtrlAltShift,
    Custom
}

public sealed class AppSettings
{
    public const int VkLButton = 0x01;
    public const int VkRButton = 0x02;
    public const int VkMButton = 0x04;
    public const int VkXButton1 = 0x05;
    public const int VkXButton2 = 0x06;
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;
    public const int VkEscape = 0x1B;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;

    public PerformanceProfile Profile { get; set; } = PerformanceProfile.Balanced;
    public DragHotkeyScheme HotkeyScheme { get; set; } = DragHotkeyScheme.Shift_AltShift;
    public List<int> CustomConvertKeys { get; set; } = [VkXButton1];
    public List<int> CustomToolsKeys { get; set; } = [VkXButton2];
    public bool UseCustomOutputFolder { get; set; }
    public string CustomOutputFolder { get; set; } = string.Empty;
    public bool UseBatchSubfolders { get; set; } = true;
    public bool ShowDropNotifications { get; set; } = true;
    public bool AutoDismissToast { get; set; } = true;

    private static string SettingsPath => DiagnosticsService.GetDataFilePath("settings.json");
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Clementine";

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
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

    public void Save()
    {
        try
        {
            SanitizeCustomBindings();
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors on read-only media
        }
    }

    private void SanitizeCustomBindings()
    {
        CustomConvertKeys = NormalizeBinding(CustomConvertKeys);
        CustomToolsKeys = NormalizeBinding(CustomToolsKeys);
        if (CustomConvertKeys.Count == 0) CustomConvertKeys = [VkXButton1];
        if (CustomToolsKeys.Count == 0) CustomToolsKeys = [VkXButton2];
    }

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
        _ =>
            ([VkShift], [VkMenu, VkShift])
    };

    public (string ConvertKeys, string ToolsKeys, string TrayTooltip) GetHotkeyLabels()
    {
        var (conv, tools) = GetActiveBindings();
        string convLabel = FormatBinding(conv);
        string toolsLabel = FormatBinding(tools);
        return (convLabel, toolsLabel, $"Clementine — {convLabel}+Drag Convert | {toolsLabel} Tools");
    }

    public static int NormalizeVk(int vk) => vk switch
    {
        0xA0 or 0xA1 => VkShift,
        0xA2 or 0xA3 => VkControl,
        0xA4 or 0xA5 => VkMenu,
        _            => vk
    };

    public static bool IsModifierVk(int vk) =>
        NormalizeVk(vk) is VkShift or VkControl or VkMenu;

    public static bool IsForbiddenMacroVk(int vk)
    {
        int norm = NormalizeVk(vk);
        return norm is <= 0 or VkLButton or VkRButton or VkMButton or VkEscape or VkLWin or VkRWin;
    }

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

    public static bool BindingsEqual(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        var na = NormalizeBinding(a);
        var nb = NormalizeBinding(b);
        return na.Count == nb.Count && na.SequenceEqual(nb);
    }

    public static string FormatBinding(IReadOnlyList<int> keys)
    {
        var ordered = NormalizeBinding(keys);
        if (ordered.Count == 0) return "(Unset)";
        return string.Join(" + ", ordered.Select(FormatSingleVk));
    }

    private static int GetSortRank(int vk) => vk switch
    {
        VkControl  => 1,
        VkMenu     => 2,
        VkShift    => 3,
        VkXButton1 => 10,
        VkXButton2 => 11,
        _          => 100 + vk
    };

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
        if (n is >= 0x70 and <= 0x87) return $"F{n - 0x6F}";
        if (n is >= 0x30 and <= 0x39) return ((char)n).ToString();
        if (n is >= 0x41 and <= 0x5A) return ((char)n).ToString();
        if (n is >= 0x60 and <= 0x69) return $"Num{n - 0x60}";

        try
        {
            var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey(n);
            if (key != System.Windows.Input.Key.None)
                return key.ToString();
        }
        catch { }

        return $"Key 0x{n:X2}";
    }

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
                // Fall back to source directory if custom output folder is unavailable
            }
        }

        if (Directory.Exists(referenceInputPath))
        {
            var trimmed = referenceInputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetDirectoryName(trimmed) ?? AppContext.BaseDirectory;
        }

        return Path.GetDirectoryName(referenceInputPath) ?? AppContext.BaseDirectory;
    }

    public int GetMaxWorkerThreads()
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        return Profile switch
        {
            PerformanceProfile.Eco => Math.Max(1, cores / 4),
            PerformanceProfile.Balanced => Math.Max(1, cores / 2),
            PerformanceProfile.Turbo => Math.Max(1, cores - 1),
            _ => Math.Max(1, cores / 2)
        };
    }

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