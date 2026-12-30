using PowerXSS.Core.Models;

namespace PowerXSS.Core.Engine;

public sealed record PolicyDecisionInput(
    ChargePolicyConfig Config,
    int Percent,
    double TempC,
    bool CableAttached,
    bool WasHoldingAtLimit = false,
    bool WasHeatPaused = false,
    bool ManualTopUp = false,
    bool ManualForceDischarge = false,
    CalibrationStage CalibrationStage = CalibrationStage.None
);

public sealed record PolicyDecisionOutput(
    bool InhibitCharge,
    bool InhibitAdapter,
    byte MagSafeLed,
    bool PreventSleep,
    bool NextHoldingLatch,
    bool NextHeatPaused,
    ActivePowerAction Action,
    int TargetLimitPercentForFn7,
    bool ClearManualTopUp = false,
    bool ClearManualForceDischarge = false
);

public static class ChargeDecisionEngine
{
    public const int ForceDischargeFloorPercent = 15;
    public const int HardLowBatteryFloorPercent = 10;

    public static PolicyDecisionOutput Decide(PolicyDecisionInput input)
    {
        var cfg = input.Config;
        var effectiveLimit = Math.Clamp(cfg.TargetLimit, 20, 100);
        var resumeAt = Math.Max(20, effectiveLimit - Math.Max(2, cfg.SailingDropPercent));

        if (!input.CableAttached)
            return new(false, false, 0, false, false, false,
                new(ActivePowerKind.MonitoringOnly, "使用电池供电"), cfg.Enabled ? effectiveLimit : 100,
                ClearManualTopUp: true, ClearManualForceDischarge: true);

        var heatTrip = cfg.HeatProtectionEnabled && input.TempC >= cfg.HeatPauseTempC;
        var heatStay = cfg.HeatProtectionEnabled && input.WasHeatPaused
                       && input.TempC > (cfg.HeatPauseTempC - Math.Max(1.0, cfg.HeatResumeHysteresisC));
        var overheated = heatTrip || heatStay;

        if (input.Percent < 0 || input.Percent > 100 || input.Percent <= HardLowBatteryFloorPercent)
            return new(false, false, LedFor(cfg.MagSafePolicy, 3), false, false, overheated,
                new(ActivePowerKind.ChargingToLimit, "低电量安全保护恢复充电"), effectiveLimit,
                ClearManualForceDischarge: input.ManualForceDischarge);

        if (input.CalibrationStage != CalibrationStage.None)
        {
            if (overheated)
                return new(true, false, LedFor(cfg.MagSafePolicy, 3), true, false, true,
                    new(ActivePowerKind.HeatPaused, $"高温停充 ({input.TempC:F1}°C)"), input.Percent);

            return input.CalibrationStage switch
            {
                CalibrationStage.ChargeToFull => new(false, false, LedFor(cfg.MagSafePolicy, 3), true, false, false,
                    new(ActivePowerKind.Calibrating, "校准 1/5：充满至 100%"), 100),
                CalibrationStage.HoldFull => new(false, false, LedFor(cfg.MagSafePolicy, 2), true, false, false,
                    new(ActivePowerKind.Calibrating, "校准 2/5：恒压保持 45m"), 100),
                CalibrationStage.DischargeToLow => new(true, true, LedFor(cfg.MagSafePolicy, 1), true, false, false,
                    new(ActivePowerKind.Calibrating, "校准 3/5：插电放电至 15%"), 20),
                CalibrationStage.RestLow => new(true, false, LedFor(cfg.MagSafePolicy, 2), true, false, false,
                    new(ActivePowerKind.Calibrating, "校准 4/5：静置 15m"), 20),
                _ => new(false, false, LedFor(cfg.MagSafePolicy, 3), cfg.PreventSleepUntilLimit, false, false,
                    new(ActivePowerKind.Calibrating, $"校准 5/5：回充至 {effectiveLimit}%"), effectiveLimit)
            };
        }

        if (input.ManualForceDischarge)
        {
            if (input.Percent <= ForceDischargeFloorPercent)
                return new(false, false, LedFor(cfg.MagSafePolicy, 3), false, false, overheated,
                    new(ActivePowerKind.ChargingToLimit, $"已达 {ForceDischargeFloorPercent}% 底线，恢复供电"), effectiveLimit,
                    ClearManualForceDischarge: true);

            return new(true, true, LedFor(cfg.MagSafePolicy, 1), false, false, overheated,
                new(ActivePowerKind.ManualForceDischarge, "手动强制放电中"), 20);
        }

        if (overheated)
            return new(true, false, LedFor(cfg.MagSafePolicy, 3), false, input.WasHoldingAtLimit, true,
                new(ActivePowerKind.HeatPaused, $"高温停充 ({input.TempC:F1}°C)"), input.Percent);

        if (input.ManualTopUp)
        {
            var done = input.Percent >= 100;
            var keepTopUp = done && cfg.Enabled && cfg.AutoDischargeAboveLimit && effectiveLimit < 100;
            return new(false, false, LedFor(cfg.MagSafePolicy, (byte)(done ? 2 : 3)), !done && cfg.PreventSleepUntilLimit, false, false,
                new(ActivePowerKind.ManualTopUpToFull, done ? "已临时充满 100%" : "临时充满至 100%"), 100,
                ClearManualTopUp: done && !keepTopUp);
        }

        if (!cfg.Enabled)
            return new(false, false, 0, false, false, false,
                new(ActivePowerKind.MonitoringOnly, "仅监控（未限充）"), 100);

        if (input.Percent > effectiveLimit)
        {
            if (cfg.AutoDischargeAboveLimit)
                return new(true, true, LedFor(cfg.MagSafePolicy, 1), false, true, false,
                    new(ActivePowerKind.AutoDischargingToLimit, $"自动放电至 {effectiveLimit}%"), effectiveLimit);

            return new(true, false, LedFor(cfg.MagSafePolicy, 2), false, true, false,
                new(ActivePowerKind.HoldingAtLimit, $"旁路保持（高于上限 {effectiveLimit}%）"), effectiveLimit);
        }

        if (input.Percent == effectiveLimit)
            return new(true, false, LedFor(cfg.MagSafePolicy, 2), false, true, false,
                new(ActivePowerKind.HoldingAtLimit, $"旁路直供（上限 {effectiveLimit}%）"), effectiveLimit);

        if (cfg.SailingEnabled && input.WasHoldingAtLimit && input.Percent > resumeAt)
            return new(true, false, LedFor(cfg.MagSafePolicy, 2), false, true, false,
                new(ActivePowerKind.HoldingAtLimit, $"航行保持（{resumeAt}% 回充）"), effectiveLimit);

        return new(false, false, LedFor(cfg.MagSafePolicy, 3), cfg.PreventSleepUntilLimit, false, false,
            new(ActivePowerKind.ChargingToLimit, $"充电至 {effectiveLimit}%"), effectiveLimit);
    }

