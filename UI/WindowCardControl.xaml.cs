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
    private static readonly Brush LightHeaderBg = FreezeBrush(Color.FromArgb(255, 255, 255, 255));
    private static readonly Brush LightHeaderDivider = FreezeBrush(Color.FromArgb(20, 0, 0, 0));
    private static readonly Brush LightTitleFg = FreezeBrush(Color.FromArgb(255, 31, 36, 45));
    private static readonly Brush LightPreviewBg = FreezeBrush(Color.FromArgb(255, 245, 247, 250));
    private static readonly Brush LightSubFg = FreezeBrush(Color.FromArgb(255, 107, 114, 128));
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

    public WindowItem? WindowItem { get; }
    public int SlotIndex { get; set; }
    public bool IsPlaceholder { get; }

    private readonly bool _isDark;
    private readonly TitleBarVisibilityMode _titleBarMode;
    private readonly double _placeholderOpacity;
    private bool? _isFocusedVisual;

    public WindowCardControl(
        WindowItem item,
        int slotIndex,
        double width,
        double height,
        bool isDark,
        TitleBarVisibilityMode titleBarMode)
    {
        InitializeComponent();

        WindowItem = item;
        SlotIndex = slotIndex;
        IsPlaceholder = false;
        _isDark = isDark;
        _titleBarMode = titleBarMode;
        _placeholderOpacity = 1.0;

        Width = width;
        Height = height;

        ApplyRealTheme();
        ApplyHeaderVisibility(isFocused: false);

        TitleText.Text = item.Title;
        IconImage.Source = item.Icon;
        PlaceholderIcon.Source = item.Icon;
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
        _placeholderOpacity = placeholderOpacity;

        Width = width;
        Height = height;

        Cursor = Cursors.Arrow;
        IsHitTestVisible = false;

        ContentGrid.Visibility = Visibility.Collapsed;
        OuterBorder.Background = isDark ? DarkPlaceholderBg : LightPlaceholderBg;
        OuterBorder.BorderBrush = isDark ? DarkPlaceholderBorder : LightPlaceholderBorder;
        OuterBorder.BorderThickness = new Thickness(1.2);
        CardShadow.BlurRadius = 16;
        CardShadow.Opacity = isDark ? 0.30 : 0.18;
    }

    public static WindowCardControl CreatePlaceholder(
        int slotIndex, double width, double height, bool isDark, double placeholderOpacity)
    {
        return new WindowCardControl(slotIndex, width, height, isDark, placeholderOpacity);
    }

    private void ApplyRealTheme()
    {
        OuterBorder.Background = _isDark ? DarkCardBg : LightCardBg;
        HeaderBorder.Background = _isDark ? DarkHeaderBg : LightHeaderBg;
        HeaderBorder.BorderBrush = _isDark ? DarkHeaderDivider : LightHeaderDivider;
        TitleText.Foreground = _isDark ? DarkTitleFg : LightTitleFg;
        PreviewContainer.Background = _isDark ? DarkPreviewBg : LightPreviewBg;
        PlaceholderLabel.Foreground = _isDark ? DarkSubFg : LightSubFg;
    }

    private void ApplyHeaderVisibility(bool isFocused)
    {
        bool showHeader = _titleBarMode switch
        {
            TitleBarVisibilityMode.Always => true,
            TitleBarVisibilityMode.FocusedOnly => isFocused,
            TitleBarVisibilityMode.Hidden => false,
            _ => true
        };

        if (showHeader)
        {
            HeaderRow.Height = new GridLength(34);
            HeaderBorder.Visibility = Visibility.Visible;
            PreviewContainer.CornerRadius = new CornerRadius(0, 0, 12, 12);
        }
        else
        {
            HeaderRow.Height = new GridLength(0);
            HeaderBorder.Visibility = Visibility.Collapsed;
            PreviewContainer.CornerRadius = new CornerRadius(12);
        }
    }

    public void SetPreview(ImageSource? preview)
    {
        if (IsPlaceholder || preview == null) return;
        PreviewImage.Source = preview;
        PreviewImage.Visibility = Visibility.Visible;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
    }

    public void UpdateVisualState(double x, double y, double scale, double opacity, double focusFactor, int zIndex)
    {
        CardTranslate.X = x;
        CardTranslate.Y = y;
        CardScale.ScaleX = scale;
        CardScale.ScaleY = scale;
        Opacity = IsPlaceholder ? opacity * _placeholderOpacity : opacity;
        Panel.SetZIndex(this, zIndex);

        if (IsPlaceholder) return;

        bool shouldFocus = focusFactor > 0.55;
        if (_isFocusedVisual != shouldFocus)
        {
            _isFocusedVisual = shouldFocus;
            ApplyHeaderVisibility(shouldFocus);

            if (shouldFocus)
            {
                OuterBorder.BorderBrush = _isDark ? DarkFocusedBorder : LightFocusedBorder;
                OuterBorder.BorderThickness = new Thickness(2.4);
                CardShadow.BlurRadius = 34;
                CardShadow.Opacity = _isDark ? 0.58 : 0.36;
            }
            else
            {
                OuterBorder.BorderBrush = _isDark ? DarkNormalBorder : LightNormalBorder;
                OuterBorder.BorderThickness = new Thickness(1.2);
                CardShadow.BlurRadius = 18;
                CardShadow.Opacity = _isDark ? 0.36 : 0.22;
            }
        }
    }
}
