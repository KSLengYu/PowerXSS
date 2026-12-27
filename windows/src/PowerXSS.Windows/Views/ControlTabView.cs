using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;

namespace PowerXSS.Windows.Views;

public sealed class ControlTabView : UserControl
{
    private readonly ChargeCoordinator _coordinator;
    private readonly Border _driverBanner;
    private readonly TextBlock _driverBannerText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly ToggleSwitch _enableToggle = new()
    {
        Content = null, OnContent = "", OffContent = "", MinWidth = 0, Padding = new Thickness(0),
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        RenderTransform = new ScaleTransform(0.82, 0.82)
    };
    private readonly TextBlock _limitValueText = new() { FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly Slider _limitSlider = new() { Minimum = 20, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, -6, 0, -4) };
    private readonly Dictionary<int, Button> _presetButtons = new();
    private readonly CheckBox _sailingCheck = new() { Content = "航行模式 (-5% 回充)", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _autoDisCheck = new() { Content = "高于上限自动放电", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _heatCheck = new() { Content = "高温停充保护 (≥39°C)", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _preventSleepCheck = new() { Content = "达上限前防休眠", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _hwPctCheck = new() { Content = "按硬件真实电量", FontSize = 12, MinHeight = 24 };
    private readonly ComboBox _ledCombo = new() { Width = 148, Height = 28, MinHeight = 28, FontSize = 11.5, Padding = new Thickness(8, 2) };
    private readonly ComboBox _energyCombo = new() { Width = 148, Height = 28, MinHeight = 28, FontSize = 11.5, Padding = new Thickness(8, 2) };
    private readonly TextBlock _fanText = new() { FontSize = 11, Opacity = 0.72 };
    private bool _suppressEvents;

    public ControlTabView(ChargeCoordinator coordinator)
    {
        _coordinator = coordinator;
        _driverBanner = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7),
            Background = new SolidColorBrush(Color.FromArgb(30, 245, 158, 11)), Child = _driverBannerText
        };

        _enableToggle.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.Enabled = _enableToggle.IsChecked == true); };
        _limitSlider.ValueChanged += (_, e) => { if (!_suppressEvents) { int v = (int)Math.Round(e.NewValue); _limitValueText.Text = $"{v}%"; _coordinator.UpdateConfig(c => c.TargetLimit = v); } };

        var presetGrid = new Grid { ColumnSpacing = 5 };
        int[] presets = { 50, 60, 70, 80, 90, 100 };
        for (int i = 0; i < presets.Length; i++)
        {
            int val = presets[i];
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var btn = new Button
            {
                Content = $"{val}%", FontSize = 11, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Padding = new Thickness(0, 4), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0)
            };
            btn.Click += (_, _) => _coordinator.UpdateConfig(c => { c.Enabled = true; c.TargetLimit = val; });
            Grid.SetColumn(btn, i);
            presetGrid.Children.Add(btn);
            _presetButtons[val] = btn;
        }

