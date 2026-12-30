namespace PowerXSS.Core.Models;

public sealed record PDProfile(
    double VoltageV,
    double MaxCurrentA,
    int MaxWatts,
    bool IsSelected
);

public sealed record SoCPowerBreakdown(
    double CpuTotalW = 0,
    double CpuPerformanceW = 0,
    double CpuEfficiencyW = 0,
    double GpuW = 0,
    double AneW = 0,
    double DramW = 0,
    double PackageSmcW = 0
)
{
    public double ComponentSumW => CpuTotalW + GpuW + AneW + DramW;
    public double EffectiveChipW => PackageSmcW > 0.05 ? PackageSmcW : ComponentSumW;
}

public sealed record FanTelemetry(
    int Index,
    double ActualRpm,
    double MinRpm,
    double MaxRpm,
    double TargetRpm,
    byte Mode
);

public sealed record DiscreteGpuTelemetry(
    bool Present,
    string Name,
    bool IsSleepingRtd3,
    double PowerW,
    double? TempC,
    double? VramUsedMb,
    double? VramTotalMb,
    int? PState,
    string Source
);

public sealed record LenovoOemTelemetry(
    bool Available,
    LenovoBatteryMode BatteryMode,
    LenovoAlwaysOnUsbMode AlwaysOnUsb,
    bool FnLock,
    bool SmartFanAvailable,
    int SmartFanRawMode,
    bool SupportsExtreme,
    bool SupportsCustom,
    double? BatteryTempC
);

public sealed record AsusOemTelemetry(
    bool Available,
    int? ChargeLimitPercent,
    bool PerfModeAvailable,
    AsusPerformanceMode PerfMode
);

public sealed record ThinkPadOemTelemetry(
    bool Available,
    int? StartThresholdPercent,
    int? StopThresholdPercent
);

public sealed record DellOemTelemetry(
    bool Available,
    string CurrentMode,
    int? StartThresholdPercent,
    int? StopThresholdPercent
);

public sealed record AcerOemTelemetry(
    bool Available,
    bool ChargeLimitSupported,
    bool ChargeLimitEnabled
);

public sealed record FrameworkOemTelemetry(
    bool Available,
    int? MinPercent,
    int? MaxPercent
);

public sealed class PowerSnapshot
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public WindowsPlatformKind PlatformKind { get; set; } = WindowsPlatformKind.AppleSiliconSmc;

    public int UiPercent { get; set; }
    public double HardwarePercent { get; set; }
    public int? SystemNativeLimit { get; set; }

    public double BatteryVoltageV { get; set; }
    public double BatteryCurrentA { get; set; }
    public double BatteryNetW { get; set; }
    public double BatteryTempC { get; set; }
    public int? TimeRemainingMinutes { get; set; }
    public List<int> CellVoltagesMv { get; set; } = new();

    public bool PhysicalCableAttached { get; set; }
    public double AdapterVoltageV { get; set; }
    public double AdapterCurrentA { get; set; }
    public double AdapterInputW { get; set; }
    public double AdapterLossW { get; set; }
    public int AdapterRatedWatts { get; set; }
    public List<PDProfile> PdProfiles { get; set; } = new();

    public double SystemLoadW { get; set; }
    public double DisplayW { get; set; }
    public double UsbExternalW { get; set; }
    public double FanW { get; set; }
    public SoCPowerBreakdown Soc { get; set; } = new();
    public string CpuPowerSource { get; set; } = "";
    public DiscreteGpuTelemetry? DiscreteGpu { get; set; }
    public LenovoOemTelemetry? LenovoOem { get; set; }
    public ThinkPadOemTelemetry? ThinkPadOem { get; set; }
    public AsusOemTelemetry? AsusOem { get; set; }
    public DellOemTelemetry? DellOem { get; set; }
    public AcerOemTelemetry? AcerOem { get; set; }
    public FrameworkOemTelemetry? FrameworkOem { get; set; }

    public double? SocDieTempC { get; set; }
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public double? SkinTempC { get; set; }
    public List<FanTelemetry> Fans { get; set; } = new();

    public int RawCurrentMah { get; set; }
    public int RawMaxMah { get; set; }
    public int NominalMaxMah { get; set; }
    public int DesignCapacityMah { get; set; }
    public int CycleCount { get; set; }
    public bool B0RmLittleEndian { get; set; }

    public bool IsCharging => BatteryNetW > 0.2 || BatteryCurrentA > 0.02;
    public bool IsDischarging => BatteryNetW < -0.2 || BatteryCurrentA < -0.02;

    public double HealthPercent
    {
        get
        {
            var full = RawMaxMah > 0 ? RawMaxMah : NominalMaxMah;
            if (DesignCapacityMah <= 0 || full <= 0) return 0;
            return Math.Max(0, Math.Min(110, (double)full / DesignCapacityMah * 100.0));
        }
    }

    public int? CellDeltaMv
    {
        get
        {
            if (CellVoltagesMv.Count < 2) return null;
            return CellVoltagesMv.Max() - CellVoltagesMv.Min();
        }
    }

    public int EffectivePercent(bool useHardware)
    {
        if (useHardware && HardwarePercent > 0)
            return Math.Clamp((int)Math.Round(HardwarePercent), 0, 100);
        return Math.Clamp(UiPercent, 0, 100);
    }
}

