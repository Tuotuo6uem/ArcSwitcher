using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ArcSwitcher.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using Panel = System.Windows.Controls.Panel;
using UserControl = System.Windows.Controls.UserControl;

namespace ArcSwitcher.UI;

public partial class WindowCardControl : UserControl
{
    // Light theme brushes
    private static readonly Brush LightCardBg = FreezeBrush(Color.FromArgb(250, 255, 255, 255));
    private static readonly Brush LightHeaderBg = FreezeBrush(Color.FromArgb(245, 255, 255, 255));
    private static readonly Brush LightHeaderDivider = FreezeBrush(Color.FromArgb(22, 0, 0, 0));
    private static readonly Brush LightTitleFg = FreezeBrush(Color.FromArgb(255, 31, 36, 45));
    private static readonly Brush LightPreviewBg = FreezeBrush(Color.FromArgb(255, 245, 247, 250));
    private static readonly Brush LightSubFg = FreezeBrush(Color.FromArgb(255, 107, 114, 128));
    private static readonly Brush LightCloseFg = FreezeBrush(Color.FromArgb(255, 90, 98, 112));
    private static readonly Brush LightFocusedBorder = FreezeBrush(Color.FromArgb(255, 255, 255, 255));
    private static readonly Brush LightNormalBorder = FreezeBrush(Color.FromArgb(210, 255, 255, 255));
    private static readonly Brush LightPlaceholderBg = FreezeBrush(Color.FromArgb(95, 255, 255, 255));
    private static readonly Brush LightPlaceholderBorder = FreezeBrush(Color.FromArgb(175, 255, 255, 255));

    // Dark theme brushes
    private static readonly Brush DarkCardBg = FreezeBrush(Color.FromArgb(242, 28, 32, 40));
    private static readonly Brush DarkHeaderBg = FreezeBrush(Color.FromArgb(245, 26, 30, 38));
    private static readonly Brush DarkHeaderDivider = FreezeBrush(Color.FromArgb(26, 255, 255, 255));
    private static readonly Brush DarkTitleFg = FreezeBrush(Color.FromArgb(255, 240, 244, 250));
    private static readonly Brush DarkPreviewBg = FreezeBrush(Color.FromArgb(255, 21, 24, 32));
    private static readonly Brush DarkSubFg = FreezeBrush(Color.FromArgb(160, 255, 255, 255));
    private static readonly Brush DarkCloseFg = FreezeBrush(Color.FromArgb(215, 235, 240, 248));
    private static readonly Brush DarkFocusedBorder = FreezeBrush(Color.FromArgb(235, 255, 255, 255));
    private static readonly Brush DarkNormalBorder = FreezeBrush(Color.FromArgb(72, 255, 255, 255));
    private static readonly Brush DarkPlaceholderBg = FreezeBrush(Color.FromArgb(72, 28, 34, 46));
    private static readonly Brush DarkPlaceholderBorder = FreezeBrush(Color.FromArgb(110, 255, 255, 255));

    private static Brush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event Action? CloseRequested;

    public WindowItem? WindowItem { get; }
    public int SlotIndex { get; set; }
    public bool IsPlaceholder { get; }
    public bool HasLiveFrame { get; private set; }

    private readonly bool _isDark;
    private readonly TitleBarVisibilityMode _titleBarMode;
    private readonly bool _showHoverCloseButton;
    private readonly bool _lowPowerGpuMode;
    private readonly double _dpiScale;
    private readonly double _placeholderOpacity;
    private bool _isHeaderVisible = true;
    private bool _isCardHovered;
    private bool? _isFocusedVisual;
    private int _lastZIndex = int.MinValue;

