using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ArcSwitcher.Core;
using ArcSwitcher.Native;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Screen = System.Windows.Forms.Screen;

namespace ArcSwitcher.UI;

public partial class SwitcherOverlayWindow : Window
{
    private static readonly Brush LightHintBg = FreezeBrush(Color.FromArgb(204, 255, 255, 255));
    private static readonly Brush LightHintBorder = FreezeBrush(Color.FromArgb(238, 255, 255, 255));
    private static readonly Brush LightHintFg = FreezeBrush(Color.FromArgb(255, 38, 43, 54));
    private static readonly Brush LightTint = FreezeBrush(Color.FromArgb(14, 0, 0, 0));

    private static readonly Brush DarkHintBg = FreezeBrush(Color.FromArgb(168, 18, 21, 28));
    private static readonly Brush DarkHintBorder = FreezeBrush(Color.FromArgb(46, 255, 255, 255));
    private static readonly Brush DarkHintFg = FreezeBrush(Color.FromArgb(220, 255, 255, 255));
    private static readonly Brush LightFpsFg = FreezeBrush(Color.FromArgb(255, 37, 99, 235));
    private static readonly Brush DarkFpsFg = FreezeBrush(Color.FromArgb(255, 96, 165, 250));
    private static readonly Brush DarkTint = FreezeBrush(Color.FromArgb(34, 0, 0, 0));
    private static readonly Brush GameDarkScrim = FreezeBrush(Color.FromArgb(96, 10, 14, 24));
    private static readonly Brush GameLightScrim = FreezeBrush(Color.FromArgb(62, 10, 14, 24));

