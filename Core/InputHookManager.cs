using System.Diagnostics;
using System.Runtime.InteropServices;
using ArcSwitcher.Native;

namespace ArcSwitcher.Core;

/// <summary>
/// Runs WH_KEYBOARD_LL and on-demand WH_MOUSE_LL on a dedicated high-priority Win32 message-loop thread.
/// This isolates low-level input interception completely from WPF UI rendering, GC, and screenshot/WGC work,
/// preventing Windows LowLevelHooksTimeout drops during rapid Alt+Tab switching or heavy gaming load.
/// </summary>
public sealed class InputHookManager : IDisposable
{
    private const uint WM_APP_SET_MOUSE_HOOK = Win32.WM_APP + 101;
    private const uint WM_APP_REFRESH_KBD_HOOK = Win32.WM_APP + 102;

    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private IntPtr _moduleHandle = IntPtr.Zero;

    // Keep delegate references alive for the lifetime of the hook thread.
    private readonly Win32.LowLevelProc _keyboardProc;
    private readonly Win32.LowLevelProc _mouseProc;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private ManualResetEventSlim? _threadReadyEvent;
    private volatile bool _disposed;

    private volatile bool _isSwitcherActive;
    private volatile bool _isPaused;
    private volatile bool _swallowedTabDown;

    public IntPtr KeyboardHookHandle => _keyboardHook;
    public int LastHookError { get; private set; }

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

    public void Install()
    {
        if (_hookThread != null || _disposed) return;

        EnsureModuleHandle();
        _threadReadyEvent = new ManualResetEventSlim(false);
        _hookThread = new Thread(HookThreadMain)
        {
            Name = "ArcSwitcher.InputHookThread",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _hookThread.Start();
        _threadReadyEvent.Wait(3000);
    }

    /// <summary>
    /// Requests the dedicated hook thread to cleanly re-install WH_KEYBOARD_LL.
    /// </summary>
    public void RefreshKeyboardHook()
    {
        if (_hookThreadId == 0 || _isSwitcherActive) return;
        Win32.PostThreadMessage(_hookThreadId, WM_APP_REFRESH_KBD_HOOK, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// Installs or removes WH_MOUSE_LL on demand on the dedicated hook thread.
    /// </summary>
    public void SetMouseHookEnabled(bool enabled)
    {
        if (_hookThreadId == 0) return;
        Win32.PostThreadMessage(_hookThreadId, WM_APP_SET_MOUSE_HOOK, enabled ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
    }

    public void Uninstall()
    {
        uint tid = _hookThreadId;
        if (tid != 0)
        {
            Win32.PostThreadMessage(tid, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hookThread != null && _hookThread.IsAlive && Thread.CurrentThread != _hookThread)
        {
            _hookThread.Join(1500);
        }

        _hookThread = null;
        _hookThreadId = 0;
        _threadReadyEvent?.Dispose();
        _threadReadyEvent = null;
    }

    private void HookThreadMain()
    {
        // Force creation of the Win32 message queue before signaling readiness.
        Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _hookThreadId = Win32.GetCurrentThreadId();

        InstallKeyboardHookOnHookThread();
        _threadReadyEvent?.Set();

        try
        {
            while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero)
                {
                    if (msg.message == WM_APP_SET_MOUSE_HOOK)
                    {
                        SetMouseHookOnHookThread(msg.wParam != IntPtr.Zero);
                        continue;
                    }

                    if (msg.message == WM_APP_REFRESH_KBD_HOOK)
                    {
                        if (!_isSwitcherActive)
                        {
                            UninstallKeyboardHookOnHookThread();
                            InstallKeyboardHookOnHookThread();
                        }
                        continue;
                    }
                }

                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
        }
        finally
        {
            SetMouseHookOnHookThread(false);
            UninstallKeyboardHookOnHookThread();
            _hookThreadId = 0;
        }
    }

    private void InstallKeyboardHookOnHookThread()
    {
        if (_keyboardHook != IntPtr.Zero) return;

        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);
        LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (_keyboardHook == IntPtr.Zero && _moduleHandle != IntPtr.Zero)
        {
            _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
            LastHookError = _keyboardHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        }
    }

    private void UninstallKeyboardHookOnHookThread()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private void SetMouseHookOnHookThread(bool enabled)
    {
        if (enabled)
        {
            if (_mouseHook == IntPtr.Zero)
            {
                _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
                if (_mouseHook == IntPtr.Zero && _moduleHandle != IntPtr.Zero)
                {
                    _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
                }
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
            bool altDown = (kbd.flags & Win32.LLKHF_ALTDOWN) != 0 ||
                           (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0;

            if (isKeyDown)
            {
                if (kbd.vkCode == Win32.VK_TAB && altDown)
                {
                    bool shiftDown = (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0;
                    _swallowedTabDown = true;
                    if (!_isSwitcherActive)
                    {
                        _isSwitcherActive = true;
                        // Post mouse-hook installation asynchronously so KeyboardHookCallback returns immediately.
                        SetMouseHookEnabled(true);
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
                        SetMouseHookEnabled(false);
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
                if (kbd.vkCode == Win32.VK_TAB && _swallowedTabDown)
                {
                    _swallowedTabDown = false;
                    return (IntPtr)1;
                }

                if ((kbd.vkCode == Win32.VK_LMENU || kbd.vkCode == Win32.VK_RMENU || kbd.vkCode == Win32.VK_MENU) && _isSwitcherActive)
                {
                    _isSwitcherActive = false;
                    SetMouseHookEnabled(false);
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
        if (_disposed) return;
        _disposed = true;
        Uninstall();
    }
}