public enum SankeyNodeID
{
    Adapter,
    BatterySource,
    Chip,
    DiscreteGpu,
    Display,
    OtherSystem,
    BatteryCharge
}

public sealed record SankeyFlowEdge(
    SankeyNodeID From,
    SankeyNodeID To,
    double Watts
);

public sealed record SankeyGraphModel(
    double AdapterInW,
    double BatteryDischargeW,
    double TotalBusW,
    double ChipW,
    double DisplayW,
    double BatteryChargeW,
    double OtherSystemW,
    IReadOnlyList<SankeyFlowEdge> Edges,
    double DiscreteGpuW = 0,
    bool IsPartialAcMetered = false,
    string OtherSystemLabel = "主板与外设",
    string ChipLabel = "芯片 SoC"
);

/// <summary>
/// Strictly energy-conserving 2-column direct Sankey diagram (no central bus node).
/// </summary>
public static class SankeyGraphBuilder
{
    public static SankeyGraphModel Build(PowerSnapshot snap)
    {
        if (snap.PlatformKind != WindowsPlatformKind.AppleSiliconSmc)
            return BuildWindowsPc(snap);

        var chargeW = snap.BatteryNetW > 0.15 ? snap.BatteryNetW : 0;
        var dischargeW = snap.BatteryNetW < -0.15 ? -snap.BatteryNetW : 0;
        var rawAdapterW = snap.PhysicalCableAttached ? Math.Max(0, snap.AdapterInputW) : 0;
        var rawSystemW = Math.Max(0.2, snap.SystemLoadW);

        if (!snap.PhysicalCableAttached || rawAdapterW <= 0.3)
        {
            var effectiveDischarge = Math.Max(dischargeW, rawSystemW);
            return MakeBatteryOnly(effectiveDischarge, snap);
        }

        var effectiveChargeW = Math.Min(chargeW, Math.Max(0, rawAdapterW - 0.1));
        var totalSupplyW = rawAdapterW + dischargeW;
        var availableForSystem = Math.Max(0.1, totalSupplyW - effectiveChargeW);
        var rawChip = Math.Min(availableForSystem, Math.Max(0, snap.Soc.EffectiveChipW));
        var remAfterChip = Math.Max(0, availableForSystem - rawChip);
        var rawDisplay = Math.Min(remAfterChip, Math.Max(0, snap.DisplayW));
        var otherW = Math.Max(0, availableForSystem - rawChip - rawDisplay);

        var edges = BuildDirectEdges(
            sources: new[]
            {
                (SankeyNodeID.Adapter, rawAdapterW),
                (SankeyNodeID.BatterySource, dischargeW)
            },
            sinks: new[]
            {
                (SankeyNodeID.Chip, rawChip),
                (SankeyNodeID.Display, rawDisplay),
                (SankeyNodeID.OtherSystem, otherW),
                (SankeyNodeID.BatteryCharge, effectiveChargeW)
            });

        return new SankeyGraphModel(
            AdapterInW: rawAdapterW,
            BatteryDischargeW: dischargeW,
            TotalBusW: totalSupplyW,
            ChipW: rawChip,
            DisplayW: rawDisplay,
            BatteryChargeW: effectiveChargeW,
            OtherSystemW: otherW,
            Edges: edges
        );
    }