        _sailingCheck.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.SailingEnabled = _sailingCheck.IsChecked == true); };
        _autoDisCheck.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.AutoDischargeAboveLimit = _autoDisCheck.IsChecked == true); };
        _heatCheck.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.HeatProtectionEnabled = _heatCheck.IsChecked == true); };
        _preventSleepCheck.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.PreventSleepUntilLimit = _preventSleepCheck.IsChecked == true); };
        _hwPctCheck.IsCheckedChanged += (_, _) => { if (!_suppressEvents) _coordinator.UpdateConfig(c => c.UseHardwarePercent = _hwPctCheck.IsChecked == true); };

        _ledCombo.ItemsSource = new[] { "系统默认", "跟随上限(绿/橙)", "常灭" };
        _ledCombo.SelectionChanged += (_, _) => { if (!_suppressEvents && _ledCombo.SelectedIndex >= 0) _coordinator.UpdateConfig(c => c.MagSafePolicy = (MagSafeLedPolicy)_ledCombo.SelectedIndex); };

        _energyCombo.ItemsSource = new[] { "低电量模式", "平衡自动", "最佳性能" };
        _energyCombo.SelectionChanged += (_, _) => { if (!_suppressEvents && _energyCombo.SelectedIndex >= 0) _coordinator.ApplyEnergyMode((SystemEnergyMode)_energyCombo.SelectedIndex); };

        var limitHeaderLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                _enableToggle,
                new TextBlock { Text = "启用充电上限", FontSize = 12.5, FontWeight = FontWeight.Medium, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
            }
        };

        Content = new StackPanel
        {
            Spacing = 7,
            Children =
            {
                _driverBanner,
                new DockPanel { Children = { DockRight(_limitValueText), limitHeaderLeft } },
                _limitSlider,
                presetGrid,
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new DockPanel { Children = { DockRight(_autoDisCheck), _sailingCheck } },
                _heatCheck,
                new DockPanel { Children = { DockRight(_hwPctCheck), _preventSleepCheck } },
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new DockPanel { Children = { DockRight(_ledCombo), new TextBlock { Text = "MagSafe 指示灯", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.78 } } },
                new DockPanel { Children = { DockRight(_energyCombo), new TextBlock { Text = "Windows 电源模式", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.78 } } },
                _fanText
            }
        };
    }

    public void Refresh()
    {
        _suppressEvents = true;
        try
        {
            var cfg = _coordinator.Config;
            var caps = _coordinator.Capabilities;
            bool hasWriteChannel = caps.SupportsV4WriteIoCtl || caps.SupportsFn7ChargeLimit;
            _driverBannerText.Text = $"{caps.SummaryLabel} — {caps.StatusNote}";
            _driverBanner.IsVisible = !hasWriteChannel;

            _enableToggle.IsChecked = cfg.Enabled;
            _limitSlider.Value = cfg.TargetLimit;
            _limitSlider.IsEnabled = cfg.Enabled;
            _limitValueText.Text = $"{cfg.TargetLimit}%";

            bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            var activeBg = new SolidColorBrush(Color.FromArgb(44, 59, 130, 246));
            var idleBg = new SolidColorBrush(Color.FromArgb((byte)(isDark ? 26 : 16), 128, 128, 128));
            var activeFg = new SolidColorBrush(Color.FromRgb(59, 130, 246));
            var idleFg = new SolidColorBrush(isDark ? Color.FromRgb(188, 197, 208) : Color.FromRgb(74, 84, 98));

            foreach (var (val, btn) in _presetButtons)
            {
                bool active = cfg.Enabled && cfg.TargetLimit == val;
                btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
                btn.Background = active ? activeBg : idleBg;
                btn.Foreground = active ? activeFg : idleFg;
            }

            _sailingCheck.Content = $"航行模式 (回充点 {cfg.ResumeThreshold}%)";
            _sailingCheck.IsChecked = cfg.SailingEnabled;
            _autoDisCheck.IsChecked = cfg.AutoDischargeAboveLimit;
            _heatCheck.Content = $"高温停充保护 (≥{cfg.HeatPauseTempC:F0}°C)";
            _heatCheck.IsChecked = cfg.HeatProtectionEnabled;
            _preventSleepCheck.IsChecked = cfg.PreventSleepUntilLimit;
            _hwPctCheck.IsChecked = cfg.UseHardwarePercent;
            _ledCombo.SelectedIndex = (int)cfg.MagSafePolicy;
            _energyCombo.SelectedIndex = (int)_coordinator.EnergyMode;

            var fans = _coordinator.Snapshot.Fans;
            _fanText.IsVisible = fans.Count > 0;
            if (fans.Count > 0)
                _fanText.Text = "风扇：" + string.Join("  ·  ", fans.Select(f => $"F{f.Index} {f.ActualRpm:F0} RPM"));
        }
        finally { _suppressEvents = false; }
    }

    private static T DockRight<T>(T c) where T : Control { DockPanel.SetDock(c, Dock.Right); return c; }
}
