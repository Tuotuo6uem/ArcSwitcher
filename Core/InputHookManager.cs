using System.Diagnostics;
using System.Runtime.InteropServices;
using ArcSwitcher.Native;

namespace ArcSwitcher.Core;

public sealed class InputHookManager : IDisposable
{
    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private IntPtr _moduleHandle = IntPtr.Zero;

    // Keep delegate references alive to prevent GC collection while hooks are active.
    private readonly Win32.LowLevelProc _keyboardProc;
    private readonly Win32.LowLevelProc _mouseProc;

    private volatile bool _isSwitcherActive;
    private volatile bool _isPaused;

    public bool IsSwitcherActive
    {
        get => _isSwitcherActive;
        set => _isSwitcherActive = value;
    }

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            if (value)
            {
                SetMouseHookEnabled(false);
            }
        }
    }

    public event Action<bool>? AltTabTriggered;
    public event Action<int>? StepRequested;
    public event Action<int>? MouseWheelScrolled;
    public event Action? AltReleased;
    public event Action? CancelRequested;

    public InputHookManager()
    {
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public IntPtr KeyboardHookHandle => _keyboardHook;
    public int LastHookError { get; private set; }

    public void Install()
    {
        if (_keyboardHook != IntPtr.Zero) return;

        EnsureModuleHandle();
        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);
        LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (_keyboardHook == IntPtr.Zero && _moduleHandle != IntPtr.Zero)
        {
            // Fallback with NULL hMod (supported for WH_KEYBOARD_LL on Windows 7+).
            _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
            LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        }
    }

    /// <summary>
    /// Re-installs the keyboard hook cleanly (useful after boot load settles to ensure Windows did not drop it).
    /// Must be called on the UI message-pump thread.
    /// </summary>
    public void RefreshKeyboardHook()
    {
        if (_isSwitcherActive) return;

        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        EnsureModuleHandle();
        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);
        LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (_keyboardHook == IntPtr.Zero && _moduleHandle != IntPtr.Zero)
        {
            _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
            LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        }
    }

    /// <summary>
    /// Installs or removes WH_MOUSE_LL on demand so normal mouse movement has zero hook overhead
    /// and cannot trigger LowLevelHooksTimeout during heavy system load.
    /// Must be called on the UI message-pump thread.
    /// </summary>
    public void SetMouseHookEnabled(bool enabled)
    {
        if (enabled)
        {
            if (_mouseHook == IntPtr.Zero)
            {
                EnsureModuleHandle();
                _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
            }
        }
        else
        {
            if (_mouseHook != IntPtr.Zero)
            {
                Win32.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }
    }

    public void Uninstall()
    {
        SetMouseHookEnabled(false);

        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private void EnsureModuleHandle()
    {
        if (_moduleHandle != IntPtr.Zero) return;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _moduleHandle = Win32.GetModuleHandle(curModule?.ModuleName);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_isPaused)
        {
            int msg = wParam.ToInt32();
            var kbd = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);

            bool isKeyDown = msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN;
            bool isKeyUp = msg == Win32.WM_KEYUP || msg == Win32.WM_SYSKEYUP;
            bool altDown = (kbd.flags & Win32.LLKHF_ALTDOWN) != 0;

            if (isKeyDown)
            {
                if (kbd.vkCode == Win32.VK_TAB && altDown)
                {
                    bool shiftDown = (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0;
                    if (!_isSwitcherActive)
                    {
                        _isSwitcherActive = true;
                        AltTabTriggered?.Invoke(shiftDown);
                    }
                    else
                    {
                        StepRequested?.Invoke(shiftDown ? -1 : 1);
                    }
                    return (IntPtr)1;
                }

                if (_isSwitcherActive)
                {
                    if (kbd.vkCode == Win32.VK_ESCAPE)
                    {
                        _isSwitcherActive = false;
                        CancelRequested?.Invoke();
                        return (IntPtr)1;
                    }

                    if (kbd.vkCode == Win32.VK_UP || kbd.vkCode == Win32.VK_LEFT)
                    {
                        StepRequested?.Invoke(-1);
                        return (IntPtr)1;
                    }

                    if (kbd.vkCode == Win32.VK_DOWN || kbd.vkCode == Win32.VK_RIGHT)
                    {
                        StepRequested?.Invoke(1);
                        return (IntPtr)1;
                    }
                }
            }
            else if (isKeyUp)
            {
                if ((kbd.vkCode == Win32.VK_LMENU || kbd.vkCode == Win32.VK_RMENU) && _isSwitcherActive)
                {
                    _isSwitcherActive = false;
                    AltReleased?.Invoke();
                }
            }
        }

        return Win32.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_isPaused && _isSwitcherActive && wParam.ToInt32() == Win32.WM_MOUSEWHEEL)
        {
            var ms = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
            short delta = (short)((ms.mouseData >> 16) & 0xFFFF);
            if (delta != 0)
            {
                MouseWheelScrolled?.Invoke(delta);
            }
            return (IntPtr)1;
        }

        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        Uninstall();
    }
}
