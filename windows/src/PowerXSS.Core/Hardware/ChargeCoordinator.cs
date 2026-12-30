using PowerXSS.Core.Engine;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class ChargeCoordinator : IDisposable
{
    private readonly GlassAppleSmcBackend _glass = new();
    private readonly WindowsPcBackend _pc = new();
    private readonly WindowsSystemControl _sys = new();
    private readonly HealthHistoryStore _store;
    private readonly object _sync = new();
    private readonly object _sampleLock = new();
    private volatile bool _disposed;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private bool _holdingLatch;
    private bool _heatPaused;
    private bool _manualTopUp;
    private bool _manualForceDischarge;
    private bool _flyoutOpen;
    private bool _processTabVisible;

    private CalibrationStage _calStage = CalibrationStage.None;
    private DateTimeOffset _calStageEnteredAt = DateTimeOffset.UtcNow;
    private readonly HashSet<string> _firedScheduleKeys = new();
    private DateTimeOffset _lastHistoryWrite = DateTimeOffset.MinValue;
    private DateTimeOffset _lastProcessPoll = DateTimeOffset.MinValue;

    private bool? _lastChargeInhibit;
    private bool? _lastAdapterInhibit;
    private byte? _lastLed;
    private int? _lastFn7Limit;
    private int? _lastAsusLimit;
    private string? _lastOemLimitKey;
    private bool _v4CheckedUnavailable;

    public ChargePolicyConfig Config { get; private set; }
    public PowerSnapshot Snapshot { get; private set; } = new();
    public SankeyGraphModel Sankey { get; private set; } = SankeyGraphBuilder.Build(new PowerSnapshot());
    public ActivePowerAction ActiveAction { get; private set; } = new(ActivePowerKind.MonitoringOnly, "正在连接硬件…");
    public DriverCapabilities Capabilities { get; private set; } = new();
    public List<BatteryHealthRecord> HealthHistory { get; private set; }
    public List<ProcessEnergyItem> TopProcesses { get; private set; } = new();
    public SystemEnergyMode EnergyMode { get; private set; } = SystemEnergyMode.Automatic;
    public string? StatusBannerMessage { get; set; }

    public bool ManualTopUpActive => _manualTopUp;
    public bool ManualForceDischargeActive => _manualForceDischarge;
    public CalibrationStage CurrentCalibrationStage => _calStage;

    public event Action? StateChanged;

    public ChargeCoordinator(HealthHistoryStore? store = null)
    {
        _store = store ?? new HealthHistoryStore();
        Config = _store.LoadConfig();
        Config.LaunchAtLogin = _sys.GetLaunchAtLogin();
        HealthHistory = _store.LoadRecentRecords(60);
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public void SetFlyoutOpen(bool open)
    {
        _flyoutOpen = open;
        if (open) _ = Task.Run(SampleOnce);
    }

    public void SetProcessTabVisible(bool visible)
    {
        _processTabVisible = visible;
        if (visible) _lastProcessPoll = DateTimeOffset.MinValue;
    }

    public void UpdateConfig(Action<ChargePolicyConfig> mutate)
    {
        lock (_sync)
        {
            mutate(Config);
            _store.SaveConfig(Config);
            _lastChargeInhibit = null;
            _lastAdapterInhibit = null;
            _lastLed = null;
            _lastFn7Limit = null;
            _lastAsusLimit = null;
            _lastOemLimitKey = null;
        }
        _ = Task.Run(SampleOnce);
    }

    public void ToggleTopUp()
    {
        lock (_sync)
        {
            _manualTopUp = !_manualTopUp;
            if (_manualTopUp) _manualForceDischarge = false;
            _lastChargeInhibit = null;
            _lastFn7Limit = null;
        }
        _ = Task.Run(SampleOnce);
    }

    public void ToggleForceDischarge()
    {
        lock (_sync)
        {
            _manualForceDischarge = !_manualForceDischarge;
            if (_manualForceDischarge) _manualTopUp = false;
            _lastAdapterInhibit = null;
            _lastChargeInhibit = null;
        }
        _ = Task.Run(SampleOnce);
    }

    public void StartCalibration()
    {
        lock (_sync)
        {
            _manualTopUp = false;
            _manualForceDischarge = false;
            _calStage = CalibrationStage.ChargeToFull;
            _calStageEnteredAt = DateTimeOffset.UtcNow;
            StatusBannerMessage = "已启动 5 阶段自动校准，请保持插电。";
        }
        _ = Task.Run(SampleOnce);
    }

    public void SkipCalibrationStep()
    {
        lock (_sync)
        {
            _calStage = _calStage switch
            {
                CalibrationStage.ChargeToFull => CalibrationStage.HoldFull,
                CalibrationStage.HoldFull => CalibrationStage.DischargeToLow,
                CalibrationStage.DischargeToLow => CalibrationStage.RestLow,
                CalibrationStage.RestLow => CalibrationStage.RechargeToLimit,
                CalibrationStage.RechargeToLimit => CalibrationStage.None,
                _ => CalibrationStage.None
            };
            _calStageEnteredAt = DateTimeOffset.UtcNow;
        }
        _ = Task.Run(SampleOnce);
    }

    public void CancelCalibration()
    {
        lock (_sync)
        {
            _calStage = CalibrationStage.None;
            StatusBannerMessage = "已停止校准。";
        }
        _ = Task.Run(SampleOnce);
    }

    public void ApplyEnergyMode(SystemEnergyMode mode)
    {
        EnergyMode = mode;
        _ = Task.Run(() =>
        {
            var ok = _sys.ApplyEnergyMode(mode);
            if (!ok) StatusBannerMessage = "Windows 电源方案切换失败（可能需要对应电源计划）。";
            StateChanged?.Invoke();
        });
    }

    public void SetLaunchAtLogin(bool enable)
    {
        _sys.SetLaunchAtLogin(enable);
        UpdateConfig(c => c.LaunchAtLogin = enable);
    }

    public void QuitProcess(ProcessEnergyItem item)
    {
        _ = Task.Run(() =>
        {
            var ok = _sys.TryQuitProcess(item.Pid);
            StatusBannerMessage = ok ? $"已请求退出 {item.Name} (PID {item.Pid})" : $"无法退出 {item.Name} (权限不足或已结束)";
            _lastProcessPoll = DateTimeOffset.MinValue;
            StateChanged?.Invoke();
        });
    }

    public void ClearBanner()
    {
        StatusBannerMessage = null;
        StateChanged?.Invoke();
    }

    public void SetLenovoBatteryMode(LenovoBatteryMode mode)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetLenovoBatteryMode(mode);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void SetLenovoAlwaysOnUsb(LenovoAlwaysOnUsbMode mode)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetLenovoAlwaysOnUsb(mode);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void SetLenovoFnLock(bool enabled)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetLenovoFnLock(enabled);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void SetLenovoSmartFanMode(int rawMode)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetLenovoSmartFanMode(rawMode);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void SetAsusPerformanceMode(AsusPerformanceMode mode)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetAsusPerformanceMode(mode);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void SetAcerChargeLimit(bool enabled)
    {
        _ = Task.Run(() =>
        {
            var (ok, msg) = _pc.SetAcerChargeLimit(enabled);
            if (!ok) StatusBannerMessage = msg;
            SampleOnce();
        });
    }

    public void ReleaseHardwareOnQuit()
    {
        _sys.SetPreventSleep(false);
        if (!Config.ReleaseOnQuit) return;
        if (_glass.IsConnected && !_glass.Capabilities.ReadOnlyHandle)
        {
            if (_glass.Capabilities.SupportsV4WriteIoCtl)
            {
                _glass.SetAdapterInhibit(false);
                _glass.SetChargeInhibit(false);
                _glass.SetMagSafeLed(0);
            }
            else if (_glass.Capabilities.SupportsFn7ChargeLimit)
            {
                _glass.SetChargeLimitFn7(100);
            }
        }
        else
        {
            switch (_pc.Capabilities.PlatformKind)
            {
                case WindowsPlatformKind.AsusOem:
                    _pc.SetAsusChargeLimit(100);
                    break;
                case WindowsPlatformKind.ThinkPadOem:
                    _pc.SetThinkPadThresholds(0, 100);
                    break;
                case WindowsPlatformKind.DellOem:
                    _pc.SetDellChargeLimit(false, 50, 100);
                    break;
                case WindowsPlatformKind.FrameworkOem:
                    _pc.SetFrameworkChargeLimit(false, 100);
                    break;
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { SampleOnce(); }
            catch (Exception ex) { StatusBannerMessage = $"轮询异常：{ex.Message}"; }

            try { await Task.Delay(_flyoutOpen ? 1000 : 3000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void SampleOnce()
    {
        lock (_sampleLock)
        {
            if (_disposed) return;
            SampleOnceCore();
        }
    }

    private void SampleOnceCore()
    {
        ISmcBackend active = _glass.TryOpenOrRefresh() ? _glass : _pc;
        if (ReferenceEquals(active, _pc)) _pc.TryOpenOrRefresh();

        var snap = active.ReadSnapshot();
        if (snap is null && !ReferenceEquals(active, _pc) && _pc.TryOpenOrRefresh())
        {
            active = _pc;
            snap = active.ReadSnapshot();
        }
        if (snap is null) return;

        var now = DateTimeOffset.UtcNow;
        var localNow = DateTime.Now;
        PolicyDecisionOutput decision;
        bool shouldSaveHealth = false;

        lock (_sync)
        {
            foreach (var rule in ChargeDecisionEngine.MatchSchedules(Config.Schedules, localNow, _firedScheduleKeys))
            {
                switch (rule.Action)
                {
                    case ScheduleActionType.SetLimit:
                        Config.Enabled = true;
                        Config.TargetLimit = Math.Clamp(rule.LimitValue, 20, 100);
                        _store.SaveConfig(Config);
                        StatusBannerMessage = $"定时计划生效：上限设为 {Config.TargetLimit}%";
                        break;
                    case ScheduleActionType.TopUpOnce:
                        _manualTopUp = true;
                        _manualForceDischarge = false;
                        StatusBannerMessage = "定时计划生效：开始临时充满至 100%";
                        break;
                    case ScheduleActionType.StartCalibration:
                        _calStage = CalibrationStage.ChargeToFull;
                        _calStageEnteredAt = now;
                        StatusBannerMessage = "定时计划生效：开始电池校准";
                        break;
                }
            }

            int pct = snap.EffectivePercent(Config.UseHardwarePercent);

            if (_calStage != CalibrationStage.None)
            {
                var next = ChargeDecisionEngine.AdvanceCalibration(_calStage, pct, now - _calStageEnteredAt, Config.TargetLimit);
                if (next != _calStage)
                {
                    _calStage = next;
                    _calStageEnteredAt = now;
                    if (next == CalibrationStage.None) StatusBannerMessage = "5 阶段电池校准完成。";
                }
            }

            decision = ChargeDecisionEngine.Decide(new PolicyDecisionInput(
                Config, pct, snap.BatteryTempC, snap.PhysicalCableAttached,
                _holdingLatch, _heatPaused, _manualTopUp, _manualForceDischarge, _calStage));

            _holdingLatch = decision.NextHoldingLatch;
            _heatPaused = decision.NextHeatPaused;
            if (decision.ClearManualTopUp) _manualTopUp = false;
            if (decision.ClearManualForceDischarge) _manualForceDischarge = false;

            if (snap.DesignCapacityMah > 500 && snap.RawMaxMah > 500 && (now - _lastHistoryWrite) >= TimeSpan.FromMinutes(30))
            {
                shouldSaveHealth = true;
                _lastHistoryWrite = now;
            }
        }

        _sys.SetPreventSleep(decision.PreventSleep);
        ApplyBackendControls(active, decision);

        if (shouldSaveHealth)
        {
            _store.AppendRecord(new BatteryHealthRecord(
                now, snap.HealthPercent, snap.RawMaxMah, snap.DesignCapacityMah, snap.CycleCount, snap.CellDeltaMv));
            HealthHistory = _store.LoadRecentRecords(60);
        }

        if (_processTabVisible && (now - _lastProcessPoll) >= TimeSpan.FromSeconds(2))
        {
            TopProcesses = _sys.SampleTopProcesses(6);
            _lastProcessPoll = now;
        }

        Snapshot = snap;
        Sankey = SankeyGraphBuilder.Build(snap);
        if (snap.PlatformKind == WindowsPlatformKind.AppleSiliconSmc)
        {
            bool chlsDischarging = !active.Capabilities.SupportsV4WriteIoCtl
                && active.Capabilities.SupportsFn7ChargeLimit
                && snap.PhysicalCableAttached
                && snap.AdapterInputW <= 0.3
                && snap.BatteryNetW < -0.5
                && Config.Enabled
                && snap.EffectivePercent(Config.UseHardwarePercent) > Config.TargetLimit;
            ActiveAction = chlsDischarging
                ? new(ActivePowerKind.AutoDischargingToLimit, $"自动放电至 {Config.TargetLimit}% (CHLS)")
                : decision.Action;
        }
        else
        {
            ActiveAction = ResolvePcActiveAction(snap, Config);
        }
        Capabilities = active.Capabilities;
        StateChanged?.Invoke();
    }

    private static ActivePowerAction ResolvePcActiveAction(PowerSnapshot snap, ChargePolicyConfig cfg)
    {
        if (snap.PlatformKind == WindowsPlatformKind.LenovoOem && snap.LenovoOem is { Available: true } len)
        {
            if (len.BatteryMode == LenovoBatteryMode.Conservation)
                return new(ActivePowerKind.OemConservationMode, snap.PhysicalCableAttached ? "电池养护中 (~75–80%)" : "使用电池供电 (已开养护)");
            if (len.BatteryMode == LenovoBatteryMode.RapidCharge)
                return new(ActivePowerKind.OemRapidCharge, snap.PhysicalCableAttached ? "快速充电中" : "使用电池供电 (快充待命)");
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            return snap.IsCharging
                ? new(ActivePowerKind.ChargingToLimit, "标准充电")
                : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (snap.PlatformKind == WindowsPlatformKind.ThinkPadOem)
        {
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            if (cfg.Enabled)
            {
                int stop = Math.Clamp(cfg.TargetLimit, 40, 100);
                int start = cfg.SailingEnabled ? Math.Clamp(cfg.ResumeThreshold, 35, Math.Max(35, stop - 5)) : Math.Max(35, stop - 5);
                return new(ActivePowerKind.OemChargeLimit, stop >= 100 ? "标准充电" : $"ThinkPad 阈值 {start}–{stop}%");
            }
            return snap.IsCharging ? new(ActivePowerKind.ChargingToLimit, "标准充电") : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (snap.PlatformKind == WindowsPlatformKind.DellOem)
        {
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            if (cfg.Enabled)
            {
                int stop = Math.Clamp(cfg.TargetLimit, 55, 100);
                int start = cfg.SailingEnabled ? Math.Clamp(cfg.ResumeThreshold, 50, Math.Min(95, stop - 5)) : Math.Max(50, stop - 5);
                return new(ActivePowerKind.OemChargeLimit, stop >= 100 ? "Dell 标准充电" : $"Dell BIOS 限充 {start}–{stop}%");
            }
            return snap.IsCharging ? new(ActivePowerKind.ChargingToLimit, "Dell 标准充电") : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (snap.PlatformKind == WindowsPlatformKind.AcerOem)
        {
            if (snap.AcerOem is { ChargeLimitEnabled: true })
                return new(ActivePowerKind.OemConservationMode, snap.PhysicalCableAttached ? "Acer 80% 养护中" : "使用电池供电 (已开 80%)");
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            return snap.IsCharging ? new(ActivePowerKind.ChargingToLimit, "标准充电") : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (snap.PlatformKind == WindowsPlatformKind.FrameworkOem)
        {
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            if (cfg.Enabled)
            {
                int lim = Math.Clamp(cfg.TargetLimit, 20, 100);
                return new(ActivePowerKind.OemChargeLimit, $"Framework 硬件限充 {lim}%");
            }
            return snap.IsCharging ? new(ActivePowerKind.ChargingToLimit, "标准充电") : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (snap.PlatformKind == WindowsPlatformKind.AsusOem)
        {
            if (!snap.PhysicalCableAttached)
                return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
            if (cfg.Enabled)
            {
                int lim = Math.Clamp(cfg.TargetLimit, 40, 100);
                return new(ActivePowerKind.OemChargeLimit, $"ASUS 硬件限充 {lim}%");
            }
            return snap.IsCharging
                ? new(ActivePowerKind.ChargingToLimit, "标准充电")
                : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
        }

        if (!snap.PhysicalCableAttached)
            return new(ActivePowerKind.MonitoringOnly, "使用电池供电");
        return snap.IsCharging
            ? new(ActivePowerKind.ChargingToLimit, "电池充电中")
            : new(ActivePowerKind.MonitoringOnly, "外接电源供电");
    }

    private void ApplyBackendControls(ISmcBackend backend, PolicyDecisionOutput decision)
    {
        if (backend is WindowsPcBackend pc)
        {
            switch (backend.Capabilities.PlatformKind)
            {
                case WindowsPlatformKind.AsusOem:
                {
                    int target = Config.Enabled ? Math.Clamp(Config.TargetLimit, 40, 100) : 100;
                    if (_lastAsusLimit != target)
                    {
                        var (ok, msg) = pc.SetAsusChargeLimit(target);
                        if (ok) _lastAsusLimit = target;
                        else StatusBannerMessage ??= msg;
                    }
                    break;
                }
                case WindowsPlatformKind.ThinkPadOem when !backend.Capabilities.ReadOnlyHandle:
                {
                    int stop = Config.Enabled ? Math.Clamp(Config.TargetLimit, 40, 100) : 100;
                    int start = (Config.Enabled && stop < 100)
                        ? (Config.SailingEnabled ? Math.Clamp(Config.ResumeThreshold, 35, Math.Max(35, stop - 5)) : Math.Max(35, stop - 5))
                        : 0;
                    var key = $"tp:{start}:{stop}";
                    if (_lastOemLimitKey != key)
                    {
                        var (ok, msg) = pc.SetThinkPadThresholds(start, stop);
                        if (ok) _lastOemLimitKey = key;
                        else StatusBannerMessage ??= msg;
                    }
                    break;
                }
                case WindowsPlatformKind.DellOem:
                {
                    bool enabled = Config.Enabled && Config.TargetLimit < 100;
                    int stop = Math.Clamp(Config.TargetLimit, 55, 100);
                    int start = Config.SailingEnabled ? Math.Clamp(Config.ResumeThreshold, 50, Math.Min(95, stop - 5)) : Math.Max(50, stop - 5);
                    var key = $"dell:{enabled}:{start}:{stop}";
                    if (_lastOemLimitKey != key)
                    {
                        var (ok, msg) = pc.SetDellChargeLimit(enabled, start, stop);
                        if (ok) _lastOemLimitKey = key;
                        else StatusBannerMessage ??= msg;
                    }
                    break;
                }
                case WindowsPlatformKind.FrameworkOem:
                {
                    bool enabled = Config.Enabled && Config.TargetLimit < 100;
                    int maxPct = Math.Clamp(Config.TargetLimit, 20, 100);
                    var key = $"fw:{enabled}:{maxPct}";
                    if (_lastOemLimitKey != key)
                    {
                        var (ok, msg) = pc.SetFrameworkChargeLimit(enabled, maxPct);
                        if (ok) _lastOemLimitKey = key;
                        else StatusBannerMessage ??= msg;
                    }
                    break;
                }
            }
            return;
        }

        if (backend is not GlassAppleSmcBackend || backend.Capabilities.ReadOnlyHandle)
            return;

        if (backend.Capabilities.SupportsV4WriteIoCtl || backend.Capabilities.Kind == SmcDriverKind.GlassAppleSmcV4)
        {
            if (_lastAdapterInhibit != decision.InhibitAdapter && backend.SetAdapterInhibit(decision.InhibitAdapter).Succeeded)
                _lastAdapterInhibit = decision.InhibitAdapter;
            if (_lastChargeInhibit != decision.InhibitCharge && backend.SetChargeInhibit(decision.InhibitCharge).Succeeded)
                _lastChargeInhibit = decision.InhibitCharge;
            if (_lastLed != decision.MagSafeLed && backend.SetMagSafeLed(decision.MagSafeLed).Succeeded)
                _lastLed = decision.MagSafeLed;
            return;
        }

        if (!_v4CheckedUnavailable && (decision.InhibitCharge || decision.InhibitAdapter) && _lastChargeInhibit != decision.InhibitCharge)
        {
            var probe = backend.SetChargeInhibit(decision.InhibitCharge);
            if (probe.Succeeded)
            {
                _lastChargeInhibit = decision.InhibitCharge;
                return;
            }
            if (probe.UnsupportedFunction)
            {
                _v4CheckedUnavailable = true;
                if (!backend.Capabilities.SupportsFn7ChargeLimit)
                {
                    _lastChargeInhibit = decision.InhibitCharge;
                    StatusBannerMessage ??= "当前 AppleSmcGpio 未开放 CHTE/CHIE/ACLC 写入；合入 driver-patch 补丁后可解锁全功能限充。";
                    return;
                }
            }
        }

        if (backend.Capabilities.SupportsFn7ChargeLimit && _lastFn7Limit != decision.TargetLimitPercentForFn7)
        {
            if (backend.SetChargeLimitFn7(decision.TargetLimitPercentForFn7).Succeeded)
                _lastFn7Limit = decision.TargetLimitPercentForFn7;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _cts?.Cancel();
        try { _loopTask?.Wait(1500); } catch { }
        lock (_sampleLock)
        {
            ReleaseHardwareOnQuit();
        }
        _cts?.Dispose();
        _glass.Dispose();
        _pc.Dispose();
    }
}
