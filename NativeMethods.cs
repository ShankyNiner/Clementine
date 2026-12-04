// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// NativeMethods.cs is the translator between Clementine and Windows itself.
//
// While standard C# can build windows and read files, this file uses Windows'
// own tools (DLL files like user32.dll and kernel32.dll) to speed up workflow 
// and provide an intuitive and tactile user experience:
//
//   - Listening to keyboard keys even when Clementine is hidden
//   - Checking where the mouse pointer is on zoomed-in 4K monitors
//   - Telling Windows to run Eco-mode conversions gently on battery-saving CPU cores
//   - Nudging File Explorer to show newly converted files right away
//
// This file collects all those "direct calls to Windows" in one place.
//
// With respect to user-privacy, this listener never logs key strokes, mouse clicks,
// app-usage, or web history. It's ONLY purpose is to listen for the moment a user
// actively wants to open the radial slice-wheel.
// =============================================================================

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Clementine;

/// <summary>
/// A toolbox of low-level Windows API calls ("P/Invoke").
/// "internal" means only files inside Clementine can use it, and "static" means
/// we can call its helpers directly without creating an object first.
/// </summary>
internal static class NativeMethods
{
    // -------------------------------------------------------------------------
    // WINDOWS KEYBOARD HOOK & MESSAGE CODES
    // Standardized ID numbers that Windows sends whenever keys go down or up.
    // -------------------------------------------------------------------------
    internal const int WH_KEYBOARD_LL = 13;    // "Low-Level Keyboard Hook" — lets us watch keys across all apps
    internal const int WM_KEYDOWN = 0x0100;    // Normal key pressed down
    internal const int WM_KEYUP = 0x0101;      // Normal key released
    internal const int WM_SYSKEYDOWN = 0x0104; // System key pressed down (usually while holding Alt)
    internal const int WM_SYSKEYUP = 0x0105;   // System key released

    // Virtual-Key (VK) codes for mouse/keyboard checks
    internal const int VK_LBUTTON = 0x01; // Left mouse button
    internal const int VK_SHIFT = 0x10;   // Either Shift key
    internal const int VK_LSHIFT = 0xA0;  // Left Shift key
    internal const int VK_RSHIFT = 0xA1;  // Right Shift key
    internal const int VK_MENU = 0x12;    // Alt key (Windows calls Alt "Menu")
    internal const int VK_ESCAPE = 0x1B;  // Escape key

    // Monitor & Screen Zoom (DPI) constants
    internal const uint MONITOR_DEFAULTTONEAREST = 2; // If cursor is near an edge, pick the closest monitor
    internal const int MDT_EFFECTIVE_DPI = 0;         // Ask for the monitor's current Windows scale/zoom level

    // Windows 11/10 "EcoQoS" (Efficiency Mode) constants for Eco performance profile
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    // A "delegate" is a blueprint for a callback method that Windows itself can call when a key is pressed.
    internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    // -------------------------------------------------------------------------
    // WINDOWS DATA SHAPES (STRUCTS)
    // These tiny layouts match the exact byte-by-byte order Windows uses in memory
    // so C# can hand structs to Windows and read Windows' answers back safely.
    // -------------------------------------------------------------------------