    public WindowCardControl(
        WindowItem item,
        int slotIndex,
        double width,
        double height,
        bool isDark,
        TitleBarVisibilityMode titleBarMode,
        bool showHoverCloseButton,
        bool lowPowerGpuMode = false,
        double dpiScale = 1.0)
    {
        InitializeComponent();

        WindowItem = item;
        SlotIndex = slotIndex;
        IsPlaceholder = false;
        _isDark = isDark;
        _titleBarMode = titleBarMode;
        _showHoverCloseButton = showHoverCloseButton;
        _lowPowerGpuMode = lowPowerGpuMode;
        _dpiScale = Math.Clamp(dpiScale, 1.0, 2.0);
        _placeholderOpacity = 1.0;

        Width = width;
        Height = height;

        if (_lowPowerGpuMode)
        {
            ShadowLayer.Visibility = Visibility.Collapsed;
            RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.LowQuality);
        }

        // Pre-bake static rounded clip, image, and ClearType header into a native-DPI GPU texture
        // so animating 15+ cards on 4K 120Hz/240Hz is a pure GPU quad blit (<0.2ms/frame) with zero blur.
        EnableStaticCardCache();

        ApplyRealTheme();
        ConfigureStaticLayoutForTitleBarMode();

        TitleText.Text = item.Title;
        OverlayTitleText.Text = item.Title;
        SetIcon(item.Icon);
        PlaceholderLabel.Text = item.IsMinimized ? "窗口已最小化" : "正在加载预览...";

