using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;
using PowerXSS.Windows.Views;

namespace PowerXSS.Windows;

public sealed class App : Application
{
    private readonly ChargeCoordinator _coordinator = new();
    private FlyoutWindow? _flyout;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _statusItem;
    private NativeMenuItem? _topUpItem;
    private NativeMenuItem? _dischargeItem;
    private NativeMenuItem? _conservationItem;
    private readonly List<NativeMenuItem> _limitPresetItems = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) => _coordinator.Dispose();

            _flyout = new FlyoutWindow(_coordinator);
            SetupTrayIcon(desktop);

            _coordinator.StateChanged += () => Dispatcher.UIThread.Post(RefreshUI);
            _coordinator.Start();
            RefreshUI();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var menu = new NativeMenu();

        _statusItem = new NativeMenuItem("PowerXSS · 初始化中…") { IsEnabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new NativeMenuItemSeparator());

        var openItem = new NativeMenuItem("打开控制面板");
        openItem.Click += (_, _) => ToggleFlyout();
        menu.Items.Add(openItem);

        _topUpItem = new NativeMenuItem("临时充满至 100%");
        _topUpItem.Click += (_, _) => _coordinator.ToggleTopUp();
        menu.Items.Add(_topUpItem);

        _dischargeItem = new NativeMenuItem("强制使用电池放电");
        _dischargeItem.Click += (_, _) => _coordinator.ToggleForceDischarge();
        menu.Items.Add(_dischargeItem);

        _conservationItem = new NativeMenuItem("电池养护模式 (~75–80%)") { IsVisible = false };
        _conservationItem.Click += (_, _) =>
        {
            if (_coordinator.Snapshot.PlatformKind == WindowsPlatformKind.AcerOem)
            {
                var cur = _coordinator.Snapshot.AcerOem?.ChargeLimitEnabled == true;
                _coordinator.SetAcerChargeLimit(!cur);
            }
            else
            {
                var cur = _coordinator.Snapshot.LenovoOem?.BatteryMode ?? LenovoBatteryMode.Normal;
                _coordinator.SetLenovoBatteryMode(cur == LenovoBatteryMode.Conservation ? LenovoBatteryMode.Normal : LenovoBatteryMode.Conservation);
            }
        };
        menu.Items.Add(_conservationItem);

        menu.Items.Add(new NativeMenuItemSeparator());
        foreach (var pct in new[] { 60, 70, 80, 90, 100 })
        {
            var captured = pct;
            var preset = new NativeMenuItem($"充电上限设为 {pct}%");
            preset.Click += (_, _) => _coordinator.UpdateConfig(c =>
            {
                c.Enabled = true;
                c.TargetLimit = captured;
            });
            _limitPresetItems.Add(preset);
            menu.Items.Add(preset);
        }

        menu.Items.Add(new NativeMenuItemSeparator());
        var quitItem = new NativeMenuItem("退出 PowerXSS");
        quitItem.Click += (_, _) => desktop.Shutdown();
        menu.Items.Add(quitItem);

        WindowIcon? icon = null;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://PowerXSS/Assets/PowerXSS.ico"));
            icon = new WindowIcon(stream);
        }
        catch { }

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "PowerXSS · Battery & Power Monitor",
            Menu = menu
        };
        _trayIcon.Clicked += (_, _) => ToggleFlyout();

        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
    }

    private void ToggleFlyout()
    {
        if (_flyout is null) return;
        if (_flyout.IsVisible) _flyout.HideFlyout();
        else _flyout.ShowNearTray();
    }

    private void RefreshUI()
    {
        var s = _coordinator.Snapshot;
        var pct = s.EffectivePercent(_coordinator.Config.UseHardwarePercent);
        bool isApple = s.PlatformKind == WindowsPlatformKind.AppleSiliconSmc;
        bool isLenovo = s.PlatformKind == WindowsPlatformKind.LenovoOem;
        bool isAcer = s.PlatformKind == WindowsPlatformKind.AcerOem;
        bool hasNumericLimit = isApple || s.PlatformKind is WindowsPlatformKind.AsusOem
            or WindowsPlatformKind.ThinkPadOem
            or WindowsPlatformKind.DellOem
            or WindowsPlatformKind.FrameworkOem;
        var watts = isApple
            ? (s.PhysicalCableAttached ? s.AdapterInputW : Math.Max(s.SystemLoadW, Math.Abs(s.BatteryNetW)))
            : (s.BatteryNetW < -0.15 ? -s.BatteryNetW : _coordinator.Sankey.TotalBusW);
        var tip = s.BatteryTempC > 1
            ? $"PowerXSS · {pct}% · {watts:F0}W · {s.BatteryTempC:F1}°C\n{_coordinator.ActiveAction.ShortLabel}"
            : $"PowerXSS · {pct}% · {watts:F0}W\n{_coordinator.ActiveAction.ShortLabel}";

        if (_trayIcon is not null) _trayIcon.ToolTipText = tip;
        if (_statusItem is not null) _statusItem.Header = $"{pct}% · {_coordinator.ActiveAction.ShortLabel}";
        if (_topUpItem is not null)
        {
            _topUpItem.IsVisible = isApple;
            _topUpItem.Header = _coordinator.ManualTopUpActive ? "停止临时充满" : "临时充满至 100%";
        }
        if (_dischargeItem is not null)
        {
            _dischargeItem.IsVisible = isApple;
            _dischargeItem.Header = _coordinator.ManualForceDischargeActive ? "停止强制放电" : "强制使用电池放电";
        }
        if (_conservationItem is not null)
        {
            if (isAcer)
            {
                _conservationItem.IsVisible = s.AcerOem?.ChargeLimitSupported == true;
                bool acerOn = s.AcerOem?.ChargeLimitEnabled == true;
                _conservationItem.Header = acerOn ? "关闭 Acer 80% 养护限充" : "开启 Acer 80% 养护限充";
            }
            else
            {
                _conservationItem.IsVisible = isLenovo && _coordinator.Capabilities.HasLenovoEnergyDrv;
                bool consOn = s.LenovoOem?.BatteryMode == LenovoBatteryMode.Conservation;
                _conservationItem.Header = consOn ? "关闭电池养护模式" : "开启电池养护模式 (~75–80%)";
            }
        }
        foreach (var item in _limitPresetItems)
            item.IsVisible = hasNumericLimit;

        _flyout?.RefreshFromCoordinator();
    }
}
