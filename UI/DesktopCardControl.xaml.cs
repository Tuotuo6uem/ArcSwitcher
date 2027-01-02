using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ArcSwitcher.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using Image = System.Windows.Controls.Image;
using Panel = System.Windows.Controls.Panel;
using UserControl = System.Windows.Controls.UserControl;

namespace ArcSwitcher.UI;

public partial class DesktopCardControl : UserControl
{
    private static readonly Brush LightCardBg = FreezeBrush(Color.FromArgb(245, 255, 255, 255));
    private static readonly Brush LightTitleFg = FreezeBrush(Color.FromArgb(255, 31, 36, 45));
    private static readonly Brush LightNormalBorder = FreezeBrush(Color.FromArgb(215, 255, 255, 255));
    private static readonly Brush LightCurrentBorder = FreezeBrush(Color.FromArgb(230, 37, 99, 235));
    private static readonly Brush LightHoverBorder = FreezeBrush(Color.FromArgb(255, 37, 99, 235));
    private static readonly Brush LightCurrentBadgeBg = FreezeBrush(Color.FromArgb(28, 37, 99, 235));
    private static readonly Brush LightCurrentBadgeFg = FreezeBrush(Color.FromArgb(255, 37, 99, 235));
    private static readonly Brush LightCountBadgeBg = FreezeBrush(Color.FromArgb(16, 15, 23, 42));
    private static readonly Brush LightCountBadgeFg = FreezeBrush(Color.FromArgb(210, 71, 85, 105));
    private static readonly Brush LightPlaceholderBg = FreezeBrush(Color.FromArgb(95, 255, 255, 255));
    private static readonly Brush LightPlaceholderBorder = FreezeBrush(Color.FromArgb(175, 255, 255, 255));
    private static readonly Brush LightIconsPillBg = FreezeBrush(Color.FromArgb(218, 255, 255, 255));
    private static readonly Brush LightNewDesktopBg = FreezeBrush(Color.FromArgb(228, 255, 255, 255));
    private static readonly Brush LightCloseFg = FreezeBrush(Color.FromArgb(255, 90, 98, 112));

    private static readonly Brush DarkCardBg = FreezeBrush(Color.FromArgb(238, 28, 32, 40));
    private static readonly Brush DarkTitleFg = FreezeBrush(Color.FromArgb(255, 240, 244, 250));
    private static readonly Brush DarkNormalBorder = FreezeBrush(Color.FromArgb(72, 255, 255, 255));
    private static readonly Brush DarkCurrentBorder = FreezeBrush(Color.FromArgb(235, 96, 165, 250));
    private static readonly Brush DarkHoverBorder = FreezeBrush(Color.FromArgb(255, 147, 197, 253));
    private static readonly Brush DarkCurrentBadgeBg = FreezeBrush(Color.FromArgb(46, 96, 165, 250));
    private static readonly Brush DarkCurrentBadgeFg = FreezeBrush(Color.FromArgb(255, 147, 197, 253));
    private static readonly Brush DarkCountBadgeBg = FreezeBrush(Color.FromArgb(26, 255, 255, 255));
    private static readonly Brush DarkCountBadgeFg = FreezeBrush(Color.FromArgb(190, 203, 213, 225));
    private static readonly Brush DarkPlaceholderBg = FreezeBrush(Color.FromArgb(72, 28, 34, 46));
    private static readonly Brush DarkPlaceholderBorder = FreezeBrush(Color.FromArgb(110, 255, 255, 255));
    private static readonly Brush DarkIconsPillBg = FreezeBrush(Color.FromArgb(210, 22, 26, 36));
    private static readonly Brush DarkNewDesktopBg = FreezeBrush(Color.FromArgb(212, 28, 32, 42));
    private static readonly Brush DarkPreviewBg = FreezeBrush(Color.FromArgb(255, 21, 24, 32));
    private static readonly Brush DarkCloseFg = FreezeBrush(Color.FromArgb(215, 235, 240, 248));

    private static Brush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event Action? DeleteRequested;

    public VirtualDesktopInfo? DesktopInfo { get; }
    public int SlotIndex { get; set; }
    public bool IsPlaceholder { get; }
    public Rect LayoutBounds { get; private set; }

