using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Threading;
using ArcSwitcher.Core;
using ArcSwitcher.Native;
using ArcSwitcher.UI;
using WinForms = System.Windows.Forms;

namespace ArcSwitcher;

public partial class App : System.Windows.Application
{
    private ArcLayoutConfig _config = new();
    private InputHookManager? _hookManager;
    private SwitcherOverlayWindow? _overlayWindow;
    private Guid _overlayDesktopId = Guid.Empty;
    private SettingsWindow? _settingsWindow;
    private WindowEnumerator? _enumerator;
    private WinForms.NotifyIcon? _trayIcon;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showSettingsEvent;
    private RegisteredWaitHandle? _showSettingsWaitHandle;

    private const string SingleInstanceMutexName = "ArcSwitcher_SingleInstance_Mutex";
    private const string ShowSettingsEventName = "ArcSwitcher_ShowSettings_Event";

    // Tray menu items synced with settings
    private WinForms.ToolStripMenuItem? _pauseItem;
    private WinForms.ToolStripMenuItem? _themeLightItem;
    private WinForms.ToolStripMenuItem? _themeDarkItem;
    private WinForms.ToolStripMenuItem? _themeSystemItem;
    private WinForms.ToolStripMenuItem? _sideRightItem;
    private WinForms.ToolStripMenuItem? _sideLeftItem;
    private WinForms.ToolStripMenuItem? _sideTopItem;
    private WinForms.ToolStripMenuItem? _sideBottomItem;
    private WinForms.ToolStripMenuItem? _autoStartItem;
    private bool _isSyncingAutoStartCheck;

