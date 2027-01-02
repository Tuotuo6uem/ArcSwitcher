using System.Text.Json.Serialization;

namespace ArcSwitcher.Core;

public enum SwitcherThemeMode
{
    Light,
    Dark,
    System
}

public enum ArcSide
{
    Right,
    Left,
    Top,
    Bottom
}

public enum TitleBarVisibilityMode
{
    Always,
    FocusedOnly,
    Hidden
}

public enum WindowPreviewMode
{
    LiveFocusedOnly,
    LiveAllVisible,
    StaticHdSnapshot
}

/// <summary>
/// 集中管理所有可自定义的弧形布局、视觉外观与交互手感配置。
/// </summary>
public sealed class ArcLayoutConfig
{
    // --- 快捷/通用 ---
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SwitcherThemeMode Theme { get; set; } = SwitcherThemeMode.Light;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ArcSide Side { get; set; } = ArcSide.Right;

    /// <summary>是否启用双轮盘模式（大转盘切换当前桌面窗口 + 同心小转盘切换虚拟桌面）。</summary>
    public bool EnableDualWheel { get; set; } = true;

    // --- 圆弧与卡片布局 ---
    /// <summary>右侧圆弧基准水平位置（0.618 为黄金比例，左侧模式会自动镜像）。</summary>
    public double ArcAnchorXRatio { get; set; } = 0.618;

    /// <summary>虚拟大圆半径（相对于屏幕高度的比例）。越小越弯。</summary>
    public double ArcRadiusHeightRatio { get; set; } = 0.54;

    /// <summary>相邻两张卡片沿圆弧的角度间隔（度）。</summary>
    public double AngleStepDegrees { get; set; } = 13.5;

    /// <summary>焦点卡片向左（或右侧模式向右）推出的距离（相对于屏幕宽度比例）。</summary>
    public double PopoutDistanceWidthRatio { get; set; } = 0.165;

    /// <summary>整体卡片尺寸倍率（基于 320x212）。</summary>
    public double CardSizeScale { get; set; } = 1.28;

    public double BaseCardWidth { get; set; } = 320.0;
    public double BaseCardHeight { get; set; } = 212.0;

    /// <summary>焦点推出卡片的放大倍率。</summary>
    public double FocusScale { get; set; } = 1.12;

    public double NeighborBaseScale { get; set; } = 0.94;
    public double MinEdgeScale { get; set; } = 0.72;
    public double PopoutSigma { get; set; } = 0.48;

    // --- 视觉细节 ---
    /// <summary>是否启用实时背景模糊（关闭后背景完全透明清晰且不暂停）。</summary>
    public bool EnableBackgroundBlur { get; set; } = true;

    /// <summary>背景模糊浓度/风格强度（1~7 柔和实时模糊，8~22 深度亚克力实时模糊，默认 5）。</summary>
    public int FastBlurRadius { get; set; } = 5;

    /// <summary>是否使用半透明空框补全圆弧。</summary>
    public bool ShowPlaceholderFrames { get; set; } = true;

    /// <summary>半透明空框的相对不透明度（0.15 ~ 1.0）。</summary>
    public double PlaceholderOpacity { get; set; } = 0.72;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TitleBarVisibilityMode TitleBarMode { get; set; } = TitleBarVisibilityMode.Always;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WindowPreviewMode PreviewMode { get; set; } = WindowPreviewMode.LiveFocusedOnly;

    /// <summary>是否显示左下角操作提示条。</summary>
    public bool ShowHintBar { get; set; } = true;

    /// <summary>是否在左下角显示实时渲染帧率（FPS），默认关闭。</summary>
    public bool ShowFpsCounter { get; set; } = false;

    // --- 滚动与交互 ---
    /// <summary>动画跟手度 / 阻尼速度（越大越干脆，越小越柔和）。</summary>
    public double SmoothLambda { get; set; } = 18.0;

    /// <summary>是否反转鼠标滚轮方向。</summary>
    public bool InvertWheelDirection { get; set; } = false;

    /// <summary>是否首尾循环滚动。</summary>
    public bool WrapAroundScroll { get; set; } = false;

    /// <summary>是否在鼠标悬停卡片时显示右上角关闭按钮（×）。</summary>
    public bool ShowHoverCloseButton { get; set; } = true;

    /// <summary>检测到全屏游戏时自动启用极速流畅模式（关闭高开销模糊与高频拷帧防卡顿）。</summary>
    public bool AutoGamePerformanceMode { get; set; } = true;

    public int MaxVisibleSideCards { get; set; } = 6;

    public void ResetToDefaults()
    {
        var def = new ArcLayoutConfig();
        Theme = def.Theme;
        Side = def.Side;
        EnableDualWheel = def.EnableDualWheel;
        ArcAnchorXRatio = def.ArcAnchorXRatio;
        ArcRadiusHeightRatio = def.ArcRadiusHeightRatio;
        AngleStepDegrees = def.AngleStepDegrees;
        PopoutDistanceWidthRatio = def.PopoutDistanceWidthRatio;
        CardSizeScale = def.CardSizeScale;
        FocusScale = def.FocusScale;
        EnableBackgroundBlur = def.EnableBackgroundBlur;
        FastBlurRadius = def.FastBlurRadius;
        ShowPlaceholderFrames = def.ShowPlaceholderFrames;
        PlaceholderOpacity = def.PlaceholderOpacity;
        TitleBarMode = def.TitleBarMode;
        PreviewMode = def.PreviewMode;
        ShowHintBar = def.ShowHintBar;
        ShowFpsCounter = def.ShowFpsCounter;
        SmoothLambda = def.SmoothLambda;
        InvertWheelDirection = def.InvertWheelDirection;
        WrapAroundScroll = def.WrapAroundScroll;
        ShowHoverCloseButton = def.ShowHoverCloseButton;
        AutoGamePerformanceMode = def.AutoGamePerformanceMode;
    }
}