    private readonly bool _isDark;
    private readonly bool _lowPowerGpuMode;
    private readonly bool _canDelete;
    private readonly double _placeholderOpacity;
    private bool _isHovered;
    private bool _isCenteredSelected;
    private int _lastZIndex = int.MinValue;

    public DesktopCardControl(
        VirtualDesktopInfo info,
        int slotIndex,
        double width,
        double height,
        bool isDark,
        bool lowPowerGpuMode = false,
        double dpiScale = 1.0,
        bool canDelete = false)
    {
        InitializeComponent();

        DesktopInfo = info;
        SlotIndex = slotIndex;
        IsPlaceholder = false;
        _isDark = isDark;
        _lowPowerGpuMode = lowPowerGpuMode;
        _canDelete = canDelete && !info.IsNewDesktopAction;
        _placeholderOpacity = 1.0;

        Width = width;
        Height = height;

        if (_lowPowerGpuMode)
        {
            ShadowLayer.Visibility = Visibility.Collapsed;
            RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.LowQuality);
        }

        // Pre-bake static desktop card into a native-DPI GPU texture so Dual-Wheel adds near-zero per-frame GPU cost.
        OuterBorder.CacheMode = new BitmapCache
        {
            RenderAtScale = Math.Clamp(dpiScale, 1.0, 2.0),
            EnableClearType = true,
            SnapsToDevicePixels = false
        };

        if (info.IsNewDesktopAction)
        {
            SetupNewDesktopCard();
        }
        else
        {
            SetupDesktopCard(info);
        }

