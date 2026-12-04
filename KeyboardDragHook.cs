// =============================================================================
// Clementine — Radial drag-and-drop media converter and creative studio
// Copyright (c) 2026 CARBERITE LLC
// Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
//
// WHAT THIS FILE DOES:
// KeyboardDragHook.cs is Clementine's quiet lookout sitting in the background.
//
// Even when Clementine is hidden in the system tray, this lookout listens to
// Windows' keyboard and mouse messages to spot one very specific moment:
//
//   "Is the user actively dragging a real file AND holding their wheel hotkey?"
//
// If YES -> it sends "WheelTriggered" so the radial wheel pops up at the cursor.
// If NO  -> it stays completely silent (so Shift+Clicking or highlighting text
//           never opens the wheel by mistake).
// 
// With respect to user-privacy, this listener never logs key strokes, mouse clicks,
// app-usage, or web history. It's ONLY purpose is to listen for the moment a user
// actively wants to open the radial slice-wheel.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Clementine;

/// <summary>
/// The two personalities of Clementine's radial wheel.
/// </summary>
public enum WheelMode
{
    Convert, // Orange wheel: change file formats (e.g. PNG -> JPG, MP4 -> GIF)
    Tools    // Teal wheel: open studios & utilities (Trim, Crop, Metadata, Compress, etc.)
}

/// <summary>
/// Installs system-wide Windows keyboard and mouse "hooks" (listeners) to detect file drags.
/// Implements IDisposable so we cleanly remove our listeners when Clementine quits.
/// </summary>
public sealed class KeyboardDragHook : IDisposable
{
    // -------------------------------------------------------------------------
    // WINDOWS MESSAGE & HOOK ID NUMBERS
    // Windows identifies mouse events using standardized integer codes.
    // -------------------------------------------------------------------------
    private const int WH_MOUSE_LL = 14;         // "Low-Level Mouse Hook" — lets us see mouse events across all apps
    private const int WM_MOUSEMOVE = 0x0200;    // Mouse moved
    private const int WM_LBUTTONDOWN = 0x0201;  // Left mouse button pressed down
    private const int WM_LBUTTONUP = 0x0202;    // Left mouse button released
    private const int WM_XBUTTONDOWN = 0x020B;  // Extra side button (Mouse 4 or 5) pressed down
    private const int WM_XBUTTONUP = 0x020C;    // Extra side button (Mouse 4 or 5) released
    private const int DragThresholdPx = 6;      // Cursor must move at least 6 pixels while held to count as a drag

