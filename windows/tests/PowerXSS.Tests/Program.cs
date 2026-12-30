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
        TestWindowsPcSankeyConservation();
        TestLenovoWireCodecs();
        TestThinkPadWireCodecs();
        TestAsusWireCodecs();
        TestDellHelpers();
        TestAcerHelpers();
        TestFrameworkWireCodecs();
        TestAmdPmLogParser();
        TestEmiRaplParser();
        TestHWiNfoParser();
        TestSailingAndAutoDischarge();
        TestThermalHysteresis();
        TestCalibrationFsm();
        TestSchedules();
        Console.WriteLine($"[PASS] PowerXSS.Tests ({_assertions} assertions)");
    }

    private static void RunLiveProbe()
    {
        using var glass = new GlassAppleSmcBackend();
        using var pc = new WindowsPcBackend();

        ISmcBackend active = glass.TryOpenOrRefresh() ? glass : pc;
        if (ReferenceEquals(active, pc))
            pc.TryOpenOrRefresh();

        var c = active.Capabilities;
        Console.WriteLine("=== PowerXSS Live Read-Only Hardware Probe ===");
        Console.WriteLine($"Backend  : {c.Kind} | Platform={c.PlatformKind} | SessionUp={c.SessionUp} | ReadOnly={c.ReadOnlyHandle} | Keys={c.KeyCount}");
        Console.WriteLine($"Summary  : {c.SummaryLabel}");
        Console.WriteLine($"Note     : {c.StatusNote}");
        if (c.PlatformKind == WindowsPlatformKind.AppleSiliconSmc)
        {
            Console.WriteLine($"CtrlKeys : CHTE={c.HasChTe} CHIE={c.HasChIe} ACLC={c.HasAcLc} CHWA={c.HasChWa} CHLS={c.HasChLs} CHLT={c.HasChLt} CH0B={c.HasCh0B} CH0I={c.HasCh0I}");
            Console.WriteLine($"Rails    : PSTR={c.HasPstr} PDTR={c.HasPdtr} PHPC={c.HasPhpc} PDBR={c.HasPdbr} BCF0={c.HasBcf0} (B0RM={(c.B0RmLittleEndian ? "LE" : "BE")}) Fans={c.FanCount}");
        }
        else
        {
            Console.WriteLine($"OEM      : Lenovo={c.HasLenovoEnergyDrv}(SF={c.HasLenovoSmartFan}) ThinkPad={c.HasThinkPadIbmPmDrv} Asus={c.HasAsusAtkAcpi} Dell={c.HasDellDcimBios} Acer={c.HasAcerBatteryControl} Framework={c.HasFrameworkCrosEc}");
            Console.WriteLine($"Sensors  : EMI={c.HasEmiRapl} NVML={c.HasNvmlGpu} ADL2={c.HasAmdAdlGpu} HWiNFO={c.HasHWiNfo} LHM={c.HasLhmWmi} Sources={c.TelemetrySourceLabel}");
        }

        var s = active.ReadSnapshot();
        if (s is null)
        {
            Console.Error.WriteLine("[FAIL] ReadSnapshot returned null");
            Environment.Exit(2);
        }
        var g = SankeyGraphBuilder.Build(s);
        Console.WriteLine($"Battery  : UI={s.UiPercent}% HW={s.HardwarePercent:F1}% | {s.BatteryVoltageV:F2}V {s.BatteryCurrentA:+0.00;-0.00}A ({s.BatteryNetW:+0.00;-0.00}W) | Temp={s.BatteryTempC:F1}C | Health={s.HealthPercent:F1}% ({s.RawMaxMah}/{s.DesignCapacityMah} mAh, {s.CycleCount} cycles)");
        Console.WriteLine($"Adapter  : Attached={s.PhysicalCableAttached} Rated={s.AdapterRatedWatts}W | {s.AdapterVoltageV:F2}V x {s.AdapterCurrentA:F2}A = {s.AdapterInputW:F2}W");
        if (s.DiscreteGpu is { Present: true } dg)
            Console.WriteLine($"dGPU     : {dg.Name} | Sleeping={dg.IsSleepingRtd3} | {dg.PowerW:F1}W | Temp={dg.TempC?.ToString("F0") ?? "n/a"}C | P={dg.PState?.ToString() ?? "n/a"} | Source={dg.Source}");
        Console.WriteLine($"Temps    : SoC={s.SocDieTempC?.ToString("F1") ?? "n/a"} CPU={s.CpuTempC?.ToString("F1") ?? "n/a"} GPU={s.GpuTempC?.ToString("F1") ?? "n/a"} Skin={s.SkinTempC?.ToString("F1") ?? "n/a"}");
        if (s.Fans.Count > 0)
            Console.WriteLine("Fans     : " + string.Join(" | ", s.Fans.Select(f => $"F{f.Index}={f.ActualRpm:F0} RPM (range {f.MinRpm:F0}..{f.MaxRpm:F0}, mode={f.Mode})")));
        Console.WriteLine($"Sankey   : [In: Adapter={g.AdapterInW:F2}W + BatDis={g.BatteryDischargeW:F2}W = {g.TotalBusW:F2}W] -> [Out: Chip={g.ChipW:F2}W + dGPU={g.DiscreteGpuW:F2}W + Display={g.DisplayW:F2}W + Other({g.OtherSystemLabel})={g.OtherSystemW:F2}W + BatChg={g.BatteryChargeW:F2}W] | Edges={g.Edges.Count}");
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

    private static void TestWindowsPcSankeyConservation()
    {
        // DC with CPU + dGPU: 30 - 12 - 8 = 10W remainder
        var dcBoth = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.LenovoOem,
            PhysicalCableAttached = false,
            BatteryNetW = -30,
            Soc = new(PackageSmcW: 12),
            DiscreteGpu = new(true, "NVIDIA GeForce RTX 5070 Laptop GPU", false, 8, 55, 1024, 8192, 0, "NVML")
        });
        Expect(Approx(dcBoth.BatteryDischargeW, 30) && Approx(dcBoth.ChipW, 12) && Approx(dcBoth.DiscreteGpuW, 8) && Approx(dcBoth.OtherSystemW, 10), "PC DC CPU+dGPU exact remainder");
        Expect(dcBoth.OtherSystemLabel == "屏幕与主板", "PC DC CPU+dGPU label");

        // DC with dGPU only
        var dcGpuOnly = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.GenericWindowsPc,
            PhysicalCableAttached = false,
            BatteryNetW = -25,
            DiscreteGpu = new(true, "NVIDIA dGPU", false, 10, 50, null, null, 8, "NVML")
        });
        Expect(Approx(dcGpuOnly.OtherSystemW, 15) && dcGpuOnly.OtherSystemLabel == "CPU/屏幕/主板", "PC DC dGPU-only remainder & label");

        // DC with no sub-sensors
        var dcNone = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.GenericWindowsPc,
            PhysicalCableAttached = false,
            BatteryNetW = -18
        });
        Expect(Approx(dcNone.OtherSystemW, 18) && dcNone.OtherSystemLabel == "整机负载", "PC DC no-sensor label");

        // DC with sleeping RTD3 dGPU ignores stale PowerW
        var dcSleep = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.LenovoOem,
            PhysicalCableAttached = false,
            BatteryNetW = -14,
            DiscreteGpu = new(true, "NVIDIA dGPU", true, 99, null, null, null, null, "PnP D3cold")
        });
        Expect(Approx(dcSleep.DiscreteGpuW, 0) && Approx(dcSleep.OtherSystemW, 14), "PC DC sleeping RTD3 dGPU = 0W");

        // AC partial metered sum (no fabricated wall/other watts)
        var ac = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.LenovoOem,
            PhysicalCableAttached = true,
            BatteryNetW = 20,
            Soc = new(PackageSmcW: 15),
            DiscreteGpu = new(true, "NVIDIA dGPU", false, 25, 62, null, null, 0, "NVML")
        });
        Expect(ac.IsPartialAcMetered && Approx(ac.AdapterInW, 60) && Approx(ac.OtherSystemW, 0) && ac.Edges.Count == 3, "PC AC partial metered sum");

        // AC full bypass with zero metered rails
        var acEmpty = SankeyGraphBuilder.Build(new PowerSnapshot
        {
            PlatformKind = WindowsPlatformKind.GenericWindowsPc,
            PhysicalCableAttached = true,
            BatteryNetW = 0
        });
        Expect(acEmpty.IsPartialAcMetered && acEmpty.Edges.Count == 0 && Approx(acEmpty.TotalBusW, 0), "PC AC empty no fake watts");
    }

    private static void TestLenovoWireCodecs()
    {
        uint rawNormal = BinaryPrimitives.ReverseEndianness(1u << 17);
        uint rawRapid = BinaryPrimitives.ReverseEndianness((1u << 17) | (1u << 26));
        uint rawCons = BinaryPrimitives.ReverseEndianness(1u << 29);
        Expect(LenovoWindowsClient.DecodeBatteryChargeMode(rawNormal) == LenovoBatteryMode.Normal, "Lenovo Normal");
        Expect(LenovoWindowsClient.DecodeBatteryChargeMode(rawRapid) == LenovoBatteryMode.RapidCharge, "Lenovo RapidCharge");
        Expect(LenovoWindowsClient.DecodeBatteryChargeMode(rawCons) == LenovoBatteryMode.Conservation, "Lenovo Conservation");

        var rapidToCons = LenovoWindowsClient.EncodeBatteryChargeModeTransition(LenovoBatteryMode.RapidCharge, LenovoBatteryMode.Conservation);
        Expect(rapidToCons.Length == 2 && rapidToCons[0] == 0x8u && rapidToCons[1] == 0x3u, "Lenovo Rapid->Conservation mutual exclusion");
        var consToRapid = LenovoWindowsClient.EncodeBatteryChargeModeTransition(LenovoBatteryMode.Conservation, LenovoBatteryMode.RapidCharge);
        Expect(consToRapid.Length == 2 && consToRapid[0] == 0x5u && consToRapid[1] == 0x7u, "Lenovo Conservation->Rapid mutual exclusion");

        Expect(LenovoWindowsClient.DecodeFnLock(1u << 10) && !LenovoWindowsClient.DecodeFnLock(0), "Lenovo FnLock unreversed bit 10");

        uint usbOff = 0u;
        uint usbSleep = BinaryPrimitives.ReverseEndianness(1u << 31);
        uint usbAlways = BinaryPrimitives.ReverseEndianness((1u << 31) | (1u << 23));
        Expect(LenovoWindowsClient.DecodeAlwaysOnUsb(usbOff) == LenovoAlwaysOnUsbMode.Off, "Lenovo USB Off");
        Expect(LenovoWindowsClient.DecodeAlwaysOnUsb(usbSleep) == LenovoAlwaysOnUsbMode.OnWhenSleeping, "Lenovo USB Sleep");
        Expect(LenovoWindowsClient.DecodeAlwaysOnUsb(usbAlways) == LenovoAlwaysOnUsbMode.OnAlways, "Lenovo USB Always");

        var batInfo = new byte[84];
        BinaryPrimitives.WriteUInt16LittleEndian(batInfo.AsSpan(14, 2), 3052); // (3052 - 2731.6) / 10 = 32.04 C
        var tC = LenovoWindowsClient.DecodeBatteryTemperatureC(batInfo);
        Expect(tC.HasValue && Approx(tC.Value, 32.04, 0.01), "Lenovo battery temp offset 14");
        BinaryPrimitives.WriteUInt16LittleEndian(batInfo.AsSpan(14, 2), 0);
        Expect(LenovoWindowsClient.DecodeBatteryTemperatureC(batInfo) is null, "Lenovo battery temp rejects 0");
        BinaryPrimitives.WriteUInt16LittleEndian(batInfo.AsSpan(14, 2), 0xFFFF);
        Expect(LenovoWindowsClient.DecodeBatteryTemperatureC(batInfo) is null, "Lenovo battery temp rejects 0xFFFF");
    }

    private static void TestAsusWireCodecs()
    {
        var pkt = AsusWindowsClient.BuildAcpiPacket(AsusWindowsClient.MethodDevs, AsusWindowsClient.DevBatteryLimit, 80u);
        Expect(pkt.Length == 16, "ASUS packet 16 bytes");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(0, 4)) == AsusWindowsClient.MethodDevs, "ASUS DEVS");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(4, 4)) == 8u, "ASUS args len 8");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(8, 4)) == AsusWindowsClient.DevBatteryLimit, "ASUS BatteryLimit ID");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(12, 4)) == 80u, "ASUS limit 80");

        var dstsOut = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(dstsOut, 65536 + 2);
        Expect(AsusWindowsClient.DecodeDstsInt(dstsOut) == 2, "ASUS DSTS strips 65536 flag");
    }

    private static void TestThinkPadWireCodecs()
    {
        var getPkt = ThinkPadWindowsClient.BuildGetPacket();
        Expect(getPkt.Length == 4 && getPkt[0] == 1 && getPkt[1] == 0, "ThinkPad get packet");
        Expect(ThinkPadWindowsClient.EncodeStopRaw(100) == 0 && ThinkPadWindowsClient.EncodeStopRaw(80) == 80, "ThinkPad stop encode");
        Expect(ThinkPadWindowsClient.EncodeStartRaw(75, 80) == 74 && ThinkPadWindowsClient.EncodeStartRaw(75, 100) == 0, "ThinkPad start encode");
        Expect(ThinkPadWindowsClient.DecodeStopPercent(new byte[] { 0 }) == 100 && ThinkPadWindowsClient.DecodeStopPercent(new byte[] { 80 }) == 80, "ThinkPad stop decode");
        Expect(ThinkPadWindowsClient.DecodeStartPercent(new byte[] { 74 }) == 75 && ThinkPadWindowsClient.DecodeStartPercent(new byte[] { 0 }) == 0, "ThinkPad start decode");
    }

    private static void TestDellHelpers()
    {
        Expect(DellWindowsClient.FormatCustomChargeValue(75, 80) == "Custom:75-80", "Dell custom format");
        Expect(DellWindowsClient.FormatCustomChargeValue(79, 80) == "Custom:75-80", "Dell min 5% gap");
        var parsed = DellWindowsClient.ParseChargeConfig("Custom:65-80");
        Expect(parsed.Mode == "Custom" && parsed.Start == 65 && parsed.Stop == 80, "Dell custom parse");
        var std = DellWindowsClient.ParseChargeConfig("Standard");
        Expect(std.Mode == "Standard" && std.Start is null && std.Stop is null, "Dell standard parse");
    }

    private static void TestAcerHelpers()
    {
        var st1 = AcerWindowsClient.ParseHealthStatus(0x01, new byte[] { 0x01 });
        Expect(st1.ChargeLimitSupported && st1.ChargeLimitEnabled, "Acer 80% supported & enabled");
        var st2 = AcerWindowsClient.ParseHealthStatus(0x02, new byte[] { 0x00 });
        Expect(!st2.ChargeLimitSupported && !st2.ChargeLimitEnabled, "Acer unsupported");
    }

    private static void TestFrameworkWireCodecs()
    {
        var cmd = FrameworkWindowsClient.BuildChargeLimitCommand(FrameworkWindowsClient.ModeSet, 80, 0);
        Expect(cmd.Length == FrameworkWindowsClient.CommandStructBytes, "Framework cmd 276B");
        Expect(BinaryPrimitives.ReadUInt32LittleEndian(cmd.AsSpan(4, 4)) == FrameworkWindowsClient.EcCmdChargeLimitControl, "Framework cmd 0x3E03");
        Expect(cmd[20] == FrameworkWindowsClient.ModeSet && cmd[21] == 80 && cmd[22] == 0, "Framework cmd payload");

        var resp = new byte[FrameworkWindowsClient.CommandStructBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(16, 4), 0u);
        resp[20] = 85;
        resp[21] = 20;
        var parsed = FrameworkWindowsClient.ParseGetChargeLimitResponse(resp);
        Expect(parsed.HasValue && parsed.Value.MaxPercent == 85 && parsed.Value.MinPercent == 20, "Framework response parse");
    }

    private static void TestAmdPmLogParser()
    {
        var buf = new byte[4 + AmdGpuClient.AdlMaxSensors * 8];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), buf.Length);
        void SetSensor(int id, int val)
        {
            int o = 4 + id * 8;
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o + 4, 4), val);
        }
        SetSensor(73, 42); // BOARD_POWER
        SetSensor(8, 58);  // TEMPERATURE_EDGE
        SetSensor(14, 1850); // FAN_RPM

        var sample = AmdGpuClient.ParsePmLogSensors(buf);
        Expect(sample is not null && Approx(sample.PowerW ?? 0, 42) && Approx(sample.TempC ?? 0, 58) && Approx(sample.FanRpm ?? 0, 1850), "AMD PMLog parse");
    }

    private static void TestEmiRaplParser()
    {
        var ch1 = System.Text.Encoding.Unicode.GetBytes("RAPL_Package0_PKG\0");
        var ch2 = System.Text.Encoding.Unicode.GetBytes("RAPL_Package0_PP1\0");
        var meta = new byte[68 + 6 + ch1.Length + 6 + ch2.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(66, 2), 2);
        int off = 68;
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(off, 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off + 4, 2), (ushort)ch1.Length);
        ch1.CopyTo(meta, off + 6);
        off += 6 + ch1.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(off, 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off + 4, 2), (ushort)ch2.Length);
        ch2.CopyTo(meta, off + 6);

        var names = WindowsEmiRaplClient.ParseV2ChannelNames(meta);
        Expect(names.Length == 2 && names[0] == "RAPL_Package0_PKG" && names[1] == "RAPL_Package0_PP1", "EMI V2 channel names");

        // 10 W * 1 s = 10/3600 Wh = 2,777,777,778 pWh over 10,000,000 ticks (100ns)
        var w = WindowsEmiRaplClient.ComputeWattsFromDelta(0UL, 0UL, 2_777_777_778UL, 10_000_000UL);
        Expect(w.HasValue && Approx(w.Value, 10.0, 0.01), "EMI delta -> 10.0W");
        Expect(WindowsEmiRaplClient.ComputeWattsFromDelta(500UL, 10_000_000UL, 100UL, 20_000_000UL) is null, "EMI wrap returns null");
    }

    private static void TestHWiNfoParser()
    {
        var bad = new byte[44];
        Expect(WindowsSensorBridge.ParseHWiNfoBuffer(bad) is null, "HWiNFO rejects bad magic");

        const uint sensorSize = 264;
        const uint entrySize = 316;
        const uint sensorOff = 44;
        const uint entryOff = sensorOff + sensorSize * 2;
        var buf = new byte[entryOff + entrySize * 4];

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), WindowsSensorBridge.HWiNfoMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), sensorOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), sensorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), entryOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), entrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 4u);

        System.Text.Encoding.UTF8.GetBytes("CPU [#0]: Intel Core Ultra 7").CopyTo(buf, (int)sensorOff + 8);
        System.Text.Encoding.UTF8.GetBytes("GPU [#0]: NVIDIA GeForce RTX 5070").CopyTo(buf, (int)(sensorOff + sensorSize) + 8);

        void WriteEntry(uint idx, uint type, uint sensorIdx, string label, double val)
        {
            int o = (int)(entryOff + idx * entrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o, 4), type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o + 4, 4), sensorIdx);
            System.Text.Encoding.UTF8.GetBytes(label).CopyTo(buf, o + 12);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(o + 284, 8), BitConverter.DoubleToInt64Bits(val));
        }

        WriteEntry(0, 5u, 0u, "CPU Package Power", 24.5);
        WriteEntry(1, 5u, 1u, "GPU Power", 18.2);
        WriteEntry(2, 1u, 0u, "CPU Package", 61.0);
        WriteEntry(3, 3u, 0u, "Fan 1", 2400.0);

        var parsed = WindowsSensorBridge.ParseHWiNfoBuffer(buf);
        Expect(parsed is not null, "HWiNFO parses valid buffer");
        Expect(parsed!.CpuPackageW.HasValue && Approx(parsed.CpuPackageW.Value, 24.5), "HWiNFO CPU Package Power");
        Expect(parsed.DgpuW.HasValue && Approx(parsed.DgpuW.Value, 18.2), "HWiNFO dGPU Power");
        Expect(parsed.CpuTempC.HasValue && Approx(parsed.CpuTempC.Value, 61.0), "HWiNFO CPU temp");
        Expect(parsed.Fans.Count == 1 && Approx(parsed.Fans[0].ActualRpm, 2400.0), "HWiNFO Fan RPM");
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
        Expect(t1.MagSafeLed == 3, "HeatPaused uses amber LED (3), not green (2)");

        // Safety regressions: low-battery floor, manual force discharge floor, unplugged/heat calibration gating, manualTopUp+autoDischarge
        var fdLow = ChargeDecisionEngine.Decide(new(cfg, 10, 30, true, ManualForceDischarge: true));
        Expect(!fdLow.InhibitCharge && !fdLow.InhibitAdapter && fdLow.ClearManualForceDischarge, "Force discharge exits at <=10%");
        var fd15 = ChargeDecisionEngine.Decide(new(cfg, 15, 30, true, ManualForceDischarge: true));
        Expect(!fd15.InhibitCharge && !fd15.InhibitAdapter && fd15.ClearManualForceDischarge, "Force discharge exits at 15% floor");
        var calUnplugged = ChargeDecisionEngine.Decide(new(cfg, 50, 30, false, CalibrationStage: CalibrationStage.DischargeToLow));
        Expect(!calUnplugged.InhibitCharge && !calUnplugged.InhibitAdapter && !calUnplugged.PreventSleep, "Unplugged calibration releases inhibit and sleep lock");
        var calHot = ChargeDecisionEngine.Decide(new(cfg, 50, 45.0, true, CalibrationStage: CalibrationStage.DischargeToLow));
        Expect(calHot.InhibitCharge && !calHot.InhibitAdapter && calHot.Action.Kind == ActivePowerKind.HeatPaused, "Overheated calibration pauses charging without discharging");

        var cfgAuto = new ChargePolicyConfig { Enabled = true, TargetLimit = 80, AutoDischargeAboveLimit = true };
        var top1 = ChargeDecisionEngine.Decide(new(cfgAuto, 100, 30, true, ManualTopUp: true));
        Expect(!top1.ClearManualTopUp, "ManualTopUp at 100% stays latched when AutoDischargeAboveLimit is on");
        var top2 = ChargeDecisionEngine.Decide(new(cfgAuto, 100, 30, true, ManualTopUp: !top1.ClearManualTopUp));
        Expect(!top2.InhibitAdapter, "Next tick after 100% top-up must not reverse-discharge");

        // Win32 BATTERY_INFORMATION offsets & BATTERY_WAIT_STATUS length
        var info = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(12, 4), 50000);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(16, 4), 48000);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(20, 4), 2000);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(32, 4), 123);
        var (des, full, cyc) = Win32BatteryBackend.ParseBatteryInformation(info);
        Expect(des == 50000 && full == 48000 && cyc == 123, "Win32 BATTERY_INFORMATION offsets 12/16/32");
        Expect(Win32BatteryBackend.BatteryWaitStatusBytes == 20, "Win32 BATTERY_WAIT_STATUS length 20");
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
        var baseDate = new DateTime(2026, 1, 1, 9, 0, 0);
        var yearFired = new HashSet<string>();
        var dailyRules = new[] { new ChargeScheduleRule { Id = "d1", Enabled = true, Hour = 9, Minute = 0, Weekdays = new() { 1, 2, 3, 4, 5, 6, 7 } } };
        for (int d = 0; d < 365; d++) ChargeDecisionEngine.MatchSchedules(dailyRules, baseDate.AddDays(d), yearFired);
        Expect(yearFired.Count == 1, "firedMinuteKeys pruned to current day");
    }
}
