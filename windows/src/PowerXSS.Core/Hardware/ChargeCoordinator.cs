using PowerXSS.Core.Engine;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class ChargeCoordinator : IDisposable
{
    private readonly GlassAppleSmcBackend _glass = new();
    private readonly Win32BatteryBackend _win32 = new();
    private readonly WindowsSystemControl _sys = new();
    private readonly HealthHistoryStore _store;
    private readonly object _sync = new();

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

    public void ReleaseHardwareOnQuit()
    {
        _sys.SetPreventSleep(false);
        if (!Config.ReleaseOnQuit || !_glass.IsConnected || _glass.Capabilities.ReadOnlyHandle) return;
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
        ISmcBackend active = _glass.TryOpenOrRefresh() ? _glass : _win32;
        if (ReferenceEquals(active, _win32)) _win32.TryOpenOrRefresh();

        var snap = active.ReadSnapshot();
        if (snap is null && !ReferenceEquals(active, _win32) && _win32.TryOpenOrRefresh())
        {
            active = _win32;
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
            if (_manualTopUp && pct >= 100) _manualTopUp = false;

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
        Capabilities = active.Capabilities;
        StateChanged?.Invoke();
    }

    private void ApplyBackendControls(ISmcBackend backend, PolicyDecisionOutput decision)
    {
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
        ReleaseHardwareOnQuit();
        _cts?.Cancel();
        try { _loopTask?.Wait(1500); } catch { }
        _cts?.Dispose();
        _glass.Dispose();
        _win32.Dispose();
    }
}