    private static SankeyGraphModel BuildWindowsPc(PowerSnapshot snap)
    {
        var cpuW = Math.Max(0, snap.Soc.EffectiveChipW);
        var dgpuW = snap.DiscreteGpu is { Present: true, IsSleepingRtd3: false } g ? Math.Max(0, g.PowerW) : 0;
        var chargeW = snap.BatteryNetW > 0.15 ? snap.BatteryNetW : 0;
        var dischargeW = snap.BatteryNetW < -0.15 ? -snap.BatteryNetW : 0;
        var chipLabel = snap.Soc.GpuW > 0.05 ? "CPU 封装" : "CPU / 核显";

        if (!snap.PhysicalCableAttached || dischargeW > 0.15)
        {
            var totalW = Math.Max(dischargeW, Math.Max(0.2, cpuW + dgpuW));
            var effCpu = Math.Min(totalW, cpuW);
            var effGpu = Math.Min(Math.Max(0, totalW - effCpu), dgpuW);
            var otherW = Math.Max(0, totalW - effCpu - effGpu);

            string otherLabel = (effCpu <= 0.05 && effGpu <= 0.05)
                ? "整机负载"
                : (effCpu <= 0.05 && effGpu > 0.05 ? "CPU/屏幕/主板" : "屏幕与主板");

            var edges = BuildDirectEdges(
                sources: new[] { (SankeyNodeID.BatterySource, totalW) },
                sinks: new[]
                {
                    (SankeyNodeID.Chip, effCpu),
                    (SankeyNodeID.DiscreteGpu, effGpu),
                    (SankeyNodeID.OtherSystem, otherW)
                });

            return new SankeyGraphModel(
                AdapterInW: 0,
                BatteryDischargeW: totalW,
                TotalBusW: totalW,
                ChipW: effCpu,
                DisplayW: 0,
                BatteryChargeW: 0,
                OtherSystemW: otherW,
                Edges: edges,
                DiscreteGpuW: effGpu,
                IsPartialAcMetered: false,
                OtherSystemLabel: otherLabel,
                ChipLabel: chipLabel
            );
        }

        var totalMetered = cpuW + dgpuW + chargeW;
        var acEdges = totalMetered > 0.05
            ? BuildDirectEdges(
                sources: new[] { (SankeyNodeID.Adapter, totalMetered) },
                sinks: new[]
                {
                    (SankeyNodeID.Chip, cpuW),
                    (SankeyNodeID.DiscreteGpu, dgpuW),
                    (SankeyNodeID.BatteryCharge, chargeW)
                })
            : new List<SankeyFlowEdge>();

        return new SankeyGraphModel(
            AdapterInW: totalMetered,
            BatteryDischargeW: 0,
            TotalBusW: totalMetered,
            ChipW: cpuW,
            DisplayW: 0,
            BatteryChargeW: chargeW,
            OtherSystemW: 0,
            Edges: acEdges,
            DiscreteGpuW: dgpuW,
            IsPartialAcMetered: true,
            OtherSystemLabel: "屏幕与主板",
            ChipLabel: chipLabel
        );
    }

    private static SankeyGraphModel MakeBatteryOnly(double dischargeW, PowerSnapshot snap)
    {
        var chip = Math.Min(dischargeW, Math.Max(0, snap.Soc.EffectiveChipW));
        var rem = Math.Max(0, dischargeW - chip);
        var disp = Math.Min(rem, Math.Max(0, snap.DisplayW));
        var other = Math.Max(0, dischargeW - chip - disp);

        var edges = BuildDirectEdges(
            sources: new[] { (SankeyNodeID.BatterySource, dischargeW) },
            sinks: new[]
            {
                (SankeyNodeID.Chip, chip),
                (SankeyNodeID.Display, disp),
                (SankeyNodeID.OtherSystem, other)
            });

        return new SankeyGraphModel(
            AdapterInW: 0,
            BatteryDischargeW: dischargeW,
            TotalBusW: dischargeW,
            ChipW: chip,
            DisplayW: disp,
            BatteryChargeW: 0,
            OtherSystemW: other,
            Edges: edges
        );
    }

    private static List<SankeyFlowEdge> BuildDirectEdges(
        IReadOnlyList<(SankeyNodeID Id, double Watts)> sources,
        IReadOnlyList<(SankeyNodeID Id, double Watts)> sinks)
    {
        var activeSources = sources.Where(s => s.Watts > 0.05).ToList();
        var activeSinks = sinks.Where(d => d.Watts > 0.05).ToList();
        var edges = new List<SankeyFlowEdge>();
        if (activeSources.Count == 0 || activeSinks.Count == 0)
            return edges;

        int si = 0, di = 0;
        double srcRem = activeSources[0].Watts;
        double dstRem = activeSinks[0].Watts;

        while (si < activeSources.Count && di < activeSinks.Count)
        {
            var flow = Math.Min(srcRem, dstRem);
            if (flow > 0.05)
                edges.Add(new SankeyFlowEdge(activeSources[si].Id, activeSinks[di].Id, flow));

            srcRem -= flow;
            dstRem -= flow;

            if (srcRem <= 1e-6)
            {
                si++;
                if (si < activeSources.Count) srcRem = activeSources[si].Watts;
            }
            if (dstRem <= 1e-6)
            {
                di++;
                if (di < activeSinks.Count) dstRem = activeSinks[di].Watts;
            }
        }
        return edges;
    }
}
