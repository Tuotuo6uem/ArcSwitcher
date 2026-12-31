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
    private static readonly Brush DarkTint = FreezeBrush(Color.FromArgb(34, 0, 0, 0));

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
    private readonly DispatcherTimer _idleMemoryTrimTimer;

    private IntPtr _hwnd = IntPtr.Zero;
    private int _sessionId;
    private bool _isOpen;
    private bool _isDarkTheme;
    private int _targetCaptureWidth = 1280;

    private double _currentPosition;
    private double _targetPosition;
    private double _wheelAccumulator;

    private double _cardWidth;
    private double _cardHeight;
    private long _lastRenderTick;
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
        _idleMemoryTrimTimer.Stop();
        _sessionId++;
        int currentSession = _sessionId;

        var windows = _enumerator.GetSwitchableWindows(_hwnd);
        if (windows.Count == 0)
        {
            return false;
        }

        _isDarkTheme = ConfigManager.ResolveIsDarkTheme(_config.Theme);
        ApplyOverlayTheme();

        Win32.GetCursorPos(out var cursorPt);
        var screen = Screen.FromPoint(new System.Drawing.Point(cursorPt.X, cursorPt.Y));

        PositionOnScreen(screen.Bounds);

        double scaleFactor = Math.Clamp(Height / 1080.0, 0.72, 1.45) * Math.Clamp(_config.CardSizeScale, 0.65, 1.5);
        _cardWidth = _config.BaseCardWidth * scaleFactor;
        _cardHeight = _config.BaseCardHeight * scaleFactor;
        _targetCaptureWidth = Math.Clamp(
            (int)(screen.Bounds.Width * 0.48 * Math.Max(1.0, _config.CardSizeScale)),
            960,
            1440);

        BuildCardSlots(windows);

        int initialIndex = windows.Count > 1
            ? (reverseDirection ? windows.Count - 1 : 1)
            : 0;

        _targetPosition = initialIndex;
        _currentPosition = windows.Count > 1 ? Math.Max(0, initialIndex - 0.35) : 0;
        _wheelAccumulator = 0;

        UpdateCardLayouts();

        _isOpen = true;
        _lastRenderTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering -= OnCompositionRendering;
        CompositionTarget.Rendering += OnCompositionRendering;

        Show();
        Topmost = true;
        ApplyLiveBackdropBlur();

        SyncLiveStreams();

        int captureWidth = _targetCaptureWidth;
        var snapshotTargets = windows.Select((w, idx) => (w.Handle, idx)).ToList();
        _ = Task.Run(() =>
        {
            Parallel.ForEach(
                snapshotTargets,
                new ParallelOptions { MaxDegreeOfParallelism = 2 },
                entry =>
                {
                    if (_sessionId != currentSession) return;
                    var preview = _enumerator.CaptureWindowPreview(entry.Handle, captureWidth);
                    if (preview == null || _sessionId != currentSession) return;

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_sessionId != currentSession) return;
                        var targetCard = _realCards.FirstOrDefault(c => c.WindowItem?.Handle == entry.Handle);
                        targetCard?.SetPreview(preview, isLiveStream: false);
                    });
                });
        });

        return true;
    }

    private void ApplyOverlayTheme()
    {
        BackdropTint.Fill = _isDarkTheme ? DarkTint : LightTint;
        HintBorder.Visibility = _config.ShowHintBar ? Visibility.Visible : Visibility.Collapsed;
        HintBorder.Background = _isDarkTheme ? DarkHintBg : LightHintBg;
        HintBorder.BorderBrush = _isDarkTheme ? DarkHintBorder : LightHintBorder;
        HintText.Foreground = _isDarkTheme ? DarkHintFg : LightHintFg;
        HintText.Text = _config.ShowHoverCloseButton
            ? "滚轮 / Tab 滚动切换  ·  松开 Alt 或点击卡片确认  ·  悬停点 × 关闭窗口  ·  Esc 取消"
            : "滚轮 / Tab 滚动切换  ·  松开 Alt 或点击卡片确认  ·  Esc 取消";
    }

    private void BuildCardSlots(List<WindowItem> windows)
    {
        CardsCanvas.Children.Clear();
        _allSlots.Clear();
        _realCards.Clear();

        bool usePlaceholders = _config.ShowPlaceholderFrames && !(_config.WrapAroundScroll && windows.Count >= 5);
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
                windows[i], i, _cardWidth, _cardHeight, _isDarkTheme, _config.TitleBarMode, _config.ShowHoverCloseButton);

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

        if (_realCards.Count == 0)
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

        if (!_config.WrapAroundScroll)
        {
            _targetPosition = Math.Clamp(_targetPosition, 0, _realCards.Count - 1);
            _currentPosition = Math.Clamp(_currentPosition, 0, _realCards.Count - 1);
        }

        UpdateCardLayouts();
        SyncLiveStreams();
    }

    public void StepSelection(int delta)
    {
        if (!_isOpen || _realCards.Count <= 1) return;

        if (_config.WrapAroundScroll)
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

        SyncLiveStreams();
    }

    public void OnMouseWheel(int wheelDelta)
    {
        if (!_isOpen || _realCards.Count <= 1) return;

        int effectiveDelta = _config.InvertWheelDirection ? -wheelDelta : wheelDelta;
        _wheelAccumulator += effectiveDelta;
        const double stepThreshold = 100.0;
        bool stepped = false;

        while (Math.Abs(_wheelAccumulator) >= stepThreshold)
        {
            int direction = _wheelAccumulator < 0 ? 1 : -1;
            _wheelAccumulator -= Math.Sign(_wheelAccumulator) * 120.0;

            double next = Math.Round(_targetPosition) + direction;
            _targetPosition = _config.WrapAroundScroll
                ? next
                : Math.Clamp(next, 0, _realCards.Count - 1);
            stepped = true;
        }

        if (stepped)
        {
            SyncLiveStreams();
        }
    }

    public void ConfirmSelection()
    {
        if (!_isOpen) return;

        int count = _realCards.Count;
        int selectedIndex = -1;
        if (count > 0)
        {
            int rounded = (int)Math.Round(_targetPosition);
            selectedIndex = _config.WrapAroundScroll
                ? ((rounded % count) + count) % count
                : Math.Clamp(rounded, 0, count - 1);
        }

        ConfirmAndActivate(selectedIndex);
    }

    public void CancelSession()
    {
        if (!_isOpen) return;
        CloseOverlayInternal();
    }

    private void ConfirmAndActivate(int index)
    {
        IntPtr targetHandle = (index >= 0 && index < _realCards.Count && _realCards[index].WindowItem != null)
            ? _realCards[index].WindowItem!.Handle
            : IntPtr.Zero;

        CloseOverlayInternal();

        if (targetHandle != IntPtr.Zero)
        {
            WindowEnumerator.ActivateWindow(targetHandle);
        }
    }

    private void CloseOverlayInternal()
    {
        _isOpen = false;
        _sessionId++;
        CompositionTarget.Rendering -= OnCompositionRendering;
        StopAllLiveStreams(cacheSnapshots: true);
        SetDwmAccent(Win32.AccentState.ACCENT_DISABLED, 0);
        Hide();
        CardsCanvas.Children.Clear();
        _allSlots.Clear();
        _realCards.Clear();
        _idleMemoryTrimTimer.Stop();
        _idleMemoryTrimTimer.Start();
        SessionClosed?.Invoke();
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

        // Release D3D11/DXGI device while idle, compact LOH, and trim OS working set.
        _wgcManager.ReleaseIdleDevice();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Win32.SetProcessWorkingSetSize(Win32.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
    }

    public void DisposeResources()
    {
        StopAllLiveStreams(cacheSnapshots: false);
        _wgcManager.Dispose();
    }

    private void SyncLiveStreams()
    {
        if (!_isOpen || _realCards.Count == 0 ||
            _config.PreviewMode == WindowPreviewMode.StaticHdSnapshot ||
            !_wgcManager.IsAvailable)
        {
            StopAllLiveStreams(cacheSnapshots: true);
            return;
        }

        var desiredHandles = new HashSet<IntPtr>();
        int count = _realCards.Count;
        int roundedTarget = (int)Math.Round(_targetPosition);
        int focusedIdx = _config.WrapAroundScroll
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
            bool seamlessWrap = _config.WrapAroundScroll && count >= 3;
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
        int frameIntervalMs = _config.PreviewMode == WindowPreviewMode.LiveFocusedOnly ? 16 : 33;
        foreach (var h in desiredHandles)
        {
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
                });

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

        // Save compact JPEG directly from the current WriteableBitmap without cloning a 10MB WIC bitmap!
        if (cacheSnapshot && entry.Stream.CurrentBitmap != null)
        {
            _enumerator.UpdateCachedPreview(hwnd, entry.Stream.CurrentBitmap);
        }

        // Only freeze a UI clone onto the card if the overlay is still open (scrolling between cards).
        BitmapSource? cardFrozen = (_isOpen && cacheSnapshot) ? entry.Stream.CaptureFrozenSnapshot() : null;
        entry.Stream.Dispose();

        if (cardFrozen != null)
        {
            entry.Card.FreezeCurrentLiveFrame(cardFrozen);
        }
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

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_isOpen || _allSlots.Count == 0) return;

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastRenderTick) / (double)Stopwatch.Frequency;
        _lastRenderTick = now;
        dt = Math.Clamp(dt, 0.001, 0.05);

        double diff = _targetPosition - _currentPosition;
        if (Math.Abs(diff) < 0.0005)
        {
            if (_currentPosition == _targetPosition) return;
            _currentPosition = _targetPosition;
        }
        else
        {
            double alpha = 1.0 - Math.Exp(-_config.SmoothLambda * dt);
            _currentPosition += diff * alpha;
        }

        UpdateCardLayouts();
    }

    private void UpdateCardLayouts()
    {
        if (_allSlots.Count == 0) return;

        double screenW = Width;
        double screenH = Height;
        double centerX = screenW * 0.5;
        double centerY = screenH * 0.5;

        bool isHorizontalArc = _config.Side == ArcSide.Top || _config.Side == ArcSide.Bottom;
        bool isLeftSide = _config.Side == ArcSide.Left;
        bool isTopSide = _config.Side == ArcSide.Top;

        double angleStepRad = _config.AngleStepDegrees * Math.PI / 180.0;
        double twoSigmaSq = 2.0 * _config.PopoutSigma * _config.PopoutSigma;

        // Vertical arc (Right / Left) geometry
        double vRadius = screenH * _config.ArcRadiusHeightRatio;
        double vAnchorCenterX = isLeftSide
            ? screenW * (1.0 - _config.ArcAnchorXRatio) - _cardWidth * 0.30
            : screenW * _config.ArcAnchorXRatio + _cardWidth * 0.30;
        double vCircleCenterX = isLeftSide
            ? vAnchorCenterX - vRadius
            : vAnchorCenterX + vRadius;
        double hPopoutDistance = screenW * _config.PopoutDistanceWidthRatio;

        // Horizontal flat elliptical arc (Top / Bottom) geometry
        double hRadiusX = screenW * _config.ArcRadiusHeightRatio * 1.15;
        double hRadiusY = hRadiusX * 0.34; // Flatter, wider arc tailored for widescreen monitors
        double edgeOffsetRatio = Math.Clamp(1.0 - _config.ArcAnchorXRatio, 0.14, 0.45);
        double hAnchorCenterY = isTopSide
            ? screenH * (edgeOffsetRatio * 0.68) + _cardHeight * 0.25
            : screenH * (1.0 - edgeOffsetRatio * 0.68) - _cardHeight * 0.25;
        double hCircleCenterY = isTopSide
            ? hAnchorCenterY - hRadiusY
            : hAnchorCenterY + hRadiusY;
        double vPopoutDistance = screenH * _config.PopoutDistanceWidthRatio * 1.25;

        bool seamlessWrap = _config.WrapAroundScroll && _realCards.Count >= 3;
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

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelSession();
    }
}