    public static CalibrationStage AdvanceCalibration(
        CalibrationStage stage,
        int percent,
        TimeSpan elapsedInStage,
        int targetLimit) => stage switch
    {
        CalibrationStage.ChargeToFull when percent >= 100 => CalibrationStage.HoldFull,
        CalibrationStage.HoldFull when elapsedInStage >= TimeSpan.FromMinutes(45) => CalibrationStage.DischargeToLow,
        CalibrationStage.DischargeToLow when percent <= 15 => CalibrationStage.RestLow,
        CalibrationStage.RestLow when elapsedInStage >= TimeSpan.FromMinutes(15) => CalibrationStage.RechargeToLimit,
        CalibrationStage.RechargeToLimit when percent >= Math.Clamp(targetLimit, 20, 100) => CalibrationStage.None,
        _ => stage
    };

    public static IReadOnlyList<ChargeScheduleRule> MatchSchedules(
        IEnumerable<ChargeScheduleRule> rules,
        DateTime localNow,
        HashSet<string> firedMinuteKeys)
    {
        int isoWeekday = localNow.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)localNow.DayOfWeek;
        var dayStamp = localNow.ToString("yyyy-MM-dd");
        var dayMarker = $"@{dayStamp} ";
        firedMinuteKeys.RemoveWhere(k => !k.Contains(dayMarker, StringComparison.Ordinal));
        var minuteStamp = localNow.ToString("yyyy-MM-dd HH:mm");
        var matched = new List<ChargeScheduleRule>();

        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            if (rule.Hour != localNow.Hour || rule.Minute != localNow.Minute) continue;
            if (!rule.Weekdays.Contains(isoWeekday)) continue;
            var key = $"{rule.Id}@{minuteStamp}";
            if (!firedMinuteKeys.Add(key)) continue;
            matched.Add(rule);
        }
        return matched;
    }

    private static byte LedFor(MagSafeLedPolicy policy, byte desired) => policy switch
    {
        MagSafeLedPolicy.SystemAuto => 0,
        MagSafeLedPolicy.AlwaysOff => 1,
        _ => desired
    };
}
