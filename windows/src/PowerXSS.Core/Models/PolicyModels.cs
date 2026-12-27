namespace PowerXSS.Core.Models;

public enum MagSafeLedPolicy
{
    SystemAuto = 0,
    ReflectLimit = 1,
    AlwaysOff = 2
}

public enum SystemEnergyMode
{
    LowPower = 0,
    Automatic = 1,
    HighPerformance = 2
}

public enum CalibrationStage
{
    None = 0,
    ChargeToFull = 1,
    HoldFull = 2,
    DischargeToLow = 3,
    RestLow = 4,
    RechargeToLimit = 5
}

public enum ScheduleActionType
{
    SetLimit = 0,
    TopUpOnce = 1,
    StartCalibration = 2
}

public sealed class ChargeScheduleRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public int Hour { get; set; } = 9;
    public int Minute { get; set; }
    public List<int> Weekdays { get; set; } = new() { 1, 2, 3, 4, 5 };
    public ScheduleActionType Action { get; set; } = ScheduleActionType.SetLimit;
    public int LimitValue { get; set; } = 80;

    public string TimeString => $"{Hour:D2}:{Minute:D2}";
}

public sealed class ChargePolicyConfig
{
    public bool Enabled { get; set; } = true;
    public int TargetLimit { get; set; } = 80;
    public bool SailingEnabled { get; set; } = true;
    public int SailingDropPercent { get; set; } = 5;
    public bool AutoDischargeAboveLimit { get; set; }
    public bool HeatProtectionEnabled { get; set; } = true;
    public double HeatPauseTempC { get; set; } = 39.0;
    public double HeatResumeHysteresisC { get; set; } = 3.0;
    public bool PreventSleepUntilLimit { get; set; } = true;
    public bool UseHardwarePercent { get; set; }
    public MagSafeLedPolicy MagSafePolicy { get; set; } = MagSafeLedPolicy.ReflectLimit;
    public bool ReleaseOnQuit { get; set; } = true;
    public bool LaunchAtLogin { get; set; }
    public List<ChargeScheduleRule> Schedules { get; set; } = new();

    public int ResumeThreshold => Math.Max(20, TargetLimit - Math.Max(2, SailingDropPercent));
}

public enum ActivePowerKind
{
    MonitoringOnly,
    ChargingToLimit,
    HoldingAtLimit,
    AutoDischargingToLimit,
    ManualTopUpToFull,
    ManualForceDischarge,
    HeatPaused,
    Calibrating,
    DriverLimitedLimit
}

public sealed record ActivePowerAction(ActivePowerKind Kind, string ShortLabel);

public sealed record ProcessEnergyItem(
    int Pid,
    string Name,
    double CpuPercent,
    double WorkingSetMb,
    bool IsWindowedApp
);

public sealed record BatteryHealthRecord(
    DateTimeOffset Timestamp,
    double HealthPercent,
    int FullCapacityMah,
    int DesignCapacityMah,
    int CycleCount,
    int? CellDeltaMv
);

public enum SmcDriverKind
{
    None,
    Win32BatteryOnly,
    GlassAppleSmcV3,
    GlassAppleSmcV4
}

public sealed class DriverCapabilities
{
    public SmcDriverKind Kind { get; set; } = SmcDriverKind.None;
    public bool SessionUp { get; set; }
    public bool ReadOnlyHandle { get; set; }
    public uint KeyCount { get; set; }
    public bool HasChTe { get; set; }
    public bool HasChIe { get; set; }
    public bool HasAcLc { get; set; }
    public bool HasChWa { get; set; }
    public bool HasChLs { get; set; }
    public bool HasChLt { get; set; }
    public bool HasCh0B { get; set; }
    public bool HasCh0I { get; set; }
    public bool HasPstr { get; set; }
    public bool HasPdtr { get; set; }
    public bool HasPhpc { get; set; }
    public bool HasPdbr { get; set; }
    public bool HasBcf0 { get; set; }
    public bool B0RmLittleEndian { get; set; }
    public int FanCount { get; set; }

    public bool SupportsV4WriteIoCtl { get; set; }
    public bool SupportsFn7ChargeLimit { get; set; }
    public int? LastFn7AppliedPercent { get; set; }
    public string StatusNote { get; set; } = "未连接硬件驱动";

    public string SummaryLabel => Kind switch
    {
        SmcDriverKind.GlassAppleSmcV4 => "AppleSmcGpio v4 (CHTE/CHIE/ACLC 全功能)",
        SmcDriverKind.GlassAppleSmcV3 => ReadOnlyHandle
            ? "AppleSmcGpio 0.7.9.0 (非提权只读遥测)"
            : (SupportsFn7ChargeLimit
                ? "AppleSmcGpio 0.7.9.0 (遥测 + FN7 限充)"
                : "AppleSmcGpio 0.7.9.0 (只读遥测 · 缺 CHTE 写补丁)"),
        SmcDriverKind.Win32BatteryOnly => "Win32 原生电池接口 (回退模式)",
        _ => "未检测到电池或 SMC 驱动"
    };
}