    private static readonly HashSet<string> NonGameProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc",
        "code", "devenv", "rider64", "idea64", "antigravity", "windowsterminal", "powershell",
        "pwsh", "cmd", "weixin", "qq", "wechat", "dingtalk", "feishu", "slack", "discord",
        "wps", "winword", "excel", "powerpnt", "notion", "obsidian", "notepad", "notepad++"
    };

    private static Brush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly WindowEnumerator _enumerator;
    private readonly ArcLayoutConfig _config;
    private readonly WgcCaptureManager _wgcManager = new();
    private readonly Dictionary<IntPtr, (WgcWindowStream Stream, WindowCardControl Card)> _liveStreams = new();
    private readonly List<WindowCardControl> _allSlots = new();
    private readonly List<WindowCardControl> _realCards = new();
    private readonly List<DesktopCardControl> _miniAllSlots = new();
    private readonly List<DesktopCardControl> _miniRealCards = new();
    private readonly DispatcherTimer _idleMemoryTrimTimer;
    private readonly DispatcherTimer _liveStreamSyncTimer;

    private IntPtr _hwnd = IntPtr.Zero;
    private int _sessionId;
    private const int SeamlessWrapMinWindows = 4;

    private bool _isOpen;
    private bool _isRenderLoopAttached;
    private volatile bool _isWheelAnimating;
    private bool _isDarkTheme;
    private bool _isDualWheelActive;
    private bool _isGamePerformanceActive;
    private bool _highResTimerActive;
    private bool _priorityBoosted;
    private IntPtr _activeGameHwnd = IntPtr.Zero;
    private int _targetCaptureWidth = 1280;
    private int _currentDesktopIndex;
    private Guid _currentDesktopId = Guid.Empty;
    private Rectangle _lastMonitorBounds;
    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    private double _currentPosition;
    private double _targetPosition;
    private double _wheelAccumulator;

    private double _miniCurrentPosition;
    private double _miniTargetPosition;
    private double _miniWheelAccumulator;
    private bool _desktopWheelInteracted;

    private double _cardWidth;
    private double _cardHeight;
    private double _miniCardWidth;
    private double _miniCardHeight;
    private long _lastRenderTick;
    private long _fpsWindowStartTick;
    private int _fpsFrameCount;
    private uint _taskbarCreatedMsg;

    public event Action? SessionClosed;
    public event Action? TaskbarRecreated;

    public bool IsSessionOpen => _isOpen;
    public IntPtr NativeHandle => _hwnd;

    public SwitcherOverlayWindow(WindowEnumerator enumerator, ArcLayoutConfig config)
    {
        InitializeComponent();
        _enumerator = enumerator;
        _config = config;

        _idleMemoryTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _idleMemoryTrimTimer.Tick += (_, _) =>
        {
            _idleMemoryTrimTimer.Stop();
            if (!_isOpen)
            {
                TrimIdleMemory();
            }
        };

        _liveStreamSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _liveStreamSyncTimer.Tick += (_, _) =>
        {
            _liveStreamSyncTimer.Stop();
            if (_isOpen)
            {
                SyncLiveStreams();
            }
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;

            // Strip any residual border/caption style so DWM glass never draws a 1px frame.
            long style = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_STYLE).ToInt64();
            style &= ~(Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_BORDER);
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_STYLE, new IntPtr(style));

            long exStyle = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle | Win32.WS_EX_TOOLWINDOW));

            // Disable Win11 DWM rounded corners & border on the full-screen overlay.
            uint noRound = Win32.DWMWCP_DONOTROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(uint));
            uint noBorder = Win32.DWMWA_COLOR_NONE;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));

            // Extend DWM glass across the entire client area while keeping DirectX hardware acceleration (AllowsTransparency=False).
            var hwndSource = HwndSource.FromHwnd(_hwnd);
            if (hwndSource?.CompositionTarget != null)
            {
                hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
            }
            var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

            _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");
            hwndSource?.AddHook(WndProc);
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            TaskbarRecreated?.Invoke();
        }
        return IntPtr.Zero;
    }

    public bool OpenSession(bool reverseDirection)
    {
        // Guard against stacking ArcSwitcher on top of Windows Native Task Switcher
        // (e.g., if an elevated Admin window bypassed a non-Admin hook on the first Alt+Tab).
        if (IsNativeTaskSwitcherInForeground())
        {
            return false;
        }

        _idleMemoryTrimTimer.Stop();
        _sessionId++;
        int currentSession = _sessionId;

        var windows = _enumerator.GetSwitchableWindows(_hwnd);
        _isDualWheelActive = _config.EnableDualWheel;
        if (windows.Count == 0 && !_isDualWheelActive)
        {
            return false;
        }

        _isDarkTheme = ConfigManager.ResolveIsDarkTheme(_config.Theme);
        ApplyOverlayTheme();

        Win32.GetCursorPos(out var cursorPt);
        var screen = Screen.FromPoint(new System.Drawing.Point(cursorPt.X, cursorPt.Y));
        _lastMonitorBounds = screen.Bounds;

        _isGamePerformanceActive = _config.AutoGamePerformanceMode &&
                                   DetectFullscreenGame(screen.Bounds, windows, out _activeGameHwnd);
        if (!_isGamePerformanceActive)
        {
            _activeGameHwnd = IntPtr.Zero;
            // Start non-blocking D3D11 warmup on a background thread immediately so dual-GPU laptops
            // never stall the WPF UI thread for 350-500ms after an idle memory trim.
            if (_config.PreviewMode != WindowPreviewMode.StaticHdSnapshot)
            {
                _wgcManager.WarmupAsync();
            }
        }

        // Request 1ms Windows timer precision & AboveNormal scheduling ONLY while overlay is open
        // so desktop CompositionTarget.Rendering wakes up cleanly at full 120Hz+ (0% idle cost on close).
        if (!_highResTimerActive)
        {
            Win32.timeBeginPeriod(1);
            _highResTimerActive = true;
        }
        if (!_priorityBoosted)
        {
            SetProcessPrioritySafe(ProcessPriorityClass.AboveNormal);
            _priorityBoosted = true;
        }

        PositionOnScreen(screen.Bounds);

        double scaleFactor = Math.Clamp(Height / 1080.0, 0.72, 1.45) * Math.Clamp(_config.CardSizeScale, 0.65, 1.5);
        _cardWidth = _config.BaseCardWidth * scaleFactor;
        _cardHeight = _config.BaseCardHeight * scaleFactor;
        _miniCardWidth = _cardWidth * 0.50;
        _miniCardHeight = _cardHeight * 0.50;
        _targetCaptureWidth = Math.Clamp(
            (int)(screen.Bounds.Width * 0.48 * Math.Max(1.0, _config.CardSizeScale)),
            960,
            1440);

        BuildCardSlots(windows);
        BuildMiniWheelSlots();

        int initialIndex = windows.Count > 1
            ? (reverseDirection ? windows.Count - 1 : 1)
            : 0;

        _targetPosition = initialIndex;
        _currentPosition = windows.Count > 1 ? Math.Max(0, initialIndex - 0.35) : 0;
        _wheelAccumulator = 0;

        _miniTargetPosition = _currentDesktopIndex;
        _miniCurrentPosition = _currentDesktopIndex;
        _miniWheelAccumulator = 0;
        _desktopWheelInteracted = false;

        UpdateCardLayouts();
        UpdateMiniWheelLayouts();

        _isOpen = true;
        _lastRenderTick = Stopwatch.GetTimestamp();
        _fpsWindowStartTick = _lastRenderTick;
        _fpsFrameCount = 0;
        FpsText.Text = "-- FPS";
        AttachRenderLoop();

        Show();
        Topmost = true;
        ApplyLiveBackdropBlur();

        // Defer WGC live stream creation slightly so the opening roll-in animation runs at full 120+ FPS.
        ScheduleLiveStreamSync();

        // Asynchronously backfill any uncached window icons off the UI thread so hung windows never stall Alt+Tab.
        var missingIcons = windows.Where(w => w.Icon == null).Select(w => w.Handle).ToList();
        if (missingIcons.Count > 0)
        {
            _ = Task.Run(() =>
            {
                foreach (var h in missingIcons)
                {
                    if (_sessionId != currentSession) return;
                    var icon = _enumerator.FetchAndCacheIcon(h);
                    if (icon == null || _sessionId != currentSession) continue;

                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (_sessionId != currentSession) return;
                        var targetCard = _realCards.FirstOrDefault(c => c.WindowItem?.Handle == h);
                        targetCard?.SetIcon(icon);
                    });
                }
            });
        }

        int captureWidth = _isGamePerformanceActive ? Math.Min(_targetCaptureWidth, 760) : _targetCaptureWidth;
        IntPtr skipGameHwnd = _activeGameHwnd;
        var snapshotTargets = windows
            .Select((w, idx) => (w.Handle, idx, HasPreview: w.Preview != null))
            .Where(x => !(_isGamePerformanceActive && (x.HasPreview || x.Handle == skipGameHwnd)))
            .ToList();
        if (snapshotTargets.Count > 0)
        {
            _ = Task.Run(() =>
            {
                Parallel.ForEach(
                    snapshotTargets,
                    new ParallelOptions { MaxDegreeOfParallelism = _isGamePerformanceActive ? 1 : 2 },
                    entry =>
                    {
                        if (_sessionId != currentSession) return;
                        var preview = _enumerator.CaptureWindowPreview(entry.Handle, captureWidth);
                        if (preview == null || _sessionId != currentSession) return;

                        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        {
                            if (_sessionId != currentSession) return;
                            var targetCard = _realCards.FirstOrDefault(c => c.WindowItem?.Handle == entry.Handle);
                            targetCard?.SetPreview(preview, isLiveStream: false);
                        });
                    });
            });
        }

        return true;
    }

    private void ApplyOverlayTheme()
    {
        BackdropTint.Fill = _isDarkTheme ? DarkTint : LightTint;
        bool showAnyHint = _config.ShowHintBar || _config.ShowFpsCounter;
        HintBorder.Visibility = showAnyHint ? Visibility.Visible : Visibility.Collapsed;
        HintBorder.Background = _isDarkTheme ? DarkHintBg : LightHintBg;
        HintBorder.BorderBrush = _isDarkTheme ? DarkHintBorder : LightHintBorder;
        HintText.Visibility = _config.ShowHintBar ? Visibility.Visible : Visibility.Collapsed;
        HintText.Foreground = _isDarkTheme ? DarkHintFg : LightHintFg;
        FpsText.Visibility = _config.ShowFpsCounter ? Visibility.Visible : Visibility.Collapsed;
        FpsText.Margin = _config.ShowHintBar ? new Thickness(10, 0, 0, 0) : new Thickness(0);
        FpsText.Foreground = _isDarkTheme ? DarkFpsFg : LightFpsFg;
        string closePart = _config.ShowHoverCloseButton ? "  ·  悬停点 × 关闭窗口" : "";
        string dualPart = _isDualWheelActive ? "  ·  小转盘悬停滚轮/点击切换桌面" : "";
        HintText.Text = $"滚轮 / Tab 切换窗口{dualPart}  ·  松开 Alt 或点击确认{closePart}  ·  Esc 取消";
    }

    private void BuildMiniWheelSlots()
    {
        DesktopWheelCanvas.Children.Clear();
        _miniAllSlots.Clear();
        _miniRealCards.Clear();
        _currentDesktopIndex = 0;
        _currentDesktopId = Guid.Empty;

        if (!_isDualWheelActive)
        {
            DesktopWheelCanvas.Visibility = Visibility.Collapsed;
            return;
        }

        DesktopWheelCanvas.Visibility = Visibility.Visible;
        var desktops = VirtualDesktopHelper.GetAllVirtualDesktops(_hwnd, includeNewDesktopCard: true);
        _enumerator.PopulateDesktopSummaries(_hwnd, desktops);

        for (int i = 0; i < desktops.Count; i++)
        {
            if (desktops[i].IsCurrent)
            {
                _currentDesktopIndex = i;
                _currentDesktopId = desktops[i].Id;
                break;
            }
        }

        int padSlots = _config.ShowPlaceholderFrames ? 5 : 0;

        for (int s = -padSlots; s < 0; s++)
        {
            var placeholder = DesktopCardControl.CreatePlaceholder(
                s, _miniCardWidth, _miniCardHeight, _isDarkTheme, _config.PlaceholderOpacity);
            _miniAllSlots.Add(placeholder);
            DesktopWheelCanvas.Children.Add(placeholder);
        }

        int realDesktopCount = desktops.Count(d => !d.IsNewDesktopAction);
        bool allowDesktopDelete = _config.ShowHoverCloseButton && realDesktopCount > 1;

        for (int i = 0; i < desktops.Count; i++)
        {
            var info = desktops[i];
            var card = new DesktopCardControl(
                info, i, _miniCardWidth, _miniCardHeight, _isDarkTheme, _isGamePerformanceActive, _dpiScaleX,
                canDelete: allowDesktopDelete && !info.IsNewDesktopAction);

            card.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                ActivateDesktopCard(card);
            };

            card.DeleteRequested += () => DeleteDesktopCard(card);

            _miniRealCards.Add(card);
            _miniAllSlots.Add(card);
            DesktopWheelCanvas.Children.Add(card);
        }

        for (int s = desktops.Count; s < desktops.Count + padSlots; s++)
        {
            var placeholder = DesktopCardControl.CreatePlaceholder(
                s, _miniCardWidth, _miniCardHeight, _isDarkTheme, _config.PlaceholderOpacity);
            _miniAllSlots.Add(placeholder);
            DesktopWheelCanvas.Children.Add(placeholder);
        }
    }

    private void BuildCardSlots(List<WindowItem> windows)
    {
        CardsCanvas.Children.Clear();
        _allSlots.Clear();
        _realCards.Clear();

        bool usePlaceholders = _config.ShowPlaceholderFrames && !IsSeamlessWrapActive(windows.Count);
        int padSlots = usePlaceholders ? _config.MaxVisibleSideCards + 1 : 0;

        for (int s = -padSlots; s < 0; s++)
        {
            var placeholder = WindowCardControl.CreatePlaceholder(
                s, _cardWidth, _cardHeight, _isDarkTheme, _config.PlaceholderOpacity);
            _allSlots.Add(placeholder);
            CardsCanvas.Children.Add(placeholder);
        }

        for (int i = 0; i < windows.Count; i++)
        {
            var card = new WindowCardControl(
                windows[i], i, _cardWidth, _cardHeight, _isDarkTheme, _config.TitleBarMode, _config.ShowHoverCloseButton, _isGamePerformanceActive, _dpiScaleX);

            card.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                ConfirmAndActivate(card.SlotIndex);
            };

            card.CloseRequested += () => CloseWindowCard(card);

            _realCards.Add(card);
            _allSlots.Add(card);
            CardsCanvas.Children.Add(card);
        }

        for (int s = windows.Count; s < windows.Count + padSlots; s++)
        {
            var placeholder = WindowCardControl.CreatePlaceholder(
                s, _cardWidth, _cardHeight, _isDarkTheme, _config.PlaceholderOpacity);
            _allSlots.Add(placeholder);
            CardsCanvas.Children.Add(placeholder);
        }
    }

    private void CloseWindowCard(WindowCardControl card)
    {
        if (!_isOpen || card.WindowItem == null) return;

        StopLiveStreamForHandle(card.WindowItem.Handle, cacheSnapshot: false);
        Win32.PostMessage(card.WindowItem.Handle, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        int removedIndex = _realCards.IndexOf(card);
        if (removedIndex < 0) return;

        _realCards.RemoveAt(removedIndex);
        _allSlots.Remove(card);
        CardsCanvas.Children.Remove(card);

        if (_realCards.Count == 0 && !_isDualWheelActive)
        {
            CancelSession();
            return;
        }

        // Re-index remaining real cards and trailing placeholder slots smoothly.
        for (int i = 0; i < _realCards.Count; i++)
        {
            _realCards[i].SlotIndex = i;
        }

        int trailingIndex = _realCards.Count;
        foreach (var slot in _allSlots)
        {
            if (slot.IsPlaceholder && slot.SlotIndex >= removedIndex)
            {
                slot.SlotIndex = trailingIndex++;
            }
        }

        if (!IsSeamlessWrapActive(_realCards.Count))
        {
            int maxIdx = Math.Max(0, _realCards.Count - 1);
            _targetPosition = Math.Clamp(_targetPosition, 0, maxIdx);
            _currentPosition = Math.Clamp(_currentPosition, 0, maxIdx);
        }

        UpdateCardLayouts();
        ScheduleLiveStreamSync();
    }

    private bool IsSeamlessWrapActive(int count) =>
        _config.WrapAroundScroll && count >= SeamlessWrapMinWindows;

    public void StepSelection(int delta)
    {
        // Tab / Shift+Tab / Arrow keys ONLY rotate the Big Wheel.
        if (!_isOpen || _realCards.Count <= 1) return;
        if (_desktopWheelInteracted)
        {
            _desktopWheelInteracted = false;
            UpdateMiniWheelLayouts();
        }

        if (IsSeamlessWrapActive(_realCards.Count))
        {
            _targetPosition = Math.Round(_targetPosition) + delta;
        }
        else
        {
            int next = (int)Math.Round(_targetPosition) + delta;
            if (next >= _realCards.Count) next = 0;
            if (next < 0) next = _realCards.Count - 1;
            _targetPosition = next;
        }

        _isWheelAnimating = true;
        AttachRenderLoop();
        ScheduleLiveStreamSync();
    }

    public void OnMouseWheel(int wheelDelta)
    {
        if (!_isOpen) return;

        int effectiveDelta = _config.InvertWheelDirection ? -wheelDelta : wheelDelta;

        // Route mouse wheel to the Small Desktop Wheel ONLY when the cursor is inside its curved region.
        if (_isDualWheelActive && _miniRealCards.Count > 1 && IsCursorOverMiniWheel())
        {
            bool wasInteracted = _desktopWheelInteracted;
            _desktopWheelInteracted = true;
            _miniWheelAccumulator += effectiveDelta;
            const double miniThreshold = 100.0;

            while (Math.Abs(_miniWheelAccumulator) >= miniThreshold)
            {
                int direction = _miniWheelAccumulator < 0 ? 1 : -1;
                _miniWheelAccumulator -= Math.Sign(_miniWheelAccumulator) * 120.0;

                double next = Math.Round(_miniTargetPosition) + direction;
                _miniTargetPosition = Math.Clamp(next, 0, _miniRealCards.Count - 1);
            }
            _isWheelAnimating = true;
            AttachRenderLoop();
            if (!wasInteracted)
            {
                UpdateMiniWheelLayouts();
            }
            return;
        }

        if (_realCards.Count <= 1) return;
        if (_desktopWheelInteracted)
        {
            _desktopWheelInteracted = false;
            UpdateMiniWheelLayouts();
        }

        _wheelAccumulator += effectiveDelta;
        const double stepThreshold = 100.0;
        bool stepped = false;

        while (Math.Abs(_wheelAccumulator) >= stepThreshold)
        {
            int direction = _wheelAccumulator < 0 ? 1 : -1;
            _wheelAccumulator -= Math.Sign(_wheelAccumulator) * 120.0;

            double next = Math.Round(_targetPosition) + direction;
            _targetPosition = IsSeamlessWrapActive(_realCards.Count)
                ? next
                : Math.Clamp(next, 0, _realCards.Count - 1);
            stepped = true;
        }

        if (stepped)
        {
            _isWheelAnimating = true;
            AttachRenderLoop();
            ScheduleLiveStreamSync();
        }
    }

    private void ScheduleLiveStreamSync()
    {
        _liveStreamSyncTimer.Stop();
        _liveStreamSyncTimer.Start();
    }

    private bool IsCursorOverMiniWheel()
    {
        if (!_isDualWheelActive || _miniAllSlots.Count == 0) return false;
        if (!Win32.GetCursorPos(out var pt)) return false;

        double dipX = pt.X / _dpiScaleX - Left;
        double dipY = pt.Y / _dpiScaleY - Top;
        const double pad = 16.0;

        for (int i = 0; i < _miniAllSlots.Count; i++)
        {
            var slot = _miniAllSlots[i];
            if (slot.Visibility != Visibility.Visible) continue;
            var r = slot.LayoutBounds;
            if (r.Width <= 0 || r.Height <= 0) continue;
            if (dipX >= r.Left - pad && dipX <= r.Right + pad &&
                dipY >= r.Top - pad && dipY <= r.Bottom + pad)
            {
                return true;
            }
        }

        return false;
    }

    public void ConfirmSelection()
    {
        if (!_isOpen) return;

        // If the user last scrolled the Small Desktop Wheel to another desktop or "+ New Desktop",
        // releasing Alt confirms that desktop switch directly.
        if (_isDualWheelActive && _desktopWheelInteracted && _miniRealCards.Count > 0)
        {
            int miniIdx = Math.Clamp((int)Math.Round(_miniTargetPosition), 0, _miniRealCards.Count - 1);
            var targetCard = _miniRealCards[miniIdx];
            if (targetCard.DesktopInfo != null &&
                (targetCard.DesktopInfo.IsNewDesktopAction || !targetCard.DesktopInfo.IsCurrent))
            {
                ActivateDesktopCard(targetCard);
                return;
            }
        }

        int count = _realCards.Count;
        int selectedIndex = -1;
        if (count > 0)
        {
            int rounded = (int)Math.Round(_targetPosition);
            selectedIndex = IsSeamlessWrapActive(count)
                ? ((rounded % count) + count) % count
                : Math.Clamp(rounded, 0, count - 1);
        }

        ConfirmAndActivate(selectedIndex);
    }

    private void ActivateDesktopCard(DesktopCardControl card)
    {
        var info = card.DesktopInfo;
        if (info == null)
        {
            CancelSession();
            return;
        }

        int currentIndex = _currentDesktopIndex;
        bool wasGameMode = _isGamePerformanceActive;
        Rectangle monitorBounds = _lastMonitorBounds;

        CloseOverlayInternal(captureDesktopSnapshot: false);

        if (info.IsNewDesktopAction)
        {
            VirtualDesktopHelper.CreateNewVirtualDesktop();
            SchedulePostSwitchSnapshot(wasGameMode, monitorBounds);
            return;
        }

        if (!info.IsCurrent && info.Index != currentIndex)
        {
            VirtualDesktopHelper.SwitchToDesktop(info.Id, currentIndex, info.Index);
            SchedulePostSwitchSnapshot(wasGameMode, monitorBounds);
        }
    }

    private void DeleteDesktopCard(DesktopCardControl card)
    {
        var info = card.DesktopInfo;
        if (!_isOpen || info == null || info.IsNewDesktopAction || info.Id == Guid.Empty) return;

        Guid originalId = _currentDesktopId;
        Guid targetId = info.Id;
        bool deletingCurrent = originalId == targetId;
        bool wasGameMode = _isGamePerformanceActive;
        Rectangle monitorBounds = _lastMonitorBounds;

        // Fast silent Direct COM removal:
        // - If deleting ANOTHER desktop, remove it silently in-place without closing or leaving the current desktop!
        // - If deleting the CURRENT desktop, close overlay and remove directly in 1 step.
        if (!deletingCurrent)
        {
            if (VirtualDesktopHelper.TryDirectRemoveDesktop(targetId, originalId))
            {
                // Rebuild Small Wheel smoothly in-place so remaining desktop numbers & counts stay 100% accurate!
                double prevMiniPos = _miniTargetPosition;
                BuildMiniWheelSlots();
                int maxMini = Math.Max(0, _miniRealCards.Count - 1);
                _miniTargetPosition = Math.Clamp(prevMiniPos, 0, maxMini);
                _miniCurrentPosition = Math.Clamp(_miniCurrentPosition, 0, maxMini);
                UpdateMiniWheelLayouts();
                return;
            }
        }
        else
        {
            CloseOverlayInternal(captureDesktopSnapshot: false);
            if (VirtualDesktopHelper.TryDirectRemoveDesktop(targetId, Guid.Empty))
            {
                SchedulePostSwitchSnapshot(wasGameMode, monitorBounds);
                return;
            }
            VirtualDesktopHelper.DeleteDesktop(originalId, targetId);
            SchedulePostSwitchSnapshot(wasGameMode, monitorBounds);
            return;
        }

        // Fallback if Direct COM is unavailable on an unknown future Windows build.
        CloseOverlayInternal(captureDesktopSnapshot: false);
        VirtualDesktopHelper.DeleteDesktop(originalId, targetId);
    }

    private void SchedulePostSwitchSnapshot(bool wasGameMode, Rectangle monitorBounds)
    {
        if (wasGameMode || !_config.EnableDualWheel) return;
        IntPtr ownHwnd = _hwnd;
        _ = Task.Run(async () =>
        {
            await Task.Delay(750);
            if (_isOpen) return;
            Guid newDesktopId = VirtualDesktopHelper.GetActiveDesktopId(ownHwnd);
            VirtualDesktopHelper.CaptureCurrentDesktopSnapshotIfStale(newDesktopId, monitorBounds, minIntervalSeconds: 2);
        });
    }

    public void CancelSession()
    {
        if (!_isOpen) return;
        CloseOverlayInternal(captureDesktopSnapshot: true);
    }

    private void ConfirmAndActivate(int index)
    {
        IntPtr targetHandle = (index >= 0 && index < _realCards.Count && _realCards[index].WindowItem != null)
            ? _realCards[index].WindowItem!.Handle
            : IntPtr.Zero;

        CloseOverlayInternal(captureDesktopSnapshot: true);

        if (targetHandle != IntPtr.Zero)
        {
            WindowEnumerator.ActivateWindow(targetHandle);
        }
    }

    private void CloseOverlayInternal(bool captureDesktopSnapshot = true)
    {
        bool wasGameMode = _isGamePerformanceActive;
        Guid closedDesktopId = _currentDesktopId;
        Rectangle monitorBounds = _lastMonitorBounds;

        _isOpen = false;
        _isWheelAnimating = false;
        _liveStreamSyncTimer.Stop();
        _sessionId++;
        DetachRenderLoop();
        StopAllLiveStreams(cacheSnapshots: !_isGamePerformanceActive);
        SetDwmAccent(Win32.AccentState.ACCENT_DISABLED, 0);
        if (_isGamePerformanceActive)
        {
            _isGamePerformanceActive = false;
            _activeGameHwnd = IntPtr.Zero;
        }
        if (_priorityBoosted)
        {
            _priorityBoosted = false;
            SetProcessPrioritySafe(ProcessPriorityClass.Normal);
        }
        if (_highResTimerActive)
        {
            _highResTimerActive = false;
            Win32.timeEndPeriod(1);
        }
        Hide();
        CardsCanvas.Children.Clear();
        DesktopWheelCanvas.Children.Clear();
        _allSlots.Clear();
        _realCards.Clear();
        _miniAllSlots.Clear();
        _miniRealCards.Clear();
        _idleMemoryTrimTimer.Stop();
        _idleMemoryTrimTimer.Start();
        SessionClosed?.Invoke();

        if (captureDesktopSnapshot && !wasGameMode && _config.EnableDualWheel && closedDesktopId != Guid.Empty)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(320);
                if (_isOpen) return;
                VirtualDesktopHelper.CaptureCurrentDesktopSnapshotIfStale(closedDesktopId, monitorBounds, minIntervalSeconds: 12);
            });
        }
    }

    public void ScheduleIdleMemoryTrim()
    {
        if (_isOpen) return;
        _idleMemoryTrimTimer.Stop();
        _idleMemoryTrimTimer.Start();
    }

    public void TrimIdleMemory()
    {
        if (_isOpen) return;

        // Release D3D11/DXGI device while idle and trigger non-blocking background GC
        // so the dedicated input hook thread is never stalled by a stop-the-world blocking pause.
        _wgcManager.ReleaseIdleDevice();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        Win32.SetProcessWorkingSetSize(Win32.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
    }

    public void DisposeResources()
    {
        if (_highResTimerActive)
        {
            _highResTimerActive = false;
            Win32.timeEndPeriod(1);
        }
        if (_priorityBoosted)
        {
            _priorityBoosted = false;
            SetProcessPrioritySafe(ProcessPriorityClass.Normal);
        }
        StopAllLiveStreams(cacheSnapshots: false);
        _wgcManager.Dispose();
    }

    private void SyncLiveStreams()
    {
        // In game performance mode, disable live WGC streams completely so zero GPU readback competes with the 3D game.
        if (!_isOpen || _realCards.Count == 0 ||
            _isGamePerformanceActive ||
            _config.PreviewMode == WindowPreviewMode.StaticHdSnapshot)
        {
            StopAllLiveStreams(cacheSnapshots: !_isGamePerformanceActive);
            return;
        }

        // Non-blocking D3D11 readiness check: if still initializing on background thread, retry shortly.
        if (!_wgcManager.IsReady)
        {
            if (!_wgcManager.IsConfirmedUnsupported)
            {
                int capturedSession = _sessionId;
                _wgcManager.WarmupAsync(() =>
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (_isOpen && _sessionId == capturedSession)
                        {
                            ScheduleLiveStreamSync();
                        }
                    });
                });
            }
            return;
        }

        var desiredHandles = new HashSet<IntPtr>();
        int count = _realCards.Count;
        int roundedTarget = (int)Math.Round(_targetPosition);
        int focusedIdx = IsSeamlessWrapActive(count)
            ? ((roundedTarget % count) + count) % count
            : Math.Clamp(roundedTarget, 0, count - 1);

        if (_config.PreviewMode == WindowPreviewMode.LiveFocusedOnly)
        {
            var focusedCard = _realCards[focusedIdx];
            if (focusedCard.WindowItem is { IsMinimized: false } item && item.Handle != IntPtr.Zero)
            {
                desiredHandles.Add(item.Handle);
            }
        }
        else if (_config.PreviewMode == WindowPreviewMode.LiveAllVisible)
        {
            bool seamlessWrap = IsSeamlessWrapActive(count);
            for (int i = 0; i < count; i++)
            {
                var card = _realCards[i];
                if (card.WindowItem is not { IsMinimized: false } item || item.Handle == IntPtr.Zero)
                    continue;

                double delta = card.SlotIndex - _targetPosition;
                if (seamlessWrap)
                {
                    delta = ((delta % count) + count) % count;
                    if (delta > count * 0.5) delta -= count;
                }

                if (Math.Abs(delta) <= _config.MaxVisibleSideCards + 0.5)
                {
                    desiredHandles.Add(item.Handle);
                }
            }
        }

        // Stop streams no longer needed, preserving their latest crisp frame.
        var toStop = _liveStreams.Keys.Where(h => !desiredHandles.Contains(h)).ToList();
        foreach (var h in toStop)
        {
            StopLiveStreamForHandle(h, cacheSnapshot: true);
        }

        // Start streams for newly desired cards.
        // In game performance mode, avoid live WGC GPU readback on the saturated 3D game window
        // and relax capture rate so the wheel animation stays completely stutter-free.
        int frameIntervalMs = _isGamePerformanceActive
            ? 66
            : (_config.PreviewMode == WindowPreviewMode.LiveFocusedOnly ? 16 : 33);
        foreach (var h in desiredHandles)
        {
            if (_isGamePerformanceActive && h == _activeGameHwnd) continue;
            if (_liveStreams.ContainsKey(h)) continue;
            var card = _realCards.FirstOrDefault(c => c.WindowItem?.Handle == h);
            if (card == null) continue;

            int capturedSession = _sessionId;
            var stream = _wgcManager.TryStartWindowStream(
                h,
                _targetCaptureWidth,
                frameIntervalMs,
                Dispatcher,
                wb =>
                {
                    if (!_isOpen || _sessionId != capturedSession) return;
                    card.SetPreview(wb, isLiveStream: true);
                },
                () => _isWheelAnimating);

            if (stream != null)
            {
                _liveStreams[h] = (stream, card);
            }
        }
    }

    private void StopLiveStreamForHandle(IntPtr hwnd, bool cacheSnapshot)
    {
        if (!_liveStreams.TryGetValue(hwnd, out var entry)) return;
        _liveStreams.Remove(hwnd);

        // Grab a frozen snapshot quickly on UI thread, then offload JPEG compression AND
        // WinRT/D3D11 stream teardown onto a background thread so UI scrolling never stalls.
        BitmapSource? frozen = cacheSnapshot ? entry.Stream.CaptureFrozenSnapshot() : null;
        var streamToDispose = entry.Stream;

        if (_isOpen && frozen != null)
        {
            entry.Card.FreezeCurrentLiveFrame(frozen);
        }

        _ = Task.Run(() =>
        {
            if (frozen != null)
            {
                _enumerator.UpdateCachedPreview(hwnd, frozen);
            }
            streamToDispose.Dispose();
        });
    }

    private void StopAllLiveStreams(bool cacheSnapshots)
    {
        if (_liveStreams.Count == 0) return;
        var keys = _liveStreams.Keys.ToList();
        foreach (var h in keys)
        {
            StopLiveStreamForHandle(h, cacheSnapshots);
        }
    }

    private void AttachRenderLoop()
    {
        if (_isRenderLoopAttached) return;
        _isRenderLoopAttached = true;
        _lastRenderTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void DetachRenderLoop()
    {
        if (!_isRenderLoopAttached) return;
        _isRenderLoopAttached = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_isOpen)
        {
            DetachRenderLoop();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastRenderTick) / (double)Stopwatch.Frequency;
        _lastRenderTick = now;

        if (_config.ShowFpsCounter)
        {
            _fpsFrameCount++;
            double fpsElapsed = (now - _fpsWindowStartTick) / (double)Stopwatch.Frequency;
            if (fpsElapsed >= 0.25)
            {
                int fps = (int)Math.Round(_fpsFrameCount / fpsElapsed);
                FpsText.Text = $"{fps} FPS";
                _fpsFrameCount = 0;
                _fpsWindowStartTick = now;
            }
        }

        dt = Math.Clamp(dt, 0.001, 0.05);
        double alpha = 1.0 - Math.Exp(-_config.SmoothLambda * dt);

        bool mainChanged = false;
        if (_allSlots.Count > 0)
        {
            double diff = _targetPosition - _currentPosition;
            if (Math.Abs(diff) < 0.0005)
            {
                if (_currentPosition != _targetPosition)
                {
                    _currentPosition = _targetPosition;
                    mainChanged = true;
                }
            }
            else
            {
                _currentPosition += diff * alpha;
                mainChanged = true;
            }
        }

        bool miniChanged = false;
        if (_isDualWheelActive && _miniAllSlots.Count > 0)
        {
            double miniDiff = _miniTargetPosition - _miniCurrentPosition;
            if (Math.Abs(miniDiff) < 0.0005)
            {
                if (_miniCurrentPosition != _miniTargetPosition)
                {
                    _miniCurrentPosition = _miniTargetPosition;
                    miniChanged = true;
                }
            }
            else
            {
                _miniCurrentPosition += miniDiff * alpha;
                miniChanged = true;
            }
        }

        if (mainChanged) UpdateCardLayouts();
        if (miniChanged) UpdateMiniWheelLayouts();

        bool stillMoving = Math.Abs(_targetPosition - _currentPosition) > 0.0005 ||
                           (_isDualWheelActive && Math.Abs(_miniTargetPosition - _miniCurrentPosition) > 0.0005);
        _isWheelAnimating = Math.Abs(_targetPosition - _currentPosition) > 0.008 ||
                            (_isDualWheelActive && Math.Abs(_miniTargetPosition - _miniCurrentPosition) > 0.008);

        // Once both wheels settle completely (and FPS counter is off), detach Rendering
        // so high-refresh displays (120Hz/240Hz) don't spin idle frames while overlay stays open.
        if (!stillMoving && !mainChanged && !miniChanged && !_config.ShowFpsCounter)
        {
            DetachRenderLoop();
        }
    }

    private void ComputeArcBaseGeometry(
        out double centerX,
        out double centerY,
        out bool isHorizontalArc,
        out bool isLeftSide,
        out bool isTopSide,
        out double vRadius,
        out double vAnchorCenterX,
        out double vCircleCenterX,
        out double hRadiusX,
        out double hRadiusY,
        out double hAnchorCenterY,
        out double hCircleCenterY)
    {
        double screenW = Width;
        double screenH = Height;
        centerX = screenW * 0.5;
        centerY = screenH * 0.5;

        isHorizontalArc = _config.Side == ArcSide.Top || _config.Side == ArcSide.Bottom;
        isLeftSide = _config.Side == ArcSide.Left;
        isTopSide = _config.Side == ArcSide.Top;

        // In Dual-Wheel mode (Right / Left), nudge the Main Wheel subtly inward so both concentric wheels
        // sit in harmonious balance with generous separation and zero corner overlap.
        double effectiveAnchorRatio = _isDualWheelActive
            ? Math.Clamp(_config.ArcAnchorXRatio - 0.048, 0.42, 0.78)
            : _config.ArcAnchorXRatio;

        // Vertical arc (Right / Left) geometry
        vRadius = screenH * _config.ArcRadiusHeightRatio;
        vAnchorCenterX = isLeftSide
            ? screenW * (1.0 - effectiveAnchorRatio) - _cardWidth * 0.30
            : screenW * effectiveAnchorRatio + _cardWidth * 0.30;
        vCircleCenterX = isLeftSide
            ? vAnchorCenterX - vRadius
            : vAnchorCenterX + vRadius;

        // Horizontal flat elliptical arc (Top / Bottom) geometry
        hRadiusX = screenW * _config.ArcRadiusHeightRatio * 1.15;
        hRadiusY = hRadiusX * 0.34;
        double edgeOffsetRatio = Math.Clamp(1.0 - _config.ArcAnchorXRatio, 0.14, 0.45);
        double effectiveEdgeOffset = _isDualWheelActive
            ? Math.Clamp(edgeOffsetRatio * 0.68 + 0.075, 0.16, 0.38)
            : edgeOffsetRatio * 0.68;
        hAnchorCenterY = isTopSide
            ? screenH * effectiveEdgeOffset + _cardHeight * 0.25
            : screenH * (1.0 - effectiveEdgeOffset) - _cardHeight * 0.25;
        hCircleCenterY = isTopSide
            ? hAnchorCenterY - hRadiusY
            : hAnchorCenterY + hRadiusY;
    }

    private void UpdateCardLayouts()
    {
        if (_allSlots.Count == 0) return;

        double screenW = Width;
        double screenH = Height;

        ComputeArcBaseGeometry(
            out double centerX,
            out double centerY,
            out bool isHorizontalArc,
            out bool isLeftSide,
            out bool isTopSide,
            out double vRadius,
            out _,
            out double vCircleCenterX,
            out double hRadiusX,
            out double hRadiusY,
            out _,
            out double hCircleCenterY);

        double angleStepRad = _config.AngleStepDegrees * Math.PI / 180.0;
        double twoSigmaSq = 2.0 * _config.PopoutSigma * _config.PopoutSigma;
        double hPopoutDistance = screenW * _config.PopoutDistanceWidthRatio;
        double vPopoutDistance = screenH * _config.PopoutDistanceWidthRatio * 1.25;

        bool seamlessWrap = IsSeamlessWrapActive(_realCards.Count);
        int realCount = _realCards.Count;

        for (int i = 0; i < _allSlots.Count; i++)
        {
            var card = _allSlots[i];
            double delta = card.SlotIndex - _currentPosition;

            if (seamlessWrap && !card.IsPlaceholder)
            {
                delta = ((delta % realCount) + realCount) % realCount;
                if (delta > realCount * 0.5)
                {
                    delta -= realCount;
                }
            }

            double absDelta = Math.Abs(delta);

            if (absDelta > _config.MaxVisibleSideCards + 0.8)
            {
                card.Visibility = Visibility.Collapsed;
                continue;
            }

            card.Visibility = Visibility.Visible;

            double theta = delta * angleStepRad;
            double focusFactor = Math.Exp(-(delta * delta) / twoSigmaSq);

            double finalCenterX;
            double finalCenterY;

            if (isHorizontalArc)
            {
                // Wide & flat elliptical arc across the top or bottom of the screen.
                double arcCenterX = centerX + hRadiusX * Math.Sin(theta);
                double arcCenterY = isTopSide
                    ? hCircleCenterY + hRadiusY * Math.Cos(theta)
                    : hCircleCenterY - hRadiusY * Math.Cos(theta);

                double popoutSignY = isTopSide ? 1.0 : -1.0;
                finalCenterX = arcCenterX;
                finalCenterY = arcCenterY + popoutSignY * vPopoutDistance * focusFactor;
            }
            else
            {
                // Right / Left vertical arc.
                double arcCenterX = isLeftSide
                    ? vCircleCenterX + vRadius * Math.Cos(theta)
                    : vCircleCenterX - vRadius * Math.Cos(theta);
                double arcCenterY = centerY + vRadius * Math.Sin(theta);

                double popoutSignX = isLeftSide ? 1.0 : -1.0;
                finalCenterX = arcCenterX + popoutSignX * hPopoutDistance * focusFactor;
                finalCenterY = arcCenterY;
            }

            double edgeT = Math.Clamp(absDelta / _config.MaxVisibleSideCards, 0.0, 1.0);
            double arcScale = _config.NeighborBaseScale + (_config.MinEdgeScale - _config.NeighborBaseScale) * edgeT;
            double finalScale = arcScale + (_config.FocusScale - arcScale) * focusFactor;

            double opacity = Math.Clamp(1.0 - Math.Pow(edgeT, 1.8) * 0.65, 0.25, 1.0);
            if (absDelta > _config.MaxVisibleSideCards)
            {
                double fadeOut = 1.0 - (absDelta - _config.MaxVisibleSideCards) / 0.8;
                opacity *= Math.Clamp(fadeOut, 0.0, 1.0);
            }

            int zIndex = 1000 - (int)Math.Round(absDelta * 100);

            double x = finalCenterX - _cardWidth * 0.5;
            double y = finalCenterY - _cardHeight * 0.5;

            card.UpdateVisualState(x, y, finalScale, opacity, focusFactor, zIndex);
        }
    }

    private void UpdateMiniWheelLayouts()
    {
        if (!_isDualWheelActive || _miniAllSlots.Count == 0) return;

        double screenW = Width;
        double screenH = Height;

        ComputeArcBaseGeometry(
            out double centerX,
            out double centerY,
            out bool isHorizontalArc,
            out bool isLeftSide,
            out bool isTopSide,
            out double vRadius,
            out double vAnchorCenterX,
            out _,
            out double hRadiusX,
            out double hRadiusY,
            out double hAnchorCenterY,
            out _);

        const int miniMaxVisibleSide = 4;
        double miniAngleStepRad = Math.Clamp(_config.AngleStepDegrees * 1.32, 14.5, 22.0) * Math.PI / 180.0;

        // Vertical concentric inner arc (Right / Left): sits closer to the screen edge so corners never overlap Big Wheel.
        double radialGap = Math.Max(54.0, screenW * 0.042);
        double vRadialOffset = _cardWidth * 0.52 + _miniCardWidth * 0.50 + radialGap;
        double rawMiniAnchorX = isLeftSide
            ? vAnchorCenterX - vRadialOffset
            : vAnchorCenterX + vRadialOffset;
        double minSafeX = _miniCardWidth * 0.52 + 10.0;
        double maxSafeX = Math.Max(minSafeX, screenW - _miniCardWidth * 0.52 - 10.0);
        double miniAnchorCenterX = Math.Clamp(rawMiniAnchorX, minSafeX, maxSafeX);

        double miniVRadius = Math.Clamp(
            vRadius * 0.66,
            Math.Max(_miniCardHeight * 1.55, screenH * 0.25),
            Math.Max(vRadius * 0.78, _miniCardHeight * 1.65));
        double miniVCircleCenterX = isLeftSide
            ? miniAnchorCenterX - miniVRadius
            : miniAnchorCenterX + miniVRadius;

        // Horizontal concentric inner elliptical arc (Top / Bottom): sits cleanly between the Big Wheel and screen edge.
        double hRadialGap = Math.Max(14.0, screenH * 0.014);
        double hRadialOffset = _cardHeight * 0.47 + _miniCardHeight * 0.50 + hRadialGap;
        double rawMiniAnchorY = isTopSide
            ? hAnchorCenterY - hRadialOffset
            : hAnchorCenterY + hRadialOffset;
        double minSafeY = _miniCardHeight * 0.54 + 12.0;
        double maxSafeY = Math.Max(minSafeY, screenH - _miniCardHeight * 0.54 - 12.0);
        double miniAnchorCenterY = Math.Clamp(rawMiniAnchorY, minSafeY, maxSafeY);

        double miniHRadiusX = hRadiusX * 0.68;
        double miniHRadiusY = hRadiusY * 0.68;
        double miniHCircleCenterY = isTopSide
            ? miniAnchorCenterY - miniHRadiusY
            : miniAnchorCenterY + miniHRadiusY;

        int centeredSlot = (int)Math.Round(_miniTargetPosition);

        for (int i = 0; i < _miniAllSlots.Count; i++)
        {
            var card = _miniAllSlots[i];
            double delta = card.SlotIndex - _miniCurrentPosition;
            double absDelta = Math.Abs(delta);

            if (absDelta > miniMaxVisibleSide + 0.8)
            {
                card.Visibility = Visibility.Collapsed;
                continue;
            }

            card.Visibility = Visibility.Visible;

            double theta = delta * miniAngleStepRad;
            double finalCenterX;
            double finalCenterY;

            // No focus pop-out on the Small Wheel: cards ride smoothly along the concentric inner arc.
            if (isHorizontalArc)
            {
                finalCenterX = centerX + miniHRadiusX * Math.Sin(theta);
                finalCenterY = isTopSide
                    ? miniHCircleCenterY + miniHRadiusY * Math.Cos(theta)
                    : miniHCircleCenterY - miniHRadiusY * Math.Cos(theta);
            }
            else
            {
                finalCenterX = isLeftSide
                    ? miniVCircleCenterX + miniVRadius * Math.Cos(theta)
                    : miniVCircleCenterX - miniVRadius * Math.Cos(theta);
                finalCenterY = centerY + miniVRadius * Math.Sin(theta);
            }

            double edgeT = Math.Clamp(absDelta / miniMaxVisibleSide, 0.0, 1.0);
            double finalScale = 1.02 - 0.22 * edgeT;

            double opacity = Math.Clamp(1.0 - Math.Pow(edgeT, 1.7) * 0.62, 0.28, 1.0);
            if (absDelta > miniMaxVisibleSide)
            {
                double fadeOut = 1.0 - (absDelta - miniMaxVisibleSide) / 0.8;
                opacity *= Math.Clamp(fadeOut, 0.0, 1.0);
            }

            int zIndex = 500 - (int)Math.Round(absDelta * 80);
            bool isCenteredSelected = _desktopWheelInteracted && !card.IsPlaceholder && card.SlotIndex == centeredSlot;

            double x = finalCenterX - _miniCardWidth * 0.5;
            double y = finalCenterY - _miniCardHeight * 0.5;

            card.UpdateVisualState(x, y, finalScale, opacity, isCenteredSelected, zIndex);
        }
    }

    private void PositionOnScreen(Rectangle physicalBounds)
    {
        double dpiScaleX = 1.0;
        double dpiScaleY = 1.0;

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }
        else
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            dpiScaleX = g.DpiX / 96.0;
            dpiScaleY = g.DpiY / 96.0;
        }

        _dpiScaleX = dpiScaleX;
        _dpiScaleY = dpiScaleY;

        Left = physicalBounds.Left / dpiScaleX;
        Top = physicalBounds.Top / dpiScaleY;
        Width = physicalBounds.Width / dpiScaleX;
        Height = physicalBounds.Height / dpiScaleY;
    }

    private void ApplyLiveBackdropBlur()
    {
        if (_hwnd == IntPtr.Zero) return;

        // Re-assert transparent composition background & full-client glass frame.
        var hwndSource = HwndSource.FromHwnd(_hwnd);
        if (hwndSource?.CompositionTarget != null)
        {
            hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);

        if (_isGamePerformanceActive)
        {
            // Bypass expensive full-screen DWM Acrylic blur over a 99%-loaded 3D game;
            // use a lightweight translucent scrim so the wheel renders at full smoothness.
            SetDwmAccent(Win32.AccentState.ACCENT_DISABLED, 0);
            BackdropTint.Fill = _isDarkTheme ? GameDarkScrim : GameLightScrim;
            return;
        }

        if (!_config.EnableBackgroundBlur || _config.FastBlurRadius <= 0)
        {
            SetDwmAccent(Win32.AccentState.ACCENT_DISABLED, 0);
            BackdropTint.Fill = System.Windows.Media.Brushes.Transparent;
            return;
        }

        int strength = Math.Clamp(_config.FastBlurRadius, 1, 22);
        if (strength <= 7)
        {
            // Lighter real-time DWM blur behind (keeps underlying video & animated wallpapers live).
            SetDwmAccent(Win32.AccentState.ACCENT_ENABLE_BLURBEHIND, 0);
            byte tintAlpha = (byte)Math.Clamp(strength * 4, 4, 30);
            BackdropTint.Fill = _isDarkTheme
                ? new SolidColorBrush(Color.FromArgb((byte)(tintAlpha + 14), 8, 12, 20))
                : new SolidColorBrush(Color.FromArgb(tintAlpha, 0, 0, 0));
        }
        else
        {
            // Deep real-time Windows 10/11 Acrylic Gaussian blur behind.
            double t = (strength - 7) / 15.0; // 0.0 .. 1.0
            byte alpha = (byte)Math.Clamp(Math.Round(18 + t * 96), 12, 120);
            uint abgr = _isDarkTheme
                ? ((uint)alpha << 24) | 0x0018120Cu  // Dark slate tint (ABGR: B=18, G=12, R=0C)
                : ((uint)alpha << 24) | 0x00F8F5F0u; // Soft frosted white tint
            SetDwmAccent(Win32.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND, abgr);
            BackdropTint.Fill = System.Windows.Media.Brushes.Transparent;
        }
    }

    private void SetDwmAccent(Win32.AccentState state, uint gradientColorAbgr)
    {
        if (_hwnd == IntPtr.Zero) return;

        var accent = new Win32.AccentPolicy
        {
            AccentState = state,
            AccentFlags = state == Win32.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND ? 2u : 0u,
            GradientColor = gradientColorAbgr,
            AnimationId = 0
        };

        int size = Marshal.SizeOf<Win32.AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new Win32.WindowCompositionAttributeData
            {
                Attribute = 19, // WCA_ACCENT_POLICY
                Data = ptr,
                SizeOfData = size
            };
            Win32.SetWindowCompositionAttribute(_hwnd, ref data);
        }
        catch
        {
            // Ignore on unsupported Windows builds.
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static bool IsNativeTaskSwitcherInForeground()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        var sb = new System.Text.StringBuilder(128);
        if (Win32.GetClassName(fg, sb, sb.Capacity) <= 0) return false;
        string cls = sb.ToString();
        return string.Equals(cls, "XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(cls, "MultitaskingViewFrame", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(cls, "TaskSwitcherWnd", StringComparison.OrdinalIgnoreCase);
    }

    private bool DetectFullscreenGame(Rectangle monitorBounds, List<WindowItem> windows, out IntPtr gameHwnd)
    {
        gameHwnd = IntPtr.Zero;
        IntPtr fg = Win32.GetForegroundWindow();

        // 1. Check Windows native fullscreen D3D / busy notification state.
        bool qunsFullscreen = false;
        if (Win32.SHQueryUserNotificationState(out var state) == 0)
        {
            qunsFullscreen = state == Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                             state == Win32.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY;
        }

        if (qunsFullscreen && fg != IntPtr.Zero)
        {
            var fgItem = windows.FirstOrDefault(w => w.Handle == fg);
            if (fgItem == null || string.IsNullOrEmpty(fgItem.ProcessName) ||
                !NonGameProcessNames.Contains(fgItem.ProcessName))
            {
                gameHwnd = fg;
                return true;
            }
        }

        // 2. Scan ALL non-minimized switchable windows (including WS_POPUP | WS_MAXIMIZE & DPI-scaled borderless games).
        foreach (var w in windows)
        {
            if (w.IsMinimized || w.Handle == IntPtr.Zero) continue;
            if (_enumerator.IsFullscreenGameWindow(w.Handle, monitorBounds))
            {
                gameHwnd = w.Handle;
                return true;
            }
        }

        return false;
    }

    private static void SetProcessPrioritySafe(ProcessPriorityClass priority)
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = priority;
        }
        catch
        {
            // Ignore if priority change is not permitted.
        }
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelSession();
    }
}