        UpdateBorderVisual();
    }

    private DesktopCardControl(int slotIndex, double width, double height, bool isDark, double placeholderOpacity)
    {
        InitializeComponent();

        DesktopInfo = null;
        SlotIndex = slotIndex;
        IsPlaceholder = true;
        _isDark = isDark;
        _placeholderOpacity = placeholderOpacity;

        Width = width;
        Height = height;

        Cursor = Cursors.Arrow;
        IsHitTestVisible = false;

        ContentGrid.Visibility = Visibility.Collapsed;
        ShadowLayer.Visibility = Visibility.Collapsed;
        OuterBorder.Background = isDark ? DarkPlaceholderBg : LightPlaceholderBg;
        OuterBorder.BorderBrush = isDark ? DarkPlaceholderBorder : LightPlaceholderBorder;
        OuterBorder.BorderThickness = new Thickness(1.1);
        OuterBorder.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false };
    }

    public static DesktopCardControl CreatePlaceholder(
        int slotIndex, double width, double height, bool isDark, double placeholderOpacity)
    {
        return new DesktopCardControl(slotIndex, width, height, isDark, placeholderOpacity);
    }

    private void SetupDesktopCard(VirtualDesktopInfo info)
    {
        DesktopContentGrid.Visibility = Visibility.Visible;
        NewDesktopPanel.Visibility = Visibility.Collapsed;

        OuterBorder.Background = _isDark ? DarkCardBg : LightCardBg;
        NameText.Foreground = _isDark ? DarkTitleFg : LightTitleFg;
        CloseButton.Foreground = _isDark ? DarkCloseFg : LightCloseFg;
        NameText.Text = info.Name;
        FallbackNumberText.Text = $"{info.Index + 1}";

        if (info.IsCurrent)
        {
            BadgeBorder.Background = _isDark ? DarkCurrentBadgeBg : LightCurrentBadgeBg;
            BadgeText.Foreground = _isDark ? DarkCurrentBadgeFg : LightCurrentBadgeFg;
            BadgeText.Text = "当前";
        }
        else
        {
            BadgeBorder.Background = _isDark ? DarkCountBadgeBg : LightCountBadgeBg;
            BadgeText.Foreground = _isDark ? DarkCountBadgeFg : LightCountBadgeFg;
            BadgeText.Text = info.WindowCount > 0 ? $"{info.WindowCount} 窗口" : "空桌面";
        }

        if (_isDark)
        {
            PreviewContainer.Background = DarkPreviewBg;
            FallbackBg.Background = new LinearGradientBrush(
                Color.FromRgb(30, 37, 50),
                Color.FromRgb(20, 25, 36),
                new System.Windows.Point(0, 0),
                new System.Windows.Point(1, 1));
            FallbackNumberText.Foreground = FreezeBrush(Color.FromArgb(140, 203, 213, 225));
        }

        if (info.PreviewImage != null)
        {
            PreviewImage.Source = info.PreviewImage;
            PreviewImage.Visibility = Visibility.Visible;
            FallbackBg.Visibility = Visibility.Collapsed;
        }

        // If this desktop doesn't have a full screenshot snapshot yet (wallpaper fallback),
        // display its open app icons in a subtle frosted pill so the user can tell what's inside at a glance.
        bool hasFullSnapshot = VirtualDesktopHelper.HasDesktopSnapshot(info.Id);
        if (!hasFullSnapshot && info.WindowIcons.Count > 0)
        {
            IconsPill.Background = _isDark ? DarkIconsPillBg : LightIconsPillBg;
            IconsPanel.Children.Clear();
            foreach (var icon in info.WindowIcons)
            {
                var img = new Image
                {
                    Source = icon,
                    Width = 14,
                    Height = 14,
                    Margin = new Thickness(2, 0, 2, 0)
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                IconsPanel.Children.Add(img);
            }
            IconsPill.Visibility = Visibility.Visible;
        }
    }

    private void SetupNewDesktopCard()
    {
        DesktopContentGrid.Visibility = Visibility.Collapsed;
        NewDesktopPanel.Visibility = Visibility.Visible;

        OuterBorder.Background = _isDark ? DarkNewDesktopBg : LightNewDesktopBg;
        PlusCircle.Background = _isDark ? DarkCurrentBadgeBg : LightCurrentBadgeBg;
        PlusPath.Stroke = _isDark ? DarkCurrentBadgeFg : LightCurrentBadgeFg;
        NewDesktopLabel.Foreground = _isDark ? DarkTitleFg : LightTitleFg;
    }

    private void Card_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsPlaceholder) return;
        _isHovered = true;
        UpdateBorderVisual();
        UpdateCloseButtonVisibility();
    }

    private void Card_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsPlaceholder) return;
        _isHovered = false;
        UpdateBorderVisual();
        UpdateCloseButtonVisibility();
    }

    private void UpdateCloseButtonVisibility()
    {
        if (!_canDelete)
        {
            CloseButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (_isHovered)
        {
            BadgeBorder.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
        }
        else
        {
            CloseButton.Visibility = Visibility.Collapsed;
            BadgeBorder.Visibility = Visibility.Visible;
        }
    }

    private void CloseButton_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        DeleteRequested?.Invoke();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void PreviewContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = PreviewContainer.ActualWidth;
        double h = PreviewContainer.ActualHeight;
        if (w <= 4 || h <= 4) return;
        PreviewContainer.Clip = BuildRoundedRectGeometry(w, h, 5.0, 9.0);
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

    private void UpdateBorderVisual()
    {
        if (IsPlaceholder) return;

        bool isCurrent = DesktopInfo?.IsCurrent == true;
        if (_isHovered || _isCenteredSelected)
        {
            OuterBorder.BorderBrush = _isDark ? DarkHoverBorder : LightHoverBorder;
            OuterBorder.BorderThickness = new Thickness(2.0);
        }
        else if (isCurrent)
        {
            OuterBorder.BorderBrush = _isDark ? DarkCurrentBorder : LightCurrentBorder;
            OuterBorder.BorderThickness = new Thickness(1.7);
        }
        else
        {
            OuterBorder.BorderBrush = _isDark ? DarkNormalBorder : LightNormalBorder;
            OuterBorder.BorderThickness = new Thickness(1.1);
        }
    }

    public void UpdateVisualState(double x, double y, double scale, double opacity, bool isCenteredSelected, int zIndex)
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

        double cx = x + Width * 0.5;
        double cy = y + Height * 0.5;
        double visW = Width * scale;
        double visH = Height * scale;
        LayoutBounds = new Rect(cx - visW * 0.5, cy - visH * 0.5, visW, visH);

        if (!IsPlaceholder && _isCenteredSelected != isCenteredSelected)
        {
            _isCenteredSelected = isCenteredSelected;
            UpdateBorderVisual();
        }
    }
}