    private IntPtr _fgEventHook = IntPtr.Zero;
    private IntPtr _minEventHook = IntPtr.Zero;
    private IntPtr _lastForegroundHwnd = IntPtr.Zero;
    private Win32.WinEventDelegate? _winEventProc;
    private readonly SemaphoreSlim _bgCaptureGate = new(1, 1);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the already-running instance to open the settings window.
            try
            {
                using var wakeEvent = EventWaitHandle.OpenExisting(ShowSettingsEventName);
                wakeEvent.Set();
            }
            catch
            {
                // Ignore if the existing instance is still initializing or shutting down.
            }
            Shutdown();
            return;
        }

        _showSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEventName);
        _showSettingsWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _showSettingsEvent,
            (_, _) => OpenSettingsWindow(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        bool isSilentStart = e.Args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

        _config = ConfigManager.Load();
        _enumerator = new WindowEnumerator();
        _hookManager = new InputHookManager();
        CreateOverlayWindow();

        _hookManager.AltTabTriggered += reverse =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_hookManager == null || _enumerator == null) return;
                EnsureOverlayOnCurrentVirtualDesktop();
                if (_overlayWindow == null) return;

                bool opened = _overlayWindow.OpenSession(reverse);
                if (!opened)
                {
                    _hookManager.IsSwitcherActive = false;
                    _hookManager.SetMouseHookEnabled(false);
                }
            });
        };

        _hookManager.StepRequested += delta =>
        {
            Dispatcher.BeginInvoke(() => _overlayWindow?.StepSelection(delta));
        };

        _hookManager.MouseWheelScrolled += wheelDelta =>
        {
            Dispatcher.BeginInvoke(() => _overlayWindow?.OnMouseWheel(wheelDelta));
        };

        _hookManager.AltReleased += () =>
        {
            Dispatcher.BeginInvoke(() => _overlayWindow?.ConfirmSelection());
        };

        _hookManager.CancelRequested += () =>
        {
            Dispatcher.BeginInvoke(() => _overlayWindow?.CancelSession());
        };

        _hookManager.Install();
        SetupBackgroundPreviewCaching();
        _ = Task.Run(StartupManager.SyncStartupRegistrationIfEnabled);
        SetupTrayIcon(showStartupBalloon: !isSilentStart);

        if (isSilentStart)
        {
            // After boot load settles, refresh the keyboard hook and tray icon visibility once
            // so heavy logon CPU/disk spikes or delayed taskbar startup never leave us unresponsive.
            _ = PostBootStabilizeAsync();
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) => Cleanup();
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            _overlayWindow?.CancelSession();
        };
    }

    private void SetupBackgroundPreviewCaching()
    {
        if (_enumerator == null || _overlayWindow == null) return;

        // Warm up compact ~60KB JPEG fallback snapshots once at startup so any window minimized
        // later already has a crisp cached preview (< 1.5MB total RAM, 0% idle polling CPU).
        IntPtr ownHwnd = _overlayWindow.NativeHandle;
        _ = Task.Run(() =>
        {
            _enumerator.WarmupVisiblePreviews(ownHwnd);
            Guid activeDesktop = VirtualDesktopHelper.GetActiveDesktopId(ownHwnd);
            VirtualDesktopHelper.CaptureCurrentDesktopSnapshotIfStale(activeDesktop, minIntervalSeconds: 0);
            Dispatcher.BeginInvoke(() => _overlayWindow?.TrimIdleMemory());
        });

        _winEventProc = OnWinEvent;
        _fgEventHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_FOREGROUND,
            Win32.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            Win32.WINEVENT_OUTOFCONTEXT);

        _minEventHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MINIMIZESTART,
            Win32.EVENT_SYSTEM_MINIMIZESTART,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            Win32.WINEVENT_OUTOFCONTEXT);
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero || _enumerator == null || _overlayWindow == null) return;
        if (hwnd == _overlayWindow.NativeHandle || _overlayWindow.IsSessionOpen) return;

        if (eventType == Win32.EVENT_SYSTEM_FOREGROUND)
        {
            // Lightly cache both the window we are leaving and the newly focused window (throttled to 30s per window),
            // strictly skipping fullscreen/borderless 3D game windows and limiting concurrency to 1.
            IntPtr prevHwnd = _lastForegroundHwnd;
            _lastForegroundHwnd = hwnd;

            if (prevHwnd != IntPtr.Zero && prevHwnd != hwnd && prevHwnd != _overlayWindow.NativeHandle)
            {
                _ = CaptureBackgroundWindowSafeAsync(prevHwnd, delayMs: 0);
            }

            _ = CaptureBackgroundWindowSafeAsync(hwnd, delayMs: 350);
        }
        else if (eventType == Win32.EVENT_SYSTEM_MINIMIZESTART)
        {
            // Fallback capture if this window wasn't cached yet when minimized (skip fullscreen games).
            if (!_enumerator.HasCachedPreview(hwnd))
            {
                _ = Task.Run(async () =>
                {
                    if (!await _bgCaptureGate.WaitAsync(0)) return;
                    try
                    {
                        if (_overlayWindow?.IsSessionOpen == true) return;
                        if (_enumerator.IsFullscreenGameWindow(hwnd)) return;
                        _enumerator.CaptureWindowPreview(hwnd, maxWidth: 960, returnBitmapSource: false);
                    }
                    finally
                    {
                        _bgCaptureGate.Release();
                    }
                });
            }
        }
    }

    private async Task CaptureBackgroundWindowSafeAsync(IntPtr hwnd, int delayMs)
    {
        if (delayMs > 0) await Task.Delay(delayMs);
        if (_enumerator == null || _overlayWindow == null || _overlayWindow.IsSessionOpen) return;
        if (!await _bgCaptureGate.WaitAsync(0)) return;
        try
        {
            if (_overlayWindow.IsSessionOpen) return;
            if (_enumerator.IsFullscreenGameWindow(hwnd)) return;
            if (_enumerator.CaptureFallbackCacheIfStale(hwnd, minIntervalSeconds: 30))
            {
                _ = Dispatcher.BeginInvoke(() => _overlayWindow?.ScheduleIdleMemoryTrim());
            }
        }
        finally
        {
            _bgCaptureGate.Release();
        }
    }

    private void SetupTrayIcon(bool showStartupBalloon)
    {
        var menu = new WinForms.ContextMenuStrip();

        // 0. 预览
        menu.Items.Add("打开弧形切换器预览", null, (_, _) => TriggerPreview());

        // 1. 设置面板
        menu.Items.Add("设置面板...", null, (_, _) => OpenSettingsWindow());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        // 2. 临时暂停拦截
        _pauseItem = new WinForms.ToolStripMenuItem("临时暂停拦截 Alt + Tab")
        {
            CheckOnClick = true
        };
        _pauseItem.CheckedChanged += (_, _) =>
        {
            bool paused = _pauseItem.Checked;
            if (_hookManager != null)
            {
                _hookManager.IsPaused = paused;
            }
            if (paused)
            {
                _overlayWindow?.CancelSession();
            }
            if (_trayIcon != null)
            {
                _trayIcon.Text = paused
                    ? "ArcSwitcher (已暂停拦截)"
                    : "ArcSwitcher - 弧形任务切换器 (Alt + Tab)";
            }
        };
        menu.Items.Add(_pauseItem);

        // 3. 主题配色子菜单
        var themeMenu = new WinForms.ToolStripMenuItem("主题配色");
        _themeLightItem = new WinForms.ToolStripMenuItem("纯白（亮色）", null, (_, _) => SetTheme(SwitcherThemeMode.Light));
        _themeDarkItem = new WinForms.ToolStripMenuItem("深色", null, (_, _) => SetTheme(SwitcherThemeMode.Dark));
        _themeSystemItem = new WinForms.ToolStripMenuItem("跟随系统", null, (_, _) => SetTheme(SwitcherThemeMode.System));
        themeMenu.DropDownItems.AddRange(new WinForms.ToolStripItem[]
        {
            _themeLightItem, _themeDarkItem, _themeSystemItem
        });
        menu.Items.Add(themeMenu);

        // 5. 圆弧位置子菜单（上 / 下 / 左 / 右）
        var sideMenu = new WinForms.ToolStripMenuItem("圆弧位置");
        _sideRightItem = new WinForms.ToolStripMenuItem("屏幕右侧（向左推出）", null, (_, _) => SetSide(ArcSide.Right));
        _sideLeftItem = new WinForms.ToolStripMenuItem("屏幕左侧（向右推出）", null, (_, _) => SetSide(ArcSide.Left));
        _sideTopItem = new WinForms.ToolStripMenuItem("屏幕上方（向下推出）", null, (_, _) => SetSide(ArcSide.Top));
        _sideBottomItem = new WinForms.ToolStripMenuItem("屏幕下方（向上推出）", null, (_, _) => SetSide(ArcSide.Bottom));
        sideMenu.DropDownItems.AddRange(new WinForms.ToolStripItem[]
        {
            _sideRightItem, _sideLeftItem, _sideTopItem, _sideBottomItem
        });
        menu.Items.Add(sideMenu);

        // 4. 开机自动启动
        _autoStartItem = new WinForms.ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = true,
            Checked = StartupManager.IsAutoStartEnabled()
        };
        _autoStartItem.CheckedChanged += (_, _) =>
        {
            if (_isSyncingAutoStartCheck) return;
            _isSyncingAutoStartCheck = true;
            try
            {
                StartupManager.SetAutoStart(_autoStartItem.Checked);
                _autoStartItem.Checked = StartupManager.IsAutoStartEnabled();
            }
            finally
            {
                _isSyncingAutoStartCheck = false;
            }
        };
        menu.Items.Add(_autoStartItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 ArcSwitcher", null, (_, _) => Shutdown());

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "ArcSwitcher - 弧形任务切换器 (Alt + Tab)",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenSettingsWindow();

        SyncTrayMenuChecks();

        if (showStartupBalloon)
        {
            _trayIcon.ShowBalloonTip(
                3000,
                "ArcSwitcher 已在后台运行",
                "按下 Alt + Tab 体验弧形任务切换器，再次双击程序或托盘图标可打开设置。",
                WinForms.ToolTipIcon.Info);
        }
    }

    private void SetTheme(SwitcherThemeMode theme)
    {
        _config.Theme = theme;
        ConfigManager.Save(_config);
        SyncTrayMenuChecks();
        _settingsWindow?.LoadFromConfig();
    }

    private void SetSide(ArcSide side)
    {
        _config.Side = side;
        ConfigManager.Save(_config);
        SyncTrayMenuChecks();
        _settingsWindow?.LoadFromConfig();
    }

    private void SyncTrayMenuChecks()
    {
        if (_themeLightItem != null) _themeLightItem.Checked = _config.Theme == SwitcherThemeMode.Light;
        if (_themeDarkItem != null) _themeDarkItem.Checked = _config.Theme == SwitcherThemeMode.Dark;
        if (_themeSystemItem != null) _themeSystemItem.Checked = _config.Theme == SwitcherThemeMode.System;

        if (_sideRightItem != null) _sideRightItem.Checked = _config.Side == ArcSide.Right;
        if (_sideLeftItem != null) _sideLeftItem.Checked = _config.Side == ArcSide.Left;
        if (_sideTopItem != null) _sideTopItem.Checked = _config.Side == ArcSide.Top;
        if (_sideBottomItem != null) _sideBottomItem.Checked = _config.Side == ArcSide.Bottom;
    }

    private void CreateOverlayWindow()
    {
        if (_enumerator == null) return;

        if (_overlayWindow != null)
        {
            _overlayWindow.DisposeResources();
            try { _overlayWindow.Close(); } catch { }
            _overlayWindow = null;
        }

        _overlayWindow = new SwitcherOverlayWindow(_enumerator, _config);
        var helper = new System.Windows.Interop.WindowInteropHelper(_overlayWindow);
        helper.EnsureHandle();
        _overlayDesktopId = VirtualDesktopHelper.GetActiveDesktopId(_overlayWindow.NativeHandle);

        _overlayWindow.SessionClosed += () =>
        {
            if (_hookManager != null)
            {
                _hookManager.IsSwitcherActive = false;
                _hookManager.SetMouseHookEnabled(false);
            }
        };

        _overlayWindow.TaskbarRecreated += () =>
        {
            Dispatcher.BeginInvoke(RefreshTrayIconVisibility);
        };
    }

    private void EnsureOverlayOnCurrentVirtualDesktop()
    {
        if (_overlayWindow == null || _enumerator == null)
        {
            CreateOverlayWindow();
            return;
        }

        IntPtr overlayHwnd = _overlayWindow.NativeHandle;
        Guid activeDesktopId = VirtualDesktopHelper.GetActiveDesktopId(overlayHwnd);

        // If the user switched to another virtual desktop (Desktop 2, 3, ...), or if the hidden overlay's
        // desktop binding cannot be confirmed, recreate the overlay directly on the active virtual desktop.
        bool desktopChanged = activeDesktopId != Guid.Empty && activeDesktopId != _overlayDesktopId;
        bool unknownAndNotStrict = activeDesktopId == Guid.Empty &&
                                   !VirtualDesktopHelper.IsWindowOnCurrentVirtualDesktopStrict(overlayHwnd);

        if (desktopChanged || unknownAndNotStrict)
        {
            CreateOverlayWindow();
            if (activeDesktopId != Guid.Empty)
            {
                _overlayDesktopId = activeDesktopId;
            }
        }
    }

    private void TriggerPreview()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_hookManager == null) return;
            EnsureOverlayOnCurrentVirtualDesktop();
            if (_overlayWindow == null) return;

            _hookManager.IsSwitcherActive = true;
            if (_overlayWindow.OpenSession(false))
            {
                _hookManager.SetMouseHookEnabled(true);
            }
            else
            {
                _hookManager.IsSwitcherActive = false;
                _hookManager.SetMouseHookEnabled(false);
            }
        });
    }

    private async Task PostBootStabilizeAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(6));
        await Dispatcher.InvokeAsync(() =>
        {
            _hookManager?.RefreshKeyboardHook();
            RefreshTrayIconVisibility();
            if (_autoStartItem != null)
            {
                _isSyncingAutoStartCheck = true;
                try
                {
                    _autoStartItem.Checked = StartupManager.IsAutoStartEnabled();
                }
                finally
                {
                    _isSyncingAutoStartCheck = false;
                }
            }
        });
    }

    private void RefreshTrayIconVisibility()
    {
        if (_trayIcon == null) return;
        _trayIcon.Visible = false;
        _trayIcon.Visible = true;
    }

    private void OpenSettingsWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_settingsWindow != null && _settingsWindow.IsLoaded)
            {
                _settingsWindow.LoadFromConfig();
                _settingsWindow.WindowState = WindowState.Normal;
                _settingsWindow.Topmost = true;
                _settingsWindow.Activate();
                _settingsWindow.Topmost = false;
                return;
            }

            _settingsWindow = new SettingsWindow(_config, SyncTrayMenuChecks, TriggerPreview);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Topmost = true;
            _settingsWindow.Activate();
            _settingsWindow.Topmost = false;
        });
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(240, 28, 34, 48));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var arcPen = new Pen(Color.FromArgb(230, 120, 195, 255), 2.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(arcPen, 11, 5, 22, 22, 125, 110);

        using var dotBrush = new SolidBrush(Color.White);
        g.FillEllipse(dotBrush, 7, 13, 6, 6);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            Win32.DestroyIcon(hIcon);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    private void Cleanup()
    {
        if (_fgEventHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_fgEventHook);
            _fgEventHook = IntPtr.Zero;
        }
        if (_minEventHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_minEventHook);
            _minEventHook = IntPtr.Zero;
        }

        _hookManager?.Dispose();
        _hookManager = null;

        _overlayWindow?.DisposeResources();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _showSettingsWaitHandle?.Unregister(null);
        _showSettingsWaitHandle = null;

        _showSettingsEvent?.Dispose();
        _showSettingsEvent = null;

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
