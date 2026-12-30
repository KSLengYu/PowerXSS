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

public enum WindowsPlatformKind
{
    AppleSiliconSmc,
    LenovoOem,
    ThinkPadOem,
    AsusOem,
    DellOem,
    AcerOem,
    FrameworkOem,
    GenericWindowsPc
}

public enum LenovoBatteryMode
{
    Normal = 0,
    Conservation = 1,
    RapidCharge = 2
}

public enum LenovoAlwaysOnUsbMode
{
    Off = 0,
    OnWhenSleeping = 1,
    OnAlways = 2
}

public enum LenovoSmartFanMode
{
    Quiet = 1,
    Balanced = 2,
    Performance = 3,
    Extreme = 224,
    Custom = 255
}

public enum AsusPerformanceMode
{
    Balanced = 0,
    Turbo = 1,
    Silent = 2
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
    DriverLimitedLimit,
    OemConservationMode,
    OemRapidCharge,
    OemChargeLimit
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
    GlassAppleSmcV4,
    LenovoEnergyDrv,
    ThinkPadIbmPmDrv,
    AsusAtkAcpi,
    DellDcimBios,
    AcerBatteryControl,
    FrameworkCrosEc,
    WindowsPcSensors
}

public sealed class DriverCapabilities
{
    public SmcDriverKind Kind { get; set; } = SmcDriverKind.None;
    public WindowsPlatformKind PlatformKind { get; set; } = WindowsPlatformKind.GenericWindowsPc;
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

    public bool HasEmiRapl { get; set; }
    public bool HasNvmlGpu { get; set; }
    public bool HasAmdAdlGpu { get; set; }
    public bool HasHWiNfo { get; set; }
    public bool HasLhmWmi { get; set; }
    public bool HasLenovoEnergyDrv { get; set; }
    public bool HasLenovoSmartFan { get; set; }
    public bool SupportsLenovoExtreme { get; set; }
    public bool SupportsLenovoCustom { get; set; }
    public bool HasThinkPadIbmPmDrv { get; set; }
    public bool HasAsusAtkAcpi { get; set; }
    public bool HasDellDcimBios { get; set; }
    public bool HasAcerBatteryControl { get; set; }
    public bool HasFrameworkCrosEc { get; set; }
    public string TelemetrySourceLabel { get; set; } = "Win32 电池";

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
        SmcDriverKind.LenovoEnergyDrv => HasLenovoSmartFan
            ? "联想 EnergyDrv + GameZone WMI"
            : "联想 EnergyDrv (养护/快充)",
        SmcDriverKind.ThinkPadIbmPmDrv => "ThinkPad IBMPmDrv (双阈值限充)",
        SmcDriverKind.AsusAtkAcpi => "华硕 ATKACPI (硬件限充/性能模式)",
        SmcDriverKind.DellDcimBios => "Dell DCIM_BIOSService (BIOS 限充)",
        SmcDriverKind.AcerBatteryControl => "Acer BatteryControl (80% 养护)",
        SmcDriverKind.FrameworkCrosEc => "Framework CrosEC (硬件限充)",
        SmcDriverKind.WindowsPcSensors => $"Windows PC 多源遥测 ({TelemetrySourceLabel})",
        SmcDriverKind.Win32BatteryOnly => "Win32 原生电池接口 (回退模式)",
        _ => "未检测到电池或 SMC 驱动"
    };
}