    // A "delegate" is a blueprint for a function that Windows itself can call back into our code.
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    // -------------------------------------------------------------------------
    // WINDOWS DATA SHAPES (STRUCTS)
    // When Windows hands us raw memory about a mouse event or window size,
    // these structs tell C# how to read the numbers in the exact order Windows stores them.
    // -------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x; // Horizontal screen pixel
        public int y; // Vertical screen pixel
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;           // Where the mouse pointer is on screen
        public uint mouseData;     // Extra info: for side buttons, the upper half tells us Mouse 4 (1) vs Mouse 5 (2)
        public uint flags;         // System flags (e.g. injected vs physical mouse)
        public uint time;          // Timestamp of the mouse event
        public IntPtr dwExtraInfo; // Extra driver info
    }

    // -------------------------------------------------------------------------
    // BORROWED WINDOWS FUNCTIONS (DllImport / P/Invoke)
    // "DllImport" lets C# borrow built-in functions directly from Windows' user32.dll.
    // -------------------------------------------------------------------------

    // Registers our mouse lookout function with Windows
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookEx", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookExMouse(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    // Searches open Windows system windows by their hidden internal "class name" (like "SysDragImage")
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    // Checks if a specific window is currently visible on screen
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    // Gets the bounding rectangle (Left, Top, Right, Bottom) of a window
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    // -------------------------------------------------------------------------
    // INTERNAL TRACKING STATE
    // -------------------------------------------------------------------------
    private IntPtr _kbHookId = IntPtr.Zero;    // Handle (receipt) for our keyboard hook so we can unhook it later
    private IntPtr _mouseHookId = IntPtr.Zero; // Handle (receipt) for our mouse hook so we can unhook it later

    // We store our callback functions in fields so C#'s garbage collector never accidentally throws them away!
    private readonly NativeMethods.LowLevelKeyboardProc _kbProc;
    private readonly LowLevelMouseProc _mouseProc;

    // Which key combos are currently armed to trigger Convert Mode and Tools Mode
    private int[] _convertBinding = [AppSettings.VkShift];
    private int[] _toolsBinding = [AppSettings.VkMenu, AppSettings.VkShift];
    private HashSet<int> _watchedVks = [AppSettings.VkShift, AppSettings.VkMenu]; // Quick lookup of all keys we care about

    private bool _paused;               // True while the user is recording a new custom macro in Settings
    private bool _wheelActive;          // True while the radial wheel is currently open on screen
    private WheelMode _activeMode;      // Tracks whether the open wheel is in Convert or Tools mode
    private bool _suppressUntilRelease; // Prevents the wheel from popping right back up after you drop a file or press Esc

    // Live mouse drag & extra-button state
    private bool _lButtonDown;          // Is the left mouse button being held right now?
    private bool _dragMoved;            // Has the mouse moved at least 6 pixels since left-click started?
    private POINT _lButtonDownPt;       // Exact pixel where the left-click began
    private bool _xButton1Down;         // Is Mouse 4 currently held?
    private bool _xButton2Down;         // Is Mouse 5 currently held?
    private bool _swallowX1Up;          // If we blocked Mouse 4 down (to stop Browser Back), also block its release
    private bool _swallowX2Up;          // If we blocked Mouse 5 down (to stop Browser Forward), also block its release
    private int _swallowedKeyVk;        // Tracks a custom non-modifier key (like F13) that we temporarily swallowed

    // Events that notify App.xaml.cs when the wheel should open, switch modes, or close
    public event Action<WheelMode>? WheelTriggered;
    public event Action<WheelMode>? WheelModeChanged;
    public event Action? WheelDismissed;

    public KeyboardDragHook(AppSettings settings)
    {
        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        UpdateBindings(settings);
    }

    /// <summary>
    /// Refreshes which keys/mouse buttons the lookout watches whenever the user changes Settings.
    /// </summary>
    public void UpdateBindings(AppSettings settings)
    {
        var (conv, tools) = settings.GetActiveBindings();
        _convertBinding = conv;
        _toolsBinding = tools;
        _watchedVks = new HashSet<int>(conv.Concat(tools));
        _suppressUntilRelease = false;

        // If the wheel happened to be open during a settings change, close it cleanly
        if (_wheelActive)
        {
            _wheelActive = false;
            WheelDismissed?.Invoke();
        }
    }

    /// <summary>
    /// Temporarily pauses trigger detection (used while recording a new custom macro in Settings).
    /// </summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused && _wheelActive)
        {
            _wheelActive = false;
            WheelDismissed?.Invoke();
        }
    }

    /// <summary>
    /// Turns on both the keyboard lookout and mouse lookout inside Windows.
    /// </summary>
    public void Start()
    {
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var hMod = NativeMethods.GetModuleHandle(curModule?.ModuleName);

        if (_kbHookId == IntPtr.Zero)
        {
            _kbHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbProc, hMod, 0);
        }

        if (_mouseHookId == IntPtr.Zero)
        {
            _mouseHookId = SetWindowsHookExMouse(WH_MOUSE_LL, _mouseProc, hMod, 0);
        }
    }

    /// <summary>
    /// Called right after you drop a file onto a slice so the wheel stays closed
    /// even if your finger is still resting on Shift for a split second.
    /// </summary>
    public void MarkDropConsumed()
    {
        _wheelActive = false;
        _suppressUntilRelease = true;
    }

    /// <summary>
    /// Called by WheelWindow when it closes itself, keeping our lookout's memory in sync.
    /// </summary>
    public void NotifyWheelHidden()
    {
        _wheelActive = false;
    }

    /// <summary>
    /// Runs every single time ANY key is pressed or released anywhere in Windows.
    /// Must stay lightning-fast so typing never feels laggy!
    /// </summary>
    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // nCode >= 0 means Windows says it's safe to inspect this event
        if (nCode >= 0 && !_paused)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            int vk = AppSettings.NormalizeVk((int)info.vkCode);

            bool isKeyDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
            bool isKeyUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;

            // Pressing Escape while the wheel is open immediately cancels it
            if (isKeyDown && vk == NativeMethods.VK_ESCAPE && _wheelActive)
            {
                _wheelActive = false;
                _suppressUntilRelease = true;
                WheelDismissed?.Invoke();
            }
            // Only do work if this key is actually one of our configured trigger keys
            else if ((isKeyDown || isKeyUp) && _watchedVks.Contains(vk))
            {
                // If we swallowed this key when it went down, swallow its release too so Windows doesn't see an orphan key-up
                if (isKeyUp && _swallowedKeyVk == vk)
                {
                    _swallowedKeyVk = 0;
                    EvaluateTriggers(vk, isDown: false);
                    return (IntPtr)1; // Returning 1 tells Windows: "Handled! Don't pass this key to other apps."
                }

                bool wasActive = _wheelActive;
                bool triggeredOrSwitched = EvaluateTriggers(vk, isDown: isKeyDown);

                // Swallow non-modifier macro keys (e.g. F13-F24, letters) when they actively summon the wheel
                // so pressing a letter macro doesn't jump to a random file in Explorer while dragging.
                if (isKeyDown && triggeredOrSwitched && !AppSettings.IsModifierVk(vk))
                {
                    _swallowedKeyVk = vk;
                    return (IntPtr)1;
                }
                if (isKeyDown && wasActive && _wheelActive && !AppSettings.IsModifierVk(vk))
                {
                    return (IntPtr)1;
                }
            }
        }

        // Pass the event along normally to Windows and every other program
        return NativeMethods.CallNextHookEx(_kbHookId, nCode, wParam, lParam);
    }

    /// <summary>
    /// Runs whenever the mouse moves or clicks anywhere in Windows.
    /// Tracks whether a real drag is happening AND listens for extra side buttons (Mouse 4 / Mouse 5).
    /// </summary>
    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

            if (msg == WM_LBUTTONDOWN)
            {
                // Remember where the left-click started; it's NOT a drag yet until the mouse moves!
                _lButtonDown = true;
                _dragMoved = false;
                _lButtonDownPt = info.pt;
                _suppressUntilRelease = false;
            }
            else if (msg == WM_LBUTTONUP)
            {
                // Left button released — any drag is over
                _lButtonDown = false;
                _dragMoved = false;
                _suppressUntilRelease = false;
            }
            else if (msg == WM_MOUSEMOVE)
            {
                if (_lButtonDown && !_paused)
                {
                    // Check if the mouse moved far enough (6+ pixels) to count as dragging instead of a shaky click
                    if (!_dragMoved &&
                        (Math.Abs(info.pt.x - _lButtonDownPt.x) >= DragThresholdPx ||
                         Math.Abs(info.pt.y - _lButtonDownPt.y) >= DragThresholdPx))
                    {
                        _dragMoved = true;
                    }

                    // Support pressing the trigger slightly before the shell drag image spawns:
                    // as soon as you drag far enough and Windows draws the ghost file icon, wake up the wheel!
                    if (_dragMoved && !_wheelActive && !_suppressUntilRelease && AnyWatchedInputDown())
                    {
                        EvaluateTriggers(overrideVk: 0, isDown: false);
                    }
                }
            }
            else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP)
            {
                // Windows packs the side-button number into the top 16 bits of mouseData.
                // Shifting right by 16 bits (>> 16) extracts it: 1 = Mouse 4, 2 = Mouse 5.
                int xBtn = (int)((info.mouseData >> 16) & 0xFFFF);
                int vk = xBtn == 1 ? AppSettings.VkXButton1 : (xBtn == 2 ? AppSettings.VkXButton2 : 0);
                if (vk != 0)
                {
                    bool isDown = msg == WM_XBUTTONDOWN;
                    if (vk == AppSettings.VkXButton1) _xButton1Down = isDown;
                    else if (vk == AppSettings.VkXButton2) _xButton2Down = isDown;

                    if (!_paused && _watchedVks.Contains(vk))
                    {
                        if (!isDown)
                        {
                            bool shouldSwallowUp = vk == AppSettings.VkXButton1 ? _swallowX1Up : _swallowX2Up;
                            if (vk == AppSettings.VkXButton1) _swallowX1Up = false;
                            else _swallowX2Up = false;

                            EvaluateTriggers(vk, isDown: false);
                            // Swallow the release too so File Explorer doesn't hit "Back" or "Forward" mid-drag!
                            if (shouldSwallowUp) return (IntPtr)1;
                        }
                        else
                        {
                            bool activatedOrSwitched = EvaluateTriggers(vk, isDown: true);
                            if (activatedOrSwitched)
                            {
                                if (vk == AppSettings.VkXButton1) _swallowX1Up = true;
                                else _swallowX2Up = true;
                                return (IntPtr)1; // Swallow Mouse 4/5 press while it's opening Clementine
                            }
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    /// <summary>
    /// The brain of the lookout: checks which trigger combo is currently held down,
    /// verifies a real file drag is happening, and fires open/switch/close events.
    /// Returns true if the wheel just opened or switched modes.
    /// </summary>
    private bool EvaluateTriggers(int overrideVk, bool isDown)
    {
        bool convDown = IsChordSatisfied(_convertBinding, overrideVk, isDown);
        bool toolsDown = IsChordSatisfied(_toolsBinding, overrideVk, isDown);

        WheelMode? desiredMode = null;
        if (convDown && toolsDown)
        {
            // Example: If Convert is "Shift" (1 key) and Tools is "Alt + Shift" (2 keys),
            // holding Alt + Shift satisfies BOTH, so we pick the longer, more specific combo (Tools)!
            desiredMode = _toolsBinding.Length >= _convertBinding.Length
                ? WheelMode.Tools
                : WheelMode.Convert;
        }
        else if (toolsDown)
        {
            desiredMode = WheelMode.Tools;
        }
        else if (convDown)
        {
            desiredMode = WheelMode.Convert;
        }

        if (desiredMode.HasValue)
        {
            // Ignore until the user lets go if they just finished a drop or pressed Escape
            if (_suppressUntilRelease)
                return false;

            if (!_wheelActive)
            {
                // Safety gate: refuse to open unless a real file is actively being dragged!
                if (!IsActiveFileDrag())
                    return false;

                _wheelActive = true;
                _activeMode = desiredMode.Value;
                WheelTriggered?.Invoke(_activeMode);
                return true;
            }

            // Wheel is already open, and user added/removed a modifier (e.g. pressed Alt to flip Convert -> Tools)
            if (_activeMode != desiredMode.Value)
            {
                _activeMode = desiredMode.Value;
                WheelModeChanged?.Invoke(_activeMode);
                return true;
            }

            return false;
        }
        else
        {
            // User let go of the trigger keys -> reset suppression and close the wheel if open
            _suppressUntilRelease = false;
            if (_wheelActive)
            {
                _wheelActive = false;
                WheelDismissed?.Invoke();
            }
            return false;
        }
    }

    /// <summary>
    /// Checks if EVERY key in a combo (a "chord", like pressing multiple piano keys at once) is held down.
    /// </summary>
    private bool IsChordSatisfied(int[] chord, int overrideVk, bool overrideDown)
    {
        if (chord.Length == 0) return false;
        for (int i = 0; i < chord.Length; i++)
        {
            int vk = chord[i];
            if (!IsVkCurrentlyDown(vk, overrideVk, overrideDown))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true if at least one of our watched trigger keys/buttons is currently pressed.
    /// </summary>
    private bool AnyWatchedInputDown()
    {
        foreach (int vk in _watchedVks)
        {
            if (IsVkCurrentlyDown(vk, 0, false))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether a single key or mouse button is pressed right now.
    /// "overrideVk" is needed because inside a hook callback, Windows hasn't updated its global
    /// key-state table for the *very key* that just fired the event yet.
    /// </summary>
    private bool IsVkCurrentlyDown(int vk, int overrideVk, bool overrideDown)
    {
        if (overrideVk != 0 && vk == overrideVk)
            return overrideDown;

        if (vk == AppSettings.VkXButton1)
            return _xButton1Down || NativeMethods.IsKeyDown(AppSettings.VkXButton1);

        if (vk == AppSettings.VkXButton2)
            return _xButton2Down || NativeMethods.IsKeyDown(AppSettings.VkXButton2);

        return NativeMethods.IsKeyDown(vk);
    }

    /// <summary>
    /// Our strict 3-part check that guarantees you are ACTUALLY dragging a file:
    ///   1. Left mouse button must be held down.
    ///   2. Mouse must have moved past the 6-pixel drag threshold (blocks Shift+Click).
    ///   3. Windows' floating file-drag ghost thumbnail ("SysDragImage") must be visible on screen
    ///      (blocks highlighting text, drawing a selection box, or moving a window).
    /// </summary>
    private bool IsActiveFileDrag()
    {
        bool lDown = _lButtonDown || NativeMethods.IsKeyDown(NativeMethods.VK_LBUTTON);
        if (!lDown) return false;

        // If we observed the press, require movement past the drag threshold to block Shift+Click
        if (_lButtonDown && !_dragMoved)
            return false;

        // Require Windows Shell's active file drag feedback window so text/marquee/window drags never trigger
        return HasVisibleSysDragImage();
    }

    /// <summary>
    /// Whenever you drag a file in Windows Explorer or on the Desktop, Windows creates a
    /// translucent floating preview window with the secret class name "SysDragImage".
    /// Here we check if one is currently visible and bigger than 0x0 pixels.
    /// </summary>
    private static bool HasVisibleSysDragImage()
    {
        IntPtr hwnd = IntPtr.Zero;
        while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, "SysDragImage", null)) != IntPtr.Zero)
        {
            if (IsWindowVisible(hwnd) && GetWindowRect(hwnd, out var rect))
            {
                if (rect.Right - rect.Left > 0 && rect.Bottom - rect.Top > 0)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Unplugs both Windows hooks cleanly when Clementine exits so nothing is left behind in memory.
    /// </summary>
    public void Dispose()
    {
        if (_kbHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_kbHookId);
            _kbHookId = IntPtr.Zero;
        }
        if (_mouseHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }
}