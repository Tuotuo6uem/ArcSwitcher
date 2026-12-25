using System.Diagnostics;
using System.Runtime.InteropServices;
using ArcSwitcher.Native;

namespace ArcSwitcher.Core;

public sealed class InputHookManager : IDisposable
{
    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;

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
        set => _isPaused = value;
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

    public void Install()
    {
        if (_keyboardHook != IntPtr.Zero) return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr moduleHandle = Win32.GetModuleHandle(curModule?.ModuleName);

        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, moduleHandle, 0);
        _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, moduleHandle, 0);
    }

    public void Uninstall()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        if (_mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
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
                    // Allow Alt key-up to pass through so the OS never thinks Alt is stuck.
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