        if (item.Preview != null)
        {
            SetPreview(item.Preview);
        }
    }

    private WindowCardControl(int slotIndex, double width, double height, bool isDark, double placeholderOpacity)
    {
        InitializeComponent();

        WindowItem = null;
        SlotIndex = slotIndex;
        IsPlaceholder = true;
        _isDark = isDark;
        _titleBarMode = TitleBarVisibilityMode.Hidden;
        _showHoverCloseButton = false;
        _dpiScale = 1.0;
        _placeholderOpacity = placeholderOpacity;

        Width = width;
        Height = height;

        Cursor = Cursors.Arrow;
        IsHitTestVisible = false;

        ContentGrid.Visibility = Visibility.Collapsed;
        ShadowLayer.Visibility = Visibility.Collapsed;
        OuterBorder.Background = isDark ? DarkPlaceholderBg : LightPlaceholderBg;
        OuterBorder.BorderBrush = isDark ? DarkPlaceholderBorder : LightPlaceholderBorder;
        OuterBorder.BorderThickness = new Thickness(1.2);
        OuterBorder.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false };
    }

    private void EnableStaticCardCache()
    {
        if (OuterBorder.CacheMode == null)
        {
            OuterBorder.CacheMode = new BitmapCache
            {
                RenderAtScale = _dpiScale,
                EnableClearType = true,
                SnapsToDevicePixels = false
            };
        }
    }

    public static WindowCardControl CreatePlaceholder(
        int slotIndex, double width, double height, bool isDark, double placeholderOpacity)
    {
        return new WindowCardControl(slotIndex, width, height, isDark, placeholderOpacity);
    }

    private void ApplyRealTheme()
    {
        OuterBorder.Background = _isDark ? DarkCardBg : LightCardBg;
        OuterBorder.BorderBrush = _isDark ? DarkNormalBorder : LightNormalBorder;
        OuterBorder.BorderThickness = new Thickness(1.2);
        FocusOutline.BorderBrush = _isDark ? DarkFocusedBorder : LightFocusedBorder;

        TitleText.Foreground = _isDark ? DarkTitleFg : LightTitleFg;
        HeaderCloseButton.Foreground = _isDark ? DarkCloseFg : LightCloseFg;

        OverlayHeaderBorder.Background = _isDark ? DarkHeaderBg : LightHeaderBg;
        OverlayHeaderBorder.BorderBrush = _isDark ? DarkHeaderDivider : LightHeaderDivider;
        OverlayTitleText.Foreground = _isDark ? DarkTitleFg : LightTitleFg;
        OverlayHeaderCloseButton.Foreground = _isDark ? DarkCloseFg : LightCloseFg;

        PreviewContainer.Background = _isDark ? DarkPreviewBg : LightPreviewBg;
        PlaceholderLabel.Foreground = _isDark ? DarkSubFg : LightSubFg;
    }

    /// <summary>
    /// Configures HeaderRow, PreviewContainer margins, and Clip ONCE at construction time.
    /// In FocusedOnly mode, OuterBorder stays permanently fixed (no header row resize) and
    /// OverlayHeaderBorder floats above it, so scrolling focus NEVER causes WPF Measure/Arrange
    /// or BitmapCache invalidation!
    /// </summary>
    private void ConfigureStaticLayoutForTitleBarMode()
    {
        bool useStaticHeaderRow = _titleBarMode == TitleBarVisibilityMode.Always;
        _isHeaderVisible = useStaticHeaderRow;

        if (useStaticHeaderRow)
        {
            HeaderRow.Height = new GridLength(34);
            HeaderBorder.Visibility = Visibility.Visible;
            PreviewContainer.Margin = new Thickness(6, 0, 6, 6);
            PreviewContainer.CornerRadius = new CornerRadius(8, 8, 12, 12);
            OverlayHeaderBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            HeaderRow.Height = new GridLength(0);
            HeaderBorder.Visibility = Visibility.Collapsed;
            PreviewContainer.Margin = new Thickness(6);
            PreviewContainer.CornerRadius = new CornerRadius(12);

            if (_titleBarMode == TitleBarVisibilityMode.FocusedOnly)
            {
                OverlayHeaderBorder.Visibility = Visibility.Visible;
                OverlayHeaderBorder.Opacity = 0.0;
                OverlayHeaderBorder.IsHitTestVisible = false;
            }
            else
            {
                OverlayHeaderBorder.Visibility = Visibility.Collapsed;
            }
        }

        UpdatePreviewClip();
        UpdateCloseButtonVisibility();
    }

    private void UpdateCloseButtonVisibility()
    {
        if (IsPlaceholder || !_showHoverCloseButton || !_isCardHovered)
        {
            HeaderCloseButton.Visibility = Visibility.Collapsed;
            OverlayHeaderCloseButton.Visibility = Visibility.Collapsed;
            CornerCloseButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (_titleBarMode == TitleBarVisibilityMode.Always)
        {
            HeaderCloseButton.Visibility = Visibility.Visible;
            OverlayHeaderCloseButton.Visibility = Visibility.Collapsed;
            CornerCloseButton.Visibility = Visibility.Collapsed;
        }
        else if (_titleBarMode == TitleBarVisibilityMode.FocusedOnly && _isFocusedVisual == true)
        {
            HeaderCloseButton.Visibility = Visibility.Collapsed;
            OverlayHeaderCloseButton.Visibility = Visibility.Visible;
            CornerCloseButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            HeaderCloseButton.Visibility = Visibility.Collapsed;
            OverlayHeaderCloseButton.Visibility = Visibility.Collapsed;
            CornerCloseButton.Visibility = Visibility.Visible;
        }
    }

    public void SetIcon(ImageSource? icon)
    {
        if (IsPlaceholder || icon == null) return;
        IconImage.Source = icon;
        OverlayIconImage.Source = icon;
        PlaceholderIcon.Source = icon;
    }

    private void Card_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsPlaceholder) return;
        _isCardHovered = true;
        UpdateCloseButtonVisibility();
    }

    private void Card_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsPlaceholder) return;
        _isCardHovered = false;
        UpdateCloseButtonVisibility();
    }

    private void CloseButton_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Prevent card click-to-switch from firing when clicking the close button.
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void PreviewContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdatePreviewClip();
    }

    private void UpdatePreviewClip()
    {
        double w = PreviewContainer.ActualWidth;
        double h = PreviewContainer.ActualHeight;
        if (w <= 4 || h <= 4) return;

        double topR = _isHeaderVisible ? 8.0 : 12.0;
        double bottomR = 12.0;
        PreviewContainer.Clip = BuildRoundedRectGeometry(w, h, topR, bottomR);
    }

    private static Geometry BuildRoundedRectGeometry(double w, double h, double topR, double bottomR)
    {
        topR = Math.Min(topR, Math.Min(w, h) * 0.5);
        bottomR = Math.Min(bottomR, Math.Min(w, h) * 0.5);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new System.Windows.Point(topR, 0), isFilled: true, isClosed: true);
            ctx.LineTo(new System.Windows.Point(w - topR, 0), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new System.Windows.Point(w, topR), new System.Windows.Size(topR, topR), 0, false, SweepDirection.Clockwise, false, false);
            ctx.LineTo(new System.Windows.Point(w, h - bottomR), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new System.Windows.Point(w - bottomR, h), new System.Windows.Size(bottomR, bottomR), 0, false, SweepDirection.Clockwise, false, false);
            ctx.LineTo(new System.Windows.Point(bottomR, h), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new System.Windows.Point(0, h - bottomR), new System.Windows.Size(bottomR, bottomR), 0, false, SweepDirection.Clockwise, false, false);
            ctx.LineTo(new System.Windows.Point(0, topR), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new System.Windows.Point(topR, 0), new System.Windows.Size(topR, topR), 0, false, SweepDirection.Clockwise, false, false);
        }
        geo.Freeze();
        return geo;
    }

    public void SetPreview(ImageSource? preview, bool isLiveStream = false)
    {
        if (IsPlaceholder || preview == null) return;
        if (!isLiveStream && HasLiveFrame) return;

        if (isLiveStream)
        {
            if (!HasLiveFrame)
            {
                HasLiveFrame = true;
                // Disable BitmapCache while live video frames arrive so WPF doesn't re-bake the cache every frame,
                // and use fast hardware Linear filtering instead of slow multi-tap Fant resampling.
                OuterBorder.CacheMode = null;
                RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.Linear);
            }
        }

        if (!ReferenceEquals(PreviewImage.Source, preview))
        {
            PreviewImage.Source = preview;
        }
        PreviewImage.Visibility = Visibility.Visible;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
    }

    public void FreezeCurrentLiveFrame(ImageSource? frozenSnapshot)
    {
        HasLiveFrame = false;
        if (!_lowPowerGpuMode)
        {
            RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.HighQuality);
        }
        if (frozenSnapshot != null)
        {
            PreviewImage.Source = frozenSnapshot;
            PreviewImage.Visibility = Visibility.Visible;
            PlaceholderPanel.Visibility = Visibility.Collapsed;
        }
        EnableStaticCardCache();
    }

    public void UpdateVisualState(double x, double y, double scale, double opacity, double focusFactor, int zIndex)
    {
        CardTranslate.X = x;
        CardTranslate.Y = y;
        CardScale.ScaleX = scale;
        CardScale.ScaleY = scale;
        Opacity = IsPlaceholder ? opacity * _placeholderOpacity : opacity;
        if (_lastZIndex != zIndex)
        {
            _lastZIndex = zIndex;
            Panel.SetZIndex(this, zIndex);
        }

        if (IsPlaceholder) return;

        bool shouldFocus = focusFactor > 0.55;
        if (_isFocusedVisual != shouldFocus)
        {
            _isFocusedVisual = shouldFocus;

            // Zero-reflow focus transition: ONLY toggle pure GPU Opacity on sibling overlays
            // so OuterBorder never re-layouts and its BitmapCache never invalidates!
            FocusOutline.Opacity = shouldFocus ? 1.0 : 0.0;

            if (_titleBarMode == TitleBarVisibilityMode.FocusedOnly)
            {
                OverlayHeaderBorder.Opacity = shouldFocus ? 1.0 : 0.0;
                OverlayHeaderBorder.IsHitTestVisible = shouldFocus;
            }

            if (!_lowPowerGpuMode)
            {
                ShadowLayer.Opacity = shouldFocus
                    ? (_isDark ? 1.0 : 0.95)
                    : (_isDark ? 0.72 : 0.62);
            }

            if (_isCardHovered)
            {
                UpdateCloseButtonVisibility();
            }
        }
    }
}
