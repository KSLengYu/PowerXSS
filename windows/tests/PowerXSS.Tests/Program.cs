using System.Buffers.Binary;
using PowerXSS.Core.Engine;
using PowerXSS.Core.Hardware;
using PowerXSS.Core.Models;

namespace PowerXSS.Tests;

internal static class Program
{
    private static int _assertions;

    private static void Expect(bool cond, string message)
    {
        _assertions++;
        if (!cond)
        {
            Console.Error.WriteLine($"[FAIL] {message}");
            Environment.Exit(1);
        }
    }

    private static bool Approx(double a, double b, double eps = 1e-6) => Math.Abs(a - b) <= eps;

    public static void Main(string[] args)
    {
        if (args.Contains("--live-probe"))
        {
            RunLiveProbe();
            return;
        }

        TestGlassWireCodec();
        TestSankeyDirectConservation();
        TestSailingAndAutoDischarge();
        TestThermalHysteresis();
        TestCalibrationFsm();
        TestSchedules();
        Console.WriteLine($"[PASS] PowerXSS.Tests ({_assertions} assertions)");
    }

    private static void RunLiveProbe()
    {
        using var glass = new GlassAppleSmcBackend();
        using var win32 = new Win32BatteryBackend();

        ISmcBackend active = glass.TryOpenOrRefresh() ? glass : win32;
        if (ReferenceEquals(active, win32))
            win32.TryOpenOrRefresh();

        var c = active.Capabilities;
        Console.WriteLine("=== PowerXSS Live Read-Only Hardware Probe ===");
        Console.WriteLine($"Backend  : {c.Kind} | SessionUp={c.SessionUp} | ReadOnly={c.ReadOnlyHandle} | Keys={c.KeyCount}");
        Console.WriteLine($"Summary  : {c.SummaryLabel}");
        Console.WriteLine($"Note     : {c.StatusNote}");
        Console.WriteLine($"CtrlKeys : CHTE={c.HasChTe} CHIE={c.HasChIe} ACLC={c.HasAcLc} CHWA={c.HasChWa} CHLS={c.HasChLs} CHLT={c.HasChLt} CH0B={c.HasCh0B} CH0I={c.HasCh0I}");
        Console.WriteLine($"Rails    : PSTR={c.HasPstr} PDTR={c.HasPdtr} PHPC={c.HasPhpc} PDBR={c.HasPdbr} BCF0={c.HasBcf0} (B0RM={(c.B0RmLittleEndian ? "LE" : "BE")}) Fans={c.FanCount}");

        var s = active.ReadSnapshot();
        if (s is null)
        {
            Console.Error.WriteLine("[FAIL] ReadSnapshot returned null");
            Environment.Exit(2);
        }
        var g = SankeyGraphBuilder.Build(s);
        Console.WriteLine($"Battery  : UI={s.UiPercent}% HW={s.HardwarePercent:F1}% | {s.BatteryVoltageV:F2}V {s.BatteryCurrentA:+0.00;-0.00}A ({s.BatteryNetW:+0.00;-0.00}W) | Temp={s.BatteryTempC:F1}C | Health={s.HealthPercent:F1}% ({s.RawMaxMah}/{s.DesignCapacityMah} mAh, {s.CycleCount} cycles)");
        Console.WriteLine($"Adapter  : Attached={s.PhysicalCableAttached} Rated={s.AdapterRatedWatts}W | {s.AdapterVoltageV:F2}V x {s.AdapterCurrentA:F2}A = {s.AdapterInputW:F2}W");
        Console.WriteLine($"Temps    : SoC={s.SocDieTempC?.ToString("F1") ?? "n/a"} CPU={s.CpuTempC?.ToString("F1") ?? "n/a"} GPU={s.GpuTempC?.ToString("F1") ?? "n/a"} Skin={s.SkinTempC?.ToString("F1") ?? "n/a"}");
        if (s.Fans.Count > 0)
            Console.WriteLine("Fans     : " + string.Join(" | ", s.Fans.Select(f => $"F{f.Index}={f.ActualRpm:F0} RPM (range {f.MinRpm:F0}..{f.MaxRpm:F0}, mode={f.Mode})")));
        Console.WriteLine($"Sankey   : [In: Adapter={g.AdapterInW:F2}W + BatDis={g.BatteryDischargeW:F2}W = {g.TotalBusW:F2}W] -> [Out: Chip={g.ChipW:F2}W + Display={g.DisplayW:F2}W + Other={g.OtherSystemW:F2}W + BatChg={g.BatteryChargeW:F2}W] | Edges={g.Edges.Count}");
        Console.WriteLine("[PASS] Live read-only probe completed (zero writes)");
    }