    /// <summary>A single (X, Y) pixel spot on your monitor.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>Details Windows hands us every time a key is pressed or released.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;        // Which key was pressed (Virtual-Key ID)
        public uint scanCode;      // Hardware key position on the physical keyboard
        public uint flags;         // Extra flags (like whether Alt was held)
        public uint time;          // Exact millisecond timestamp
        public IntPtr dwExtraInfo; // Extra driver info
    }

    /// <summary>Settings packet sent to Windows to turn EcoQoS (Efficiency Mode) on or off.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;     // Always 1 (the current Windows struct version)
        public uint ControlMask; // Which power feature we want to change (Execution Speed)
        public uint StateMask;   // Whether to turn that feature ON (1) or OFF (0)
    }

    // -------------------------------------------------------------------------
    // BORROWED WINDOWS FUNCTIONS (DllImport)
    // Each [DllImport] line declares a built-in Windows function we can call like C#.
    // -------------------------------------------------------------------------

    // Gives our app a unique ID so Windows notifications and taskbar pins recognize Clementine
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    // Installs our keyboard lookout hook into Windows
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    // Removes a keyboard or mouse hook cleanly when Clementine exits
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

    // Passes a keyboard/mouse event along to the next app waiting in Windows' hook chain
    [DllImport("user32.dll")]
    internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    // Gets a handle (ID) to our own running .exe file, required when registering hooks
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetModuleHandle(string? lpModuleName);

    // Tells Windows to apply power throttling (EcoQoS) to a running engine process like ffmpeg.exe
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    // Checks right this instant whether a given keyboard key or mouse button is being held down
    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int vKey);

    // Reads the mouse pointer's current (X, Y) coordinates in raw screen pixels
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    // Finds which monitor (display #1, #2, etc.) a screen pixel belongs to
    [DllImport("user32.dll")]
    internal static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    // Asks Windows what zoom/DPI scale that specific monitor uses (96 = 100%, 144 = 150%, 192 = 200%)
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    // File Explorer refresh notification codes
    private const int SHCNE_CREATE = 0x00000002; // "Hey Explorer, a new file was created!"
    private const int SHCNE_MKDIR = 0x00000008;  // "Hey Explorer, a new folder was created!"
    private const uint SHCNF_PATHW = 0x0005;     // Tells Windows we are passing a Unicode file path

    // Sends a gentle "refresh!" signal to Windows File Explorer
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string? dwItem1, IntPtr dwItem2);

    // -------------------------------------------------------------------------
    // FRIENDLY C# HELPER WRAPPERS
    // The methods below wrap the raw Windows calls so the rest of Clementine
    // can call them with clean, readable one-liners.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns true if the given key or mouse button is being held down right now.
    /// Windows flips the very highest bit (0x8000) to "1" when a key is pressed, so
    /// "&amp; 0x8000" checks just that single on/off switch.
    /// </summary>
    internal static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

    /// <summary>
    /// Turns Windows "EcoQoS" (Efficiency Mode — the green leaf icon in Task Manager)
    /// on or off for a child process like FFmpeg. When enabled in Eco profile, Windows
    /// runs the conversion quietly on power-saving CPU cores so your fans stay calm.
    /// </summary>
    internal static void ApplyEcoQoS(Process process, bool enable)
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0
            };
            SetProcessInformation(
                process.Handle,
                ProcessPowerThrottling,
                ref state,
                Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch
        {
            // Silently ignore on older Windows builds or if process already exited
        }
    }

    /// <summary>
    /// Tells Windows File Explorer that a brand-new file or Batch folder just appeared,
    /// so it shows up immediately in open Explorer windows without making you press F5.
    /// </summary>
    internal static void NotifyShellItemCreated(string path)
    {
        try
        {
            if (File.Exists(path))
                SHChangeNotify(SHCNE_CREATE, SHCNF_PATHW, path, IntPtr.Zero);
            else if (Directory.Exists(path))
                SHChangeNotify(SHCNE_MKDIR, SHCNF_PATHW, path, IntPtr.Zero);
        }
        catch
        {
            // Explorer will still pick up the file via normal filesystem watching
        }
    }

    /// <summary>
    /// Opens Windows File Explorer and highlights the exact file or folder for the user.
    /// </summary>
    internal static void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell launch issues
        }
    }

    /// <summary>
    /// Finds where the mouse pointer is and converts raw monitor pixels into WPF
    /// "Device-Independent Pixels" (DIPs).
    /// Why? On a 4K screen zoomed to 150% (144 DPI), raw pixels are 1.5x bigger than WPF's
    /// coordinates. Dividing by the monitor's DPI makes sure the radial wheel pops up
    /// dead-center under your cursor instead of way off to the side!
    /// </summary>
    internal static (double X, double Y) GetCursorDipPosition()
    {
        if (!GetCursorPos(out var pt))
            return (400, 400); // Safe fallback spot if Windows can't read the cursor

        uint dpiX = 96, dpiY = 96; // 96 DPI is Windows' standard 100% scale
        try
        {
            var mon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out var dx, out var dy) == 0)
            {
                dpiX = dx;
                dpiY = dy;
            }
        }
        catch
        {
        }

        return (pt.X * 96.0 / dpiX, pt.Y * 96.0 / dpiY);
    }
}