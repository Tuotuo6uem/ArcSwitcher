using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using ArcSwitcher.Core;
using Clipboard = System.Windows.Clipboard;

namespace ArcSwitcher.UI;

public partial class SettingsWindow : Window
{
    private readonly ArcLayoutConfig _config;
    private readonly Action _onConfigChanged;
    private readonly Action _onPreviewRequested;
    private bool _isLoading = true;

    public SettingsWindow(ArcLayoutConfig config, Action onConfigChanged, Action onPreviewRequested)
    {
        InitializeComponent();
        _config = config;
        _onConfigChanged = onConfigChanged;
        _onPreviewRequested = onPreviewRequested;

        LoadFromConfig();
    }

    public void LoadFromConfig()
    {
        _isLoading = true;
        try
        {
            SelectComboByTag(WheelModeCombo, _config.EnableDualWheel.ToString());
            SelectComboByTag(SideCombo, _config.Side.ToString());
            AnchorSlider.Value = _config.ArcAnchorXRatio;
            RadiusSlider.Value = _config.ArcRadiusHeightRatio;
            AngleSlider.Value = _config.AngleStepDegrees;
            PopoutSlider.Value = _config.PopoutDistanceWidthRatio;
            CardSizeSlider.Value = _config.CardSizeScale;
            FocusScaleSlider.Value = _config.FocusScale;

            SelectComboByTag(ThemeCombo, _config.Theme.ToString());
            SelectComboByTag(PreviewModeCombo, _config.PreviewMode.ToString());
            SelectComboByTag(TitleBarCombo, _config.TitleBarMode.ToString());
            BlurEnableCheck.IsChecked = _config.EnableBackgroundBlur;
            BlurSlider.Value = Math.Clamp(_config.FastBlurRadius, 1, 22);
            BlurSlider.IsEnabled = _config.EnableBackgroundBlur;
            PlaceholderCheck.IsChecked = _config.ShowPlaceholderFrames;
            PlaceholderOpacitySlider.Value = _config.PlaceholderOpacity;
            PlaceholderOpacitySlider.IsEnabled = _config.ShowPlaceholderFrames;
            HintBarCheck.IsChecked = _config.ShowHintBar;
            FpsCounterCheck.IsChecked = _config.ShowFpsCounter;

            SmoothSlider.Value = _config.SmoothLambda;
            InvertWheelCheck.IsChecked = _config.InvertWheelDirection;
            WrapScrollCheck.IsChecked = _config.WrapAroundScroll;
            HoverCloseCheck.IsChecked = _config.ShowHoverCloseButton;
            GameModeCheck.IsChecked = _config.AutoGamePerformanceMode;

            UpdateValueLabels();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void OnControlChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || AnchorValue == null) return;

        if (WheelModeCombo.SelectedItem is ComboBoxItem wheelModeItem &&
            bool.TryParse(wheelModeItem.Tag?.ToString(), out bool enableDual))
        {
            _config.EnableDualWheel = enableDual;
        }

        if (SideCombo.SelectedItem is ComboBoxItem sideItem &&
            Enum.TryParse<ArcSide>(sideItem.Tag?.ToString(), out var side))
        {
            _config.Side = side;
        }

        _config.ArcAnchorXRatio = Math.Round(AnchorSlider.Value, 3);
        _config.ArcRadiusHeightRatio = Math.Round(RadiusSlider.Value, 2);
        _config.AngleStepDegrees = Math.Round(AngleSlider.Value, 1);
        _config.PopoutDistanceWidthRatio = Math.Round(PopoutSlider.Value, 3);
        _config.CardSizeScale = Math.Round(CardSizeSlider.Value, 2);
        _config.FocusScale = Math.Round(FocusScaleSlider.Value, 2);

        if (ThemeCombo.SelectedItem is ComboBoxItem themeItem &&
            Enum.TryParse<SwitcherThemeMode>(themeItem.Tag?.ToString(), out var theme))
        {
            _config.Theme = theme;
        }

        if (PreviewModeCombo.SelectedItem is ComboBoxItem previewItem &&
            Enum.TryParse<WindowPreviewMode>(previewItem.Tag?.ToString(), out var previewMode))
        {
            _config.PreviewMode = previewMode;
        }

        if (TitleBarCombo.SelectedItem is ComboBoxItem titleItem &&
            Enum.TryParse<TitleBarVisibilityMode>(titleItem.Tag?.ToString(), out var titleMode))
        {
            _config.TitleBarMode = titleMode;
        }

        _config.EnableBackgroundBlur = BlurEnableCheck.IsChecked == true;
        _config.FastBlurRadius = (int)Math.Round(BlurSlider.Value);
        BlurSlider.IsEnabled = _config.EnableBackgroundBlur;
        _config.ShowPlaceholderFrames = PlaceholderCheck.IsChecked == true;
        _config.PlaceholderOpacity = Math.Round(PlaceholderOpacitySlider.Value, 2);
        PlaceholderOpacitySlider.IsEnabled = _config.ShowPlaceholderFrames;
        _config.ShowHintBar = HintBarCheck.IsChecked == true;
        _config.ShowFpsCounter = FpsCounterCheck.IsChecked == true;

        _config.SmoothLambda = Math.Round(SmoothSlider.Value, 0);
        _config.InvertWheelDirection = InvertWheelCheck.IsChecked == true;
        _config.WrapAroundScroll = WrapScrollCheck.IsChecked == true;
        _config.ShowHoverCloseButton = HoverCloseCheck.IsChecked == true;
        _config.AutoGamePerformanceMode = GameModeCheck.IsChecked == true;

        UpdateValueLabels();
        ConfigManager.Save(_config);
        _onConfigChanged();
    }

    private void UpdateValueLabels()
    {
        AnchorValue.Text = $"{_config.ArcAnchorXRatio:0.000}";
        RadiusValue.Text = $"{_config.ArcRadiusHeightRatio:0.00}x";
        AngleValue.Text = $"{_config.AngleStepDegrees:0.0}°";
        PopoutValue.Text = $"{_config.PopoutDistanceWidthRatio * 100:0.0}%";
        CardSizeValue.Text = $"{_config.CardSizeScale:0.00}x";
        FocusScaleValue.Text = $"{_config.FocusScale:0.00}x";
        BlurValue.Text = !_config.EnableBackgroundBlur ? "已关闭" : $"{_config.FastBlurRadius}";
        PlaceholderOpacityValue.Text = $"{_config.PlaceholderOpacity * 100:0}%";
        SmoothValue.Text = $"{_config.SmoothLambda:0}";
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        _config.ResetToDefaults();
        LoadFromConfig();
        ConfigManager.Save(_config);
        _onConfigChanged();
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        _onPreviewRequested();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void GitHubLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch errors.
        }
        e.Handled = true;
    }

    private async void EmailLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("tuotuo6uem@gmail.com");
            EmailLinkRun.Text = "tuotuo6uem@gmail.com (已复制)";
            await Task.Delay(1500);
            EmailLinkRun.Text = "tuotuo6uem@gmail.com";
        }
        catch
        {
            // Ignore clipboard errors.
        }
    }
}