    private static void TestGlassWireCodec()
    {
        var inRead = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnReadKey, key: "PSTR", size: 4);
        Expect(inRead.Length == 24, "DIAG_IN must be 24 bytes");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inRead.AsSpan(0, 4)) == 3u, "Version must be 3");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inRead.AsSpan(4, 4)) == GlassSmcWireCodec.FnReadKey, "Function READ_KEY=2");
        Expect(System.Text.Encoding.ASCII.GetString(inRead, 8, 4) == "PSTR", "Key ASCII PSTR");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inRead.AsSpan(12, 4)) == 4u, "Size=4");

        var inChTe = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnSetChargeInhibit, size: 1);
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inChTe.AsSpan(4, 4)) == 9u, "FN_SET_CHARGE_INHIBIT=9");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inChTe.AsSpan(12, 4)) == 1u, "CHTE Size=1");

        var inChIe = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnSetAdapterInhibit, size: 1);
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inChIe.AsSpan(4, 4)) == 10u, "FN_SET_ADAPTER_INHIBIT=10");

        var inAcLc = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnSetMagSafeLed, size: 2);
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inAcLc.AsSpan(4, 4)) == 11u, "FN_SET_MAGSAFE_LED=11");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(inAcLc.AsSpan(12, 4)) == 2u, "ACLC green=2");

        var outBuf = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(32, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(68, 4), 2u);
        System.Text.Encoding.ASCII.GetBytes("ui16", outBuf.AsSpan(72, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(76, 4), 0x80u);
        var hdr = GlassSmcWireCodec.ParseHeader(outBuf);
        Expect(hdr.SessionUp && !hdr.Crashed && hdr.Size == 4 && hdr.KeySize == 2 && hdr.KeyTypeCode == "ui16" && hdr.KeyFlags == 0x80u, "DIAG_OUT offsets");

        byte[] b0rmBytes = { 0x34, 0x12 };
        Expect(GlassSmcWireCodec.DecodeB0Rm(b0rmBytes, true) == 0x1234, "B0RM LE");
        Expect(GlassSmcWireCodec.DecodeB0Rm(b0rmBytes, false) == 0x3412, "B0RM BE");
        Expect(GlassSmcWireCodec.DecodeKeyCountBigEndian(new byte[] { 0x00, 0x00, 0x05, 0xF9 }) == 1529u, "#KEY BE");
        Expect(Approx(GlassSmcWireCodec.NormalizeAdapterWatts(96000), 96.0), "ACPW mW->W");
        Expect(Approx(GlassSmcWireCodec.NormalizeAdapterWatts(140), 140.0), "ACPW W");
    }

    private static void TestSankeyDirectConservation()
    {
        var src = new HashSet<SankeyNodeID> { SankeyNodeID.Adapter, SankeyNodeID.BatterySource };
        var dst = new HashSet<SankeyNodeID> { SankeyNodeID.Chip, SankeyNodeID.Display, SankeyNodeID.OtherSystem, SankeyNodeID.BatteryCharge };

        var g1 = SankeyGraphBuilder.Build(new PowerSnapshot { PhysicalCableAttached = true, AdapterInputW = 45, SystemLoadW = 25, BatteryNetW = 20, Soc = new(PackageSmcW: 14), DisplayW = 7 });
        Expect(Approx(g1.AdapterInW + g1.BatteryDischargeW, g1.ChipW + g1.DisplayW + g1.OtherSystemW + g1.BatteryChargeW), "Charging conservation");
        Expect(Approx(g1.Edges.Sum(e => e.Watts), g1.TotalBusW, 0.1) && g1.Edges.All(e => src.Contains(e.From) && dst.Contains(e.To)), "Charging direct edges");

        var g2 = SankeyGraphBuilder.Build(new PowerSnapshot { PhysicalCableAttached = true, AdapterInputW = 20, SystemLoadW = 32, BatteryNetW = -12, Soc = new(PackageSmcW: 14), DisplayW = 7 });
        Expect(Approx(g2.AdapterInW + g2.BatteryDischargeW, g2.ChipW + g2.DisplayW + g2.OtherSystemW + g2.BatteryChargeW), "Hybrid conservation");
        Expect(Approx(g2.Edges.Sum(e => e.Watts), g2.TotalBusW, 0.1) && g2.Edges.All(e => src.Contains(e.From) && dst.Contains(e.To)), "Hybrid direct edges");

        var g3 = SankeyGraphBuilder.Build(new PowerSnapshot { PhysicalCableAttached = false, AdapterInputW = 0, SystemLoadW = 18, BatteryNetW = -18, Soc = new(PackageSmcW: 8), DisplayW = 4 });
        Expect(g3.AdapterInW == 0 && Approx(g3.BatteryDischargeW, 18) && Approx(g3.Edges.Sum(e => e.Watts), g3.TotalBusW, 0.1), "Battery-only");
    }

    private static void TestSailingAndAutoDischarge()
    {
        var cfg = new ChargePolicyConfig { Enabled = true, TargetLimit = 80, SailingEnabled = true, SailingDropPercent = 5, AutoDischargeAboveLimit = false };
        var d1 = ChargeDecisionEngine.Decide(new(cfg, 72, 31, true));
        Expect(!d1.InhibitCharge && !d1.InhibitAdapter && !d1.NextHoldingLatch, "72% charges");
        var d2 = ChargeDecisionEngine.Decide(new(cfg, 80, 31, true));
        Expect(d2.InhibitCharge && !d2.InhibitAdapter && d2.NextHoldingLatch && d2.MagSafeLed == 2, "80% holds");
        var d3 = ChargeDecisionEngine.Decide(new(cfg, 77, 31, true, WasHoldingAtLimit: true));
        Expect(d3.InhibitCharge && d3.NextHoldingLatch, "77% sailing");
        var d4 = ChargeDecisionEngine.Decide(new(cfg, 75, 31, true, WasHoldingAtLimit: true));
        Expect(!d4.InhibitCharge && !d4.NextHoldingLatch && d4.MagSafeLed == 3, "75% resumes");
        cfg.AutoDischargeAboveLimit = true;
        var d5 = ChargeDecisionEngine.Decide(new(cfg, 88, 31, true));
        Expect(d5.InhibitCharge && d5.InhibitAdapter && d5.MagSafeLed == 1, "88% discharges");
    }

    private static void TestThermalHysteresis()
    {
        var cfg = new ChargePolicyConfig { Enabled = true, TargetLimit = 80, HeatProtectionEnabled = true, HeatPauseTempC = 39.0, HeatResumeHysteresisC = 3.0 };
        var t1 = ChargeDecisionEngine.Decide(new(cfg, 60, 39.2, true));
        Expect(t1.InhibitCharge && t1.NextHeatPaused && t1.Action.Kind == ActivePowerKind.HeatPaused, "39.2C trips");
        var t2 = ChargeDecisionEngine.Decide(new(cfg, 60, 37.5, true, WasHeatPaused: true));
        Expect(t2.InhibitCharge && t2.NextHeatPaused, "37.5C stays paused");
        var t3 = ChargeDecisionEngine.Decide(new(cfg, 60, 35.8, true, WasHeatPaused: true));
        Expect(!t3.InhibitCharge && !t3.NextHeatPaused, "35.8C resumes");
    }

    private static void TestCalibrationFsm()
    {
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.ChargeToFull, 100, TimeSpan.Zero, 80) == CalibrationStage.HoldFull, "1->2");
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.HoldFull, 100, TimeSpan.FromMinutes(44), 80) == CalibrationStage.HoldFull, "2 wait");
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.HoldFull, 100, TimeSpan.FromMinutes(45), 80) == CalibrationStage.DischargeToLow, "2->3");
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.DischargeToLow, 15, TimeSpan.Zero, 80) == CalibrationStage.RestLow, "3->4");
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.RestLow, 15, TimeSpan.FromMinutes(15), 80) == CalibrationStage.RechargeToLimit, "4->5");
        Expect(ChargeDecisionEngine.AdvanceCalibration(CalibrationStage.RechargeToLimit, 80, TimeSpan.Zero, 80) == CalibrationStage.None, "5->Done");
    }

    private static void TestSchedules()
    {
        var rules = new[] { new ChargeScheduleRule { Id = "r1", Enabled = true, Hour = 9, Minute = 0, Weekdays = new() { 1, 2, 3, 4, 5 }, Action = ScheduleActionType.SetLimit, LimitValue = 75 } };
        var fired = new HashSet<string>();
        var mon = new DateTime(2026, 12, 28, 9, 0, 12);
        var sun = new DateTime(2026, 12, 27, 9, 0, 12);
        Expect(ChargeDecisionEngine.MatchSchedules(rules, mon, fired).Count == 1, "Mon fires");
        Expect(ChargeDecisionEngine.MatchSchedules(rules, mon, fired).Count == 0, "Dedup");
        Expect(ChargeDecisionEngine.MatchSchedules(rules, sun, fired).Count == 0, "Sun skips");
    }
}
