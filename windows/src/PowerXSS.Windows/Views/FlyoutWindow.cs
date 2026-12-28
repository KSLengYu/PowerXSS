using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;
using PowerXSS.Windows.Controls;

namespace PowerXSS.Windows.Views;

public sealed class FlyoutWindow : Window
{
    private readonly ChargeCoordinator _coordinator;
    private readonly TextBlock _pctText = new() { FontSize = 22, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _subPctText = new() { FontSize = 11, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 2) };
    private readonly TextBlock _tempText = new() { FontSize = 11.5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 2) };
    private readonly Border _statusDot = new() { Width = 6.5, Height = 6.5, CornerRadius = new CornerRadius(4), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontSize = 11.5 };
    private readonly TextBlock _remainText = new() { FontSize = 11 };
    private readonly Button _topUpBtn;
    private readonly Button _dischargeBtn;
    private readonly Border _bannerBox;
    private readonly TextBlock _bannerText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly SankeyCanvasControl _sankey = new();
    private readonly TextBlock _inspectorText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Border _inspectorBox;
    private readonly Button[] _tabButtons = new Button[4];
    private int _activeTab;
    private double _lastAnchoredHeight;
    private readonly ControlTabView _controlTab;
    private readonly AutomationTabView _automationTab;
    private readonly HealthProcessTabView _healthTab;
    private readonly SettingsTabView _settingsTab;
    private readonly ContentControl _tabHost = new();

    public FlyoutWindow(ChargeCoordinator coordinator)
    {
        _coordinator = coordinator;
        Width = 404;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None };
        Title = "PowerXSS";

        _controlTab = new ControlTabView(coordinator);
        _automationTab = new AutomationTabView(coordinator);
        _healthTab = new HealthProcessTabView(coordinator);
        _settingsTab = new SettingsTabView(coordinator);

        _topUpBtn = MakeQuickButton("⚡ 充满", (_, _) => _coordinator.ToggleTopUp());
        _dischargeBtn = MakeQuickButton("↓ 放电", (_, _) => _coordinator.ToggleForceDischarge());

        var closeBannerBtn = new Button
        {
            Content = "×", FontSize = 13, Padding = new Thickness(4, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        closeBannerBtn.Click += (_, _) => _coordinator.ClearBanner();

        _bannerBox = new Border
        {
            IsVisible = false, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6),
            Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)),
            Child = new DockPanel { Children = { SetDock(closeBannerBtn, Dock.Right), _bannerText } }
        };

        _inspectorBox = new Border
        {
            IsVisible = false, Padding = new Thickness(0, 6, 0, 0),
            BorderThickness = new Thickness(0, 0.5, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
            Child = _inspectorText
        };
        _sankey.SelectionChanged += _ => UpdateInspector();

        var tabLabels = new[] { "控制", "自动化", "健康与进程", "设置" };
        var tabGrid = new Grid();
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            tabGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var btn = new Button
            {
                Content = tabLabels[i], HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                FontSize = 11.5, Padding = new Thickness(6, 5), CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0), Background = Brushes.Transparent
            };
            btn.Click += (_, _) => SwitchTab(idx);
            Grid.SetColumn(btn, i);
            _tabButtons[i] = btn;
            tabGrid.Children.Add(btn);
        }

        var tabShell = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)),
            Child = tabGrid
        };

        var header = new DockPanel
        {
            Children =
            {
                SetDock(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { _topUpBtn, _dischargeBtn } }, Dock.Right),
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _pctText, _subPctText, _tempText } },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { _statusDot, _statusText, _remainText } }
                    }
                }
            }
        };

        var sankeyStage = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10),
            Background = new SolidColorBrush(Color.FromArgb(14, 128, 128, 128)),
            Child = new StackPanel { Spacing = 6, Children = { _sankey, _inspectorBox } }
        };

        var isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        Content = new Border
        {
            CornerRadius = new CornerRadius(14), Padding = new Thickness(12),
            BorderThickness = new Thickness(0.75),
            BorderBrush = new SolidColorBrush(isDark ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(38, 0, 0, 0)),
            Background = new SolidColorBrush(isDark ? Color.FromArgb(236, 26, 28, 32) : Color.FromArgb(242, 246, 248, 250)),
            Child = new StackPanel { Spacing = 9, Children = { header, _bannerBox, sankeyStage, tabShell, _tabHost } }
        };

        SwitchTab(0);
        LayoutUpdated += (_, _) =>
        {
            if (IsVisible && Bounds.Height > 60 && Math.Abs(Bounds.Height - _lastAnchoredHeight) > 0.5)
                PositionAboveTaskbar();
        };
        Deactivated += (_, _) => HideFlyout();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { HideFlyout(); e.Handled = true; } };
    }

    public void ShowNearTray()
    {
        RefreshFromCoordinator();
        Show();
        PositionAboveTaskbar();
        Activate();
        _coordinator.SetFlyoutOpen(true);
    }

    public void HideFlyout()
    {
        if (!IsVisible) return;
        Hide();
        _coordinator.SetFlyoutOpen(false);
    }

    private void PositionAboveTaskbar()
    {
        var screen = Screens.Primary;
        if (screen is null) return;
        var wa = screen.WorkingArea;
        double scale = screen.Scaling;
        double logicalH = Bounds.Height > 60 ? Bounds.Height : 480;
        _lastAnchoredHeight = logicalH;
        int wPx = (int)Math.Round(Width * scale);
        int hPx = (int)Math.Round(logicalH * scale);
        int margin = (int)Math.Round(10 * scale);
        Position = new PixelPoint(Math.Max(wa.X + margin, wa.Right - wPx - margin), Math.Max(wa.Y + margin, wa.Bottom - hPx - margin));
    }

    private void SwitchTab(int index)
    {
        _activeTab = index;
        _coordinator.SetProcessTabVisible(index == 2);
        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var primaryBrush = new SolidColorBrush(isDark ? Color.FromRgb(236, 240, 245) : Color.FromRgb(24, 28, 34));
        var secondaryBrush = new SolidColorBrush(isDark ? Color.FromRgb(176, 186, 198) : Color.FromRgb(82, 92, 106));
        for (int i = 0; i < 4; i++)
        {
            bool active = i == index;
            _tabButtons[i].FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
            _tabButtons[i].Foreground = active ? primaryBrush : secondaryBrush;
            _tabButtons[i].Background = active ? new SolidColorBrush(isDark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0)) : Brushes.Transparent;
        }
        _tabHost.Content = index switch { 0 => _controlTab, 1 => _automationTab, 2 => _healthTab, _ => _settingsTab };
        RefreshFromCoordinator();
    }

    public void RefreshFromCoordinator()
    {
        var s = _coordinator.Snapshot;
        var cfg = _coordinator.Config;
        int pct = s.EffectivePercent(cfg.UseHardwarePercent);

        _pctText.Text = $"{pct}%";
        _subPctText.Text = cfg.UseHardwarePercent ? $"系统 {s.UiPercent}%" : (Math.Abs(s.UiPercent - s.HardwarePercent) >= 1.0 && s.HardwarePercent > 0 ? $"硬件 {s.HardwarePercent:F1}%" : "");
        _subPctText.Opacity = 0.65;
        _tempText.Text = s.BatteryTempC > 1 ? $"· {s.BatteryTempC:F1}°C" : "";
        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        _tempText.Foreground = s.BatteryTempC >= cfg.HeatPauseTempC
            ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
            : new SolidColorBrush(isDark ? Color.FromArgb(195, 204, 212, 222) : Color.FromArgb(185, 72, 80, 92));

        _statusText.Text = _coordinator.ActiveAction.ShortLabel;
        _statusText.Opacity = 0.72;
        _statusDot.Background = _coordinator.ActiveAction.Kind switch
        {
            ActivePowerKind.HoldingAtLimit => new SolidColorBrush(Color.FromRgb(34, 197, 94)),
            ActivePowerKind.AutoDischargingToLimit or ActivePowerKind.ManualForceDischarge or ActivePowerKind.Calibrating => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
            ActivePowerKind.HeatPaused => new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            ActivePowerKind.ChargingToLimit or ActivePowerKind.ManualTopUpToFull => new SolidColorBrush(Color.FromRgb(59, 130, 246)),
            _ => new SolidColorBrush(Color.FromRgb(148, 163, 184))
        };

        _remainText.Text = s.TimeRemainingMinutes is > 0 and int mins ? $"· {mins / 60}h {mins % 60:D2}m" : "";
        _remainText.Opacity = 0.6;

        StyleQuickButton(_topUpBtn, _coordinator.ManualTopUpActive, Color.FromRgb(34, 197, 94));
        StyleQuickButton(_dischargeBtn, _coordinator.ManualForceDischargeActive, Color.FromRgb(245, 158, 11));

        _bannerText.Text = _coordinator.StatusBannerMessage ?? "";
        _bannerBox.IsVisible = !string.IsNullOrWhiteSpace(_coordinator.StatusBannerMessage);

        _sankey.UpdateData(s, _coordinator.Sankey);
        UpdateInspector();

        switch (_activeTab)
        {
            case 0: _controlTab.Refresh(); break;
            case 1: _automationTab.Refresh(); break;
            case 2: _healthTab.Refresh(); break;
            default: _settingsTab.Refresh(); break;
        }
    }

    private void UpdateInspector()
    {
        if (_sankey.SelectedNode is null) { _inspectorBox.IsVisible = false; return; }
        var s = _coordinator.Snapshot;
        var g = _coordinator.Sankey;
        _inspectorText.Text = _sankey.SelectedNode switch
        {
            SankeyNodeID.Adapter => $"实时输入 {s.AdapterVoltageV:F2}V × {s.AdapterCurrentA:F2}A = {s.AdapterInputW:F1}W" + (s.AdapterRatedWatts > 0 ? $"  ·  额定 {s.AdapterRatedWatts}W" : ""),
            SankeyNodeID.BatterySource or SankeyNodeID.BatteryCharge => $"系统 {s.UiPercent}% · 硬件 {s.HardwarePercent:F1}% · {s.BatteryVoltageV:F2}V · {s.BatteryCurrentA:+0.00;-0.00}A" + (s.BatteryTempC > 1 ? $" · {s.BatteryTempC:F1}°C" : "") + $" (B0RM {(s.B0RmLittleEndian ? "LE" : "BE")})",
            SankeyNodeID.Chip => $"芯片/热管 (PHPC)：{g.ChipW:F2} W" + (s.SocDieTempC.HasValue ? $" · SoC {s.SocDieTempC:F1}°C" : "") + (s.CpuTempC.HasValue ? $" · CPU {s.CpuTempC:F1}°C" : "") + (s.GpuTempC.HasValue ? $" · GPU {s.GpuTempC:F1}°C" : ""),
            SankeyNodeID.Display => $"内建屏幕与背光轨 (PDBR)：{s.DisplayW:F2} W",
            _ => $"整机负载 {s.SystemLoadW:F1}W · 主板其余 {g.OtherSystemW:F1}W" + (s.SkinTempC.HasValue ? $" · 机身 {s.SkinTempC:F1}°C" : "")
        };
        _inspectorBox.IsVisible = true;
    }

    private static Button MakeQuickButton(string text, EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClick)
    {
        var btn = new Button { Content = text, FontSize = 11.5, FontWeight = FontWeight.Medium, Padding = new Thickness(8, 5), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(0) };
        btn.Click += onClick;
        return btn;
    }

    private static void StyleQuickButton(Button btn, bool active, Color tint)
    {
        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        btn.Background = active
            ? new SolidColorBrush(Color.FromArgb(46, tint.R, tint.G, tint.B))
            : new SolidColorBrush(Color.FromArgb((byte)(isDark ? 30 : 20), 128, 128, 128));
        btn.BorderThickness = new Thickness(0.5);
        btn.BorderBrush = active
            ? new SolidColorBrush(Color.FromArgb(90, tint.R, tint.G, tint.B))
            : new SolidColorBrush(Color.FromArgb((byte)(isDark ? 42 : 28), 128, 128, 128));
        btn.Foreground = active
            ? new SolidColorBrush(tint)
            : new SolidColorBrush(isDark ? Color.FromRgb(236, 240, 245) : Color.FromRgb(24, 28, 34));
    }

    private static T SetDock<T>(T control, Dock dock) where T : Control { DockPanel.SetDock(control, dock); return control; }
}
