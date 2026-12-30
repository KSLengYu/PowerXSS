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

    // Apple SMC & ASUS shared limit panel
    private readonly StackPanel _limitSection = new() { Spacing = 7 };
    private readonly ToggleSwitch _enableToggle = new()
    {
        Content = null, OnContent = "", OffContent = "", MinWidth = 0, Padding = new Thickness(0),
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        RenderTransform = new ScaleTransform(0.82, 0.82)
    };
    private readonly TextBlock _limitValueText = new() { FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly Slider _limitSlider = new() { Minimum = 20, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, -6, 0, -4) };
    private readonly Dictionary<int, Button> _presetButtons = new();
    private readonly StackPanel _appleExtraSection = new() { Spacing = 7 };
    private readonly CheckBox _sailingCheck = new() { Content = "航行模式 (-5% 回充)", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _autoDisCheck = new() { Content = "高于上限自动放电", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _heatCheck = new() { Content = "高温停充保护 (≥39°C)", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _preventSleepCheck = new() { Content = "达上限前防休眠", FontSize = 12, MinHeight = 24 };
    private readonly CheckBox _hwPctCheck = new() { Content = "按硬件真实电量", FontSize = 12, MinHeight = 24 };
    private readonly DockPanel _ledRow;
    private readonly ComboBox _ledCombo = new() { Width = 148, Height = 28, MinHeight = 28, FontSize = 11.5, Padding = new Thickness(8, 2) };

    // Lenovo EnergyDrv / GameZone WMI panel
    private readonly StackPanel _lenovoSection = new() { Spacing = 7, IsVisible = false };
    private readonly ToggleSwitch _lenovoConservationToggle = MakeCompactToggle();
    private readonly ToggleSwitch _lenovoRapidToggle = MakeCompactToggle();
    private readonly ToggleSwitch _lenovoFnLockToggle = MakeCompactToggle();
    private readonly ComboBox _lenovoUsbCombo = new() { Width = 132, Height = 28, MinHeight = 28, FontSize = 11.5, Padding = new Thickness(8, 2) };
    private readonly StackPanel _lenovoEcSection = new() { Spacing = 5, IsVisible = false };
    private readonly Dictionary<int, Button> _lenovoEcButtons = new();

    // ASUS ATKACPI performance panel
    private readonly StackPanel _asusPerfSection = new() { Spacing = 5, IsVisible = false };
    private readonly Dictionary<AsusPerformanceMode, Button> _asusPerfButtons = new();

    // Acer BatteryControl 80% health limit panel
    private readonly StackPanel _acerSection = new() { Spacing = 7, IsVisible = false };
    private readonly ToggleSwitch _acerLimitToggle = MakeCompactToggle();

    // Shared footer
    private readonly ComboBox _energyCombo = new() { Width = 148, Height = 28, MinHeight = 28, FontSize = 11.5, Padding = new Thickness(8, 2) };
    private readonly TextBlock _tempSummaryText = new() { FontSize = 11, Opacity = 0.72, IsVisible = false };
    private readonly TextBlock _fanText = new() { FontSize = 11, Opacity = 0.72, IsVisible = false };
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
        _ledRow = new DockPanel { Children = { DockRight(_ledCombo), new TextBlock { Text = "MagSafe 指示灯", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.78 } } };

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

        _appleExtraSection.Children.Add(new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) });
        _appleExtraSection.Children.Add(new DockPanel { Children = { DockRight(_autoDisCheck), _sailingCheck } });
        _appleExtraSection.Children.Add(_heatCheck);
        _appleExtraSection.Children.Add(new DockPanel { Children = { DockRight(_hwPctCheck), _preventSleepCheck } });
        _appleExtraSection.Children.Add(new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) });
        _appleExtraSection.Children.Add(_ledRow);

        _limitSection.Children.Add(new DockPanel { Children = { DockRight(_limitValueText), limitHeaderLeft } });
        _limitSection.Children.Add(_limitSlider);
        _limitSection.Children.Add(presetGrid);
        _limitSection.Children.Add(_appleExtraSection);

        // Lenovo EnergyDrv section
        _lenovoConservationToggle.IsCheckedChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _coordinator.SetLenovoBatteryMode(_lenovoConservationToggle.IsChecked == true ? LenovoBatteryMode.Conservation : LenovoBatteryMode.Normal);
        };
        _lenovoRapidToggle.IsCheckedChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _coordinator.SetLenovoBatteryMode(_lenovoRapidToggle.IsChecked == true ? LenovoBatteryMode.RapidCharge : LenovoBatteryMode.Normal);
        };
        _lenovoFnLockToggle.IsCheckedChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _coordinator.SetLenovoFnLock(_lenovoFnLockToggle.IsChecked == true);
        };
        _lenovoUsbCombo.ItemsSource = new[] { "关闭", "睡眠时供电", "始终供电" };
        _lenovoUsbCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents && _lenovoUsbCombo.SelectedIndex >= 0)
                _coordinator.SetLenovoAlwaysOnUsb((LenovoAlwaysOnUsbMode)_lenovoUsbCombo.SelectedIndex);
        };

        _lenovoSection.Children.Add(MakeToggleRow("电池养护模式 (约 75–80% 停充)", _lenovoConservationToggle));
        _lenovoSection.Children.Add(MakeToggleRow("快速充电（开启自动退出养护）", _lenovoRapidToggle));
        _lenovoSection.Children.Add(new DockPanel { Children = { DockRight(_lenovoUsbCombo), new TextBlock { Text = "关机 USB 供电", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.85 } } });
        _lenovoSection.Children.Add(MakeToggleRow("Fn 键默认锁定", _lenovoFnLockToggle));

        var ecGrid = new Grid { ColumnSpacing = 4 };
        (int Mode, string Label)[] ecModes = { (1, "安静"), (2, "均衡"), (3, "性能"), (224, "超能"), (255, "自定义") };
        for (int i = 0; i < ecModes.Length; i++)
        {
            var (modeVal, label) = ecModes[i];
            ecGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var btn = new Button
            {
                Content = label, FontSize = 11, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Padding = new Thickness(0, 5), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0)
            };
            btn.Click += (_, _) => _coordinator.SetLenovoSmartFanMode(modeVal);
            Grid.SetColumn(btn, i);
            ecGrid.Children.Add(btn);
            _lenovoEcButtons[modeVal] = btn;
        }
        _lenovoEcSection.Children.Add(new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) });
        _lenovoEcSection.Children.Add(new TextBlock { Text = "EC 性能模式 (LENOVO_GAMEZONE_DATA)", FontSize = 11.5, FontWeight = FontWeight.Medium, Opacity = 0.82 });
        _lenovoEcSection.Children.Add(ecGrid);
        _lenovoSection.Children.Add(_lenovoEcSection);

        // ASUS performance section
        var asusGrid = new Grid { ColumnSpacing = 5 };
        (AsusPerformanceMode Mode, string Label)[] asusModes = { (AsusPerformanceMode.Silent, "安静"), (AsusPerformanceMode.Balanced, "均衡"), (AsusPerformanceMode.Turbo, "增强") };
        for (int i = 0; i < asusModes.Length; i++)
        {
            var (modeVal, label) = asusModes[i];
            asusGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var btn = new Button
            {
                Content = label, FontSize = 11, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Padding = new Thickness(0, 5), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0)
            };
            btn.Click += (_, _) => _coordinator.SetAsusPerformanceMode(modeVal);
            Grid.SetColumn(btn, i);
            asusGrid.Children.Add(btn);
            _asusPerfButtons[modeVal] = btn;
        }
        _asusPerfSection.Children.Add(new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) });
        _asusPerfSection.Children.Add(new TextBlock { Text = "ASUS 性能模式 (ATKACPI)", FontSize = 11.5, FontWeight = FontWeight.Medium, Opacity = 0.82 });
        _asusPerfSection.Children.Add(asusGrid);

        _acerLimitToggle.IsCheckedChanged += (_, _) =>
        {
            if (!_suppressEvents)
                _coordinator.SetAcerChargeLimit(_acerLimitToggle.IsChecked == true);
        };
        _acerSection.Children.Add(MakeToggleRow("电池养护上限 (80% 硬件保护)", _acerLimitToggle));

        Content = new StackPanel
        {
            Spacing = 7,
            Children =
            {
                _driverBanner,
                _limitSection,
                _lenovoSection,
                _asusPerfSection,
                _acerSection,
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new DockPanel { Children = { DockRight(_energyCombo), new TextBlock { Text = "Windows 电源模式", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.78 } } },
                _tempSummaryText,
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
            var s = _coordinator.Snapshot;
            var plat = caps.PlatformKind;

            bool isApple = plat == WindowsPlatformKind.AppleSiliconSmc;
            bool isLenovo = plat == WindowsPlatformKind.LenovoOem;
            bool isThinkPad = plat == WindowsPlatformKind.ThinkPadOem;
            bool isAsus = plat == WindowsPlatformKind.AsusOem;
            bool isDell = plat == WindowsPlatformKind.DellOem;
            bool isAcer = plat == WindowsPlatformKind.AcerOem;
            bool isFramework = plat == WindowsPlatformKind.FrameworkOem;
            bool isGeneric = plat == WindowsPlatformKind.GenericWindowsPc;
            bool usesLimitSlider = isApple || isAsus || isThinkPad || isDell || isFramework;

            bool hasWriteChannel = isApple
                ? (caps.SupportsV4WriteIoCtl || caps.SupportsFn7ChargeLimit)
                : (isLenovo ? (caps.HasLenovoEnergyDrv && !caps.ReadOnlyHandle) || caps.HasLenovoSmartFan
                    : (isThinkPad ? !caps.ReadOnlyHandle : (isAsus || isDell || isAcer || isFramework)));
            _driverBannerText.Text = $"{caps.SummaryLabel} — {caps.StatusNote}";
            _driverBanner.IsVisible = !hasWriteChannel || isGeneric;

            _limitSection.IsVisible = usesLimitSlider;
            _appleExtraSection.IsVisible = isApple || isThinkPad || isDell;
            _autoDisCheck.IsVisible = isApple;
            _heatCheck.IsVisible = isApple;
            _preventSleepCheck.IsVisible = isApple;
            _hwPctCheck.IsVisible = isApple;
            _ledRow.IsVisible = isApple;
            _lenovoSection.IsVisible = isLenovo;
            _asusPerfSection.IsVisible = isAsus && s.AsusOem?.PerfModeAvailable == true;
            _acerSection.IsVisible = isAcer;

            if (usesLimitSlider)
            {
                int minLimit = isDell ? 55 : ((isAsus || isThinkPad) ? 40 : 20);
                _limitSlider.Minimum = minLimit;
                int shownLimit = Math.Clamp(cfg.TargetLimit, minLimit, 100);
                _enableToggle.IsChecked = cfg.Enabled;
                _limitSlider.Value = shownLimit;
                _limitSlider.IsEnabled = cfg.Enabled && !(isThinkPad && caps.ReadOnlyHandle);
                _limitValueText.Text = $"{shownLimit}%";

                foreach (var (val, btn) in _presetButtons)
                {
                    btn.IsVisible = val >= minLimit;
                    StyleSegmentButton(btn, cfg.Enabled && shownLimit == val);
                }

                if (isApple || isThinkPad || isDell)
                {
                    int startPreview = isDell
                        ? Math.Clamp(cfg.ResumeThreshold, 50, Math.Min(95, Math.Max(50, shownLimit - 5)))
                        : (isThinkPad ? Math.Clamp(cfg.ResumeThreshold, 35, Math.Max(35, shownLimit - 5)) : cfg.ResumeThreshold);
                    _sailingCheck.Content = isApple
                        ? $"航行模式 (回充点 {cfg.ResumeThreshold}%)"
                        : $"起充阈值 (降至 {startPreview}% 再充)";
                    _sailingCheck.IsChecked = cfg.SailingEnabled;
                }
            }

            if (isAcer && s.AcerOem is { } acer)
            {
                _acerLimitToggle.IsChecked = acer.ChargeLimitEnabled;
                _acerLimitToggle.IsEnabled = acer.ChargeLimitSupported;
            }

            if (isApple)
            {
                _sailingCheck.Content = $"航行模式 (回充点 {cfg.ResumeThreshold}%)";
                _sailingCheck.IsChecked = cfg.SailingEnabled;
                _autoDisCheck.IsChecked = cfg.AutoDischargeAboveLimit;
                _heatCheck.Content = $"高温停充保护 (≥{cfg.HeatPauseTempC:F0}°C)";
                _heatCheck.IsChecked = cfg.HeatProtectionEnabled;
                _preventSleepCheck.IsChecked = cfg.PreventSleepUntilLimit;
                _hwPctCheck.IsChecked = cfg.UseHardwarePercent;
                _ledCombo.SelectedIndex = (int)cfg.MagSafePolicy;
            }

            if (isLenovo && s.LenovoOem is { } len)
            {
                _lenovoConservationToggle.IsChecked = len.BatteryMode == LenovoBatteryMode.Conservation;
                _lenovoConservationToggle.IsEnabled = caps.HasLenovoEnergyDrv && !caps.ReadOnlyHandle;
                _lenovoRapidToggle.IsChecked = len.BatteryMode == LenovoBatteryMode.RapidCharge;
                _lenovoRapidToggle.IsEnabled = caps.HasLenovoEnergyDrv && !caps.ReadOnlyHandle;
                _lenovoUsbCombo.SelectedIndex = (int)len.AlwaysOnUsb;
                _lenovoUsbCombo.IsEnabled = caps.HasLenovoEnergyDrv && !caps.ReadOnlyHandle;
                _lenovoFnLockToggle.IsChecked = len.FnLock;
                _lenovoFnLockToggle.IsEnabled = caps.HasLenovoEnergyDrv && !caps.ReadOnlyHandle;

                _lenovoEcSection.IsVisible = len.SmartFanAvailable;
                if (len.SmartFanAvailable)
                {
                    foreach (var (modeVal, btn) in _lenovoEcButtons)
                    {
                        bool visible = modeVal is 1 or 2 or 3
                            || (modeVal == 224 && (len.SupportsExtreme || len.SmartFanRawMode == 224))
                            || (modeVal == 255 && (len.SupportsCustom || len.SmartFanRawMode == 255));
                        btn.IsVisible = visible;
                        StyleSegmentButton(btn, len.SmartFanRawMode == modeVal);
                    }
                }
            }

            if (isAsus && s.AsusOem is { PerfModeAvailable: true } asus)
            {
                foreach (var (modeVal, btn) in _asusPerfButtons)
                    StyleSegmentButton(btn, asus.PerfMode == modeVal);
            }

            _energyCombo.SelectedIndex = (int)_coordinator.EnergyMode;

            if (!isApple)
            {
                var tParts = new List<string>();
                if (s.CpuTempC.HasValue) tParts.Add($"CPU {s.CpuTempC:F0}°C");
                if (s.GpuTempC.HasValue) tParts.Add($"GPU {s.GpuTempC:F0}°C");
                _tempSummaryText.IsVisible = tParts.Count > 0;
                if (tParts.Count > 0)
                    _tempSummaryText.Text = "温度：" + string.Join("  ·  ", tParts);
            }
            else
            {
                _tempSummaryText.IsVisible = false;
            }

            var fans = s.Fans;
            _fanText.IsVisible = fans.Count > 0;
            if (fans.Count > 0)
                _fanText.Text = "风扇：" + string.Join("  ·  ", fans.Select(f => $"F{f.Index} {f.ActualRpm:F0} RPM"));
        }
        finally { _suppressEvents = false; }
    }

    private static void StyleSegmentButton(Button btn, bool active)
    {
        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        btn.Background = active
            ? new SolidColorBrush(Color.FromArgb(44, 59, 130, 246))
            : new SolidColorBrush(Color.FromArgb((byte)(isDark ? 26 : 16), 128, 128, 128));
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
            : new SolidColorBrush(isDark ? Color.FromRgb(188, 197, 208) : Color.FromRgb(74, 84, 98));
    }

    private static ToggleSwitch MakeCompactToggle() => new()
    {
        Content = null, OnContent = "", OffContent = "", MinWidth = 0, Padding = new Thickness(0),
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        RenderTransform = new ScaleTransform(0.8, 0.8)
    };

    private static DockPanel MakeToggleRow(string label, ToggleSwitch toggle) => new()
    {
        Children =
        {
            DockRight(toggle),
            new TextBlock { Text = label, FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.86 }
        }
    };

    private static T DockRight<T>(T c) where T : Control { DockPanel.SetDock(c, Dock.Right); return c; }
}
