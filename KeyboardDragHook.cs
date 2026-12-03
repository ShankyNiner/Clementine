using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Clementine;

public enum WheelMode
{
    Convert,
    Tools
}

public sealed class KeyboardDragHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int DragThresholdPx = 6;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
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
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookEx", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookExMouse(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private IntPtr _kbHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private readonly NativeMethods.LowLevelKeyboardProc _kbProc;
    private readonly LowLevelMouseProc _mouseProc;

    private int[] _convertBinding = [AppSettings.VkShift];
    private int[] _toolsBinding = [AppSettings.VkMenu, AppSettings.VkShift];
    private HashSet<int> _watchedVks = [AppSettings.VkShift, AppSettings.VkMenu];

    private bool _paused;
    private bool _wheelActive;
    private WheelMode _activeMode;
    private bool _suppressUntilRelease;

    // Live mouse drag & extra-button state
    private bool _lButtonDown;
    private bool _dragMoved;
    private POINT _lButtonDownPt;
    private bool _xButton1Down;
    private bool _xButton2Down;
    private bool _swallowX1Up;
    private bool _swallowX2Up;
    private int _swallowedKeyVk;

    public event Action<WheelMode>? WheelTriggered;
    public event Action<WheelMode>? WheelModeChanged;
    public event Action? WheelDismissed;

    public KeyboardDragHook(AppSettings settings)
    {
        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        UpdateBindings(settings);
    }

    public void UpdateBindings(AppSettings settings)
    {
        var (conv, tools) = settings.GetActiveBindings();
        _convertBinding = conv;
        _toolsBinding = tools;
        _watchedVks = new HashSet<int>(conv.Concat(tools));
        _suppressUntilRelease = false;

        if (_wheelActive)
        {
            _wheelActive = false;
            WheelDismissed?.Invoke();
        }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused && _wheelActive)
        {
            _wheelActive = false;
            WheelDismissed?.Invoke();
        }
    }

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

    public void MarkDropConsumed()
    {
        _wheelActive = false;
        _suppressUntilRelease = true;
    }

    public void NotifyWheelHidden()
    {
        _wheelActive = false;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_paused)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            int vk = AppSettings.NormalizeVk((int)info.vkCode);

            bool isKeyDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
            bool isKeyUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;

            if (isKeyDown && vk == NativeMethods.VK_ESCAPE && _wheelActive)
            {
                _wheelActive = false;
                _suppressUntilRelease = true;
                WheelDismissed?.Invoke();
            }
            else if ((isKeyDown || isKeyUp) && _watchedVks.Contains(vk))
            {
                if (isKeyUp && _swallowedKeyVk == vk)
                {
                    _swallowedKeyVk = 0;
                    EvaluateTriggers(vk, isDown: false);
                    return (IntPtr)1;
                }

                bool wasActive = _wheelActive;
                bool triggeredOrSwitched = EvaluateTriggers(vk, isDown: isKeyDown);

                // Swallow non-modifier macro keys (e.g. F13-F24, letters) when they actively summon the wheel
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

        return NativeMethods.CallNextHookEx(_kbHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

            if (msg == WM_LBUTTONDOWN)
            {
                _lButtonDown = true;
                _dragMoved = false;
                _lButtonDownPt = info.pt;
                _suppressUntilRelease = false;
            }
            else if (msg == WM_LBUTTONUP)
            {
                _lButtonDown = false;
                _dragMoved = false;
                _suppressUntilRelease = false;
            }
            else if (msg == WM_MOUSEMOVE)
            {
                if (_lButtonDown && !_paused)
                {
                    if (!_dragMoved &&
                        (Math.Abs(info.pt.x - _lButtonDownPt.x) >= DragThresholdPx ||
                         Math.Abs(info.pt.y - _lButtonDownPt.y) >= DragThresholdPx))
                    {
                        _dragMoved = true;
                    }

                    // Support pressing the trigger slightly before the shell drag image spawns
                    if (_dragMoved && !_wheelActive && !_suppressUntilRelease && AnyWatchedInputDown())
                    {
                        EvaluateTriggers(overrideVk: 0, isDown: false);
                    }
                }
            }
            else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP)
            {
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
                            if (shouldSwallowUp) return (IntPtr)1;
                        }
                        else
                        {
                            bool activatedOrSwitched = EvaluateTriggers(vk, isDown: true);
                            if (activatedOrSwitched)
                            {
                                if (vk == AppSettings.VkXButton1) _swallowX1Up = true;
                                else _swallowX2Up = true;
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private bool EvaluateTriggers(int overrideVk, bool isDown)
    {
        bool convDown = IsChordSatisfied(_convertBinding, overrideVk, isDown);
        bool toolsDown = IsChordSatisfied(_toolsBinding, overrideVk, isDown);

        WheelMode? desiredMode = null;
        if (convDown && toolsDown)
        {
            // Prefer the more specific chord (e.g. Alt+Shift over Shift); ties favor Tools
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
            if (_suppressUntilRelease)
                return false;

            if (!_wheelActive)
            {
                if (!IsActiveFileDrag())
                    return false;

                _wheelActive = true;
                _activeMode = desiredMode.Value;
                WheelTriggered?.Invoke(_activeMode);
                return true;
            }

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
            _suppressUntilRelease = false;
            if (_wheelActive)
            {
                _wheelActive = false;
                WheelDismissed?.Invoke();
            }
            return false;
        }
    }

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

    private bool AnyWatchedInputDown()
    {
        foreach (int vk in _watchedVks)
        {
            if (IsVkCurrentlyDown(vk, 0, false))
                return true;
        }
        return false;
    }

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