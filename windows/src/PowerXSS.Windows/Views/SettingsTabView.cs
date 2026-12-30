using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;

namespace PowerXSS.Windows.Views;

public sealed class SettingsTabView : UserControl
{
    private readonly ChargeCoordinator _coordinator;
    private readonly CheckBox _loginCheck = new() { Content = "登录 Windows 时自动启动 PowerXSS", FontSize = 12 };
    private readonly CheckBox _releaseCheck = new() { Content = "退出应用时自动解除硬件限充锁定", FontSize = 12 };
    private readonly Border _driverDot = new() { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly TextBlock _driverTitle = new() { FontSize = 11, Opacity = 0.78 };
    private readonly TextBlock _regLine1 = new() { FontFamily = FontFamily.Parse("Consolas, Cascadia Mono, monospace"), FontSize = 10.5, Opacity = 0.72 };
    private readonly TextBlock _regLine2 = new() { FontFamily = FontFamily.Parse("Consolas, Cascadia Mono, monospace"), FontSize = 10.5, Opacity = 0.72 };
    private readonly TextBlock _noteText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.68 };
    private bool _suppress;

    public SettingsTabView(ChargeCoordinator coordinator)
    {
        _coordinator = coordinator;
        _loginCheck.IsCheckedChanged += (_, _) => { if (!_suppress) _coordinator.SetLaunchAtLogin(_loginCheck.IsChecked == true); };
        _releaseCheck.IsCheckedChanged += (_, _) => { if (!_suppress) _coordinator.UpdateConfig(c => c.ReleaseOnQuit = _releaseCheck.IsChecked == true); };

        var quitBtn = new Button { Content = "退出 PowerXSS", FontSize = 11, Padding = new Thickness(10, 4) };
        quitBtn.Click += (_, _) => { if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) d.Shutdown(); };

        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _loginCheck, _releaseCheck,
                new Border { Height = 0.5, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                new DockPanel { Children = { DockRight(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { _driverDot, _driverTitle } }), new TextBlock { Text = "底层驱动通道诊断", FontSize = 12, FontWeight = FontWeight.SemiBold } } },
                _regLine1, _regLine2, _noteText,
                new DockPanel { Children = { DockRight(quitBtn), new TextBlock() } }
            }
        };
    }

    public void Refresh()
    {
        _suppress = true;
        try
        {
            _loginCheck.IsChecked = _coordinator.Config.LaunchAtLogin;
            _releaseCheck.IsChecked = _coordinator.Config.ReleaseOnQuit;
            var c = _coordinator.Capabilities;
            _driverDot.Background = c.Kind switch
            {
                SmcDriverKind.GlassAppleSmcV4 or SmcDriverKind.LenovoEnergyDrv or SmcDriverKind.ThinkPadIbmPmDrv or SmcDriverKind.AsusAtkAcpi or SmcDriverKind.DellDcimBios or SmcDriverKind.AcerBatteryControl or SmcDriverKind.FrameworkCrosEc => new SolidColorBrush(Color.FromRgb(34, 197, 94)),
                SmcDriverKind.GlassAppleSmcV3 => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                SmcDriverKind.Win32BatteryOnly or SmcDriverKind.WindowsPcSensors => new SolidColorBrush(Color.FromRgb(59, 130, 246)),
                _ => new SolidColorBrush(Color.FromRgb(148, 163, 184))
            };
            _driverTitle.Text = c.SummaryLabel;
            static string Mark(bool ok) => ok ? "ok" : "--";
            if (c.PlatformKind == WindowsPlatformKind.AppleSiliconSmc)
            {
                _regLine1.Text = $"CHTE:{Mark(c.HasChTe)}  CHIE:{Mark(c.HasChIe)}  ACLC:{Mark(c.HasAcLc)}  CHWA:{Mark(c.HasChWa)}  CHLS:{Mark(c.HasChLs)}";
                _regLine2.Text = $"PSTR:{Mark(c.HasPstr)}  PDTR:{Mark(c.HasPdtr)}  PHPC:{Mark(c.HasPhpc)}  PDBR:{Mark(c.HasPdbr)}  KEYS:{c.KeyCount}";
            }
            else
            {
                _regLine1.Text = $"LEN:{Mark(c.HasLenovoEnergyDrv)}  TP:{Mark(c.HasThinkPadIbmPmDrv)}  ASUS:{Mark(c.HasAsusAtkAcpi)}  DELL:{Mark(c.HasDellDcimBios)}  ACER:{Mark(c.HasAcerBatteryControl)}  FW:{Mark(c.HasFrameworkCrosEc)}";
                _regLine2.Text = $"EMI:{Mark(c.HasEmiRapl)}  NVML:{Mark(c.HasNvmlGpu)}  ADL:{Mark(c.HasAmdAdlGpu)}  HWiNFO:{Mark(c.HasHWiNfo)}  LHM:{Mark(c.HasLhmWmi)}";
            }
            _noteText.Text = c.StatusNote;
        }
        finally { _suppress = false; }
    }

    private static T DockRight<T>(T c) where T : Control { DockPanel.SetDock(c, Dock.Right); return c; }
}
