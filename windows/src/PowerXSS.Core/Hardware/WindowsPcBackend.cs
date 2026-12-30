using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Unified non-Apple Windows PC backend combining Win32 battery, OEM controls
/// (Lenovo EnergyDrv/WMI, ASUS ATKACPI), EMI RAPL, NVML dGPU (with RTD3 guard),
/// HWiNFO shared memory, LHM/OHM WMI, and ACPI thermal zones.
/// </summary>
public sealed class WindowsPcBackend : ISmcBackend
{
    private readonly Win32BatteryBackend _win32 = new();
    private readonly WindowsEmiRaplClient _emi = new();
    private readonly NvmlGpuClient _nvml = new();
    private readonly AmdGpuClient _amd = new();
    private readonly WindowsSensorBridge _sensors = new();
    private readonly LenovoWindowsClient _lenovo = new();
    private readonly ThinkPadWindowsClient _thinkPad = new();
    private readonly AsusWindowsClient _asus = new();
    private readonly DellWindowsClient _dell = new();
    private readonly AcerWindowsClient _acer = new();
    private readonly FrameworkWindowsClient _framework = new();

    private readonly DriverCapabilities _caps = new()
    {
        Kind = SmcDriverKind.Win32BatteryOnly,
        PlatformKind = WindowsPlatformKind.GenericWindowsPc,
        StatusNote = "使用 Windows 原生电池与可选传感器接口"
    };

    private bool _oemProbed;
    private WindowsPlatformKind _platform = WindowsPlatformKind.GenericWindowsPc;

    public bool IsConnected => OperatingSystem.IsWindows();
    public DriverCapabilities Capabilities => _caps;

    public bool TryOpenOrRefresh()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        _win32.TryOpenOrRefresh();

        if (!_oemProbed)
        {
            _oemProbed = true;
            if (_lenovo.TryOpen())
                _platform = WindowsPlatformKind.LenovoOem;
            else if (_thinkPad.TryOpen())
                _platform = WindowsPlatformKind.ThinkPadOem;
            else if (_asus.TryOpen())
                _platform = WindowsPlatformKind.AsusOem;
            else if (_framework.TryOpen())
                _platform = WindowsPlatformKind.FrameworkOem;
            else if (_dell.TryOpen())
                _platform = WindowsPlatformKind.DellOem;
            else if (_acer.TryOpen())
                _platform = WindowsPlatformKind.AcerOem;
            else
                _platform = WindowsPlatformKind.GenericWindowsPc;
        }

        _caps.PlatformKind = _platform;
        _caps.SessionUp = _win32.IsConnected
            || _lenovo.IsEnergyDrvConnected
            || _thinkPad.IsConnected
            || _asus.IsConnected
            || _framework.IsConnected
            || _dell.IsAvailable
            || _acer.IsAvailable;
        _caps.HasLenovoEnergyDrv = _lenovo.IsEnergyDrvConnected;
        _caps.HasLenovoSmartFan = _lenovo.HasSmartFan;
        _caps.SupportsLenovoExtreme = _lenovo.SupportsExtreme;
        _caps.SupportsLenovoCustom = _lenovo.SupportsCustom;
        _caps.HasThinkPadIbmPmDrv = _thinkPad.IsConnected;
        _caps.HasAsusAtkAcpi = _asus.IsConnected;
        _caps.HasFrameworkCrosEc = _framework.IsConnected;
        _caps.HasDellDcimBios = _dell.IsAvailable;
        _caps.HasAcerBatteryControl = _acer.IsAvailable;
        _caps.ReadOnlyHandle = (_platform == WindowsPlatformKind.LenovoOem && _lenovo.IsReadOnly)
            || (_platform == WindowsPlatformKind.ThinkPadOem && _thinkPad.IsReadOnly);
        return _win32.IsConnected || _platform != WindowsPlatformKind.GenericWindowsPc;
    }

    public PowerSnapshot? ReadSnapshot()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        TryOpenOrRefresh();
        var snap = _win32.ReadSnapshot() ?? new PowerSnapshot { Timestamp = DateTimeOffset.UtcNow };
        snap.PlatformKind = _platform;
        snap.AdapterInputW = 0; // Never fabricate AC wall input on PC

        var hwinfo = _sensors.ReadHWiNfo();
        var emi = _emi.ReadSample();
        var lhm = hwinfo is null ? _sensors.ReadLhmWmi() : null;
        var nvmlGpu = _nvml.ReadTelemetry();
        var amdGpu = nvmlGpu is null ? _amd.ReadTelemetry() : null;

        LenovoOemTelemetry? lenovoTel = null;
        LenovoSensorExtras? lenovoSensors = null;
        if (_platform == WindowsPlatformKind.LenovoOem)
        {
            lenovoTel = _lenovo.ReadTelemetry();
            lenovoSensors = _lenovo.ReadSensors();
            snap.LenovoOem = lenovoTel;
            if (snap.BatteryTempC <= 1 && lenovoTel?.BatteryTempC is > 1)
                snap.BatteryTempC = lenovoTel.BatteryTempC.Value;
        }
        else if (_platform == WindowsPlatformKind.ThinkPadOem)
        {
            snap.ThinkPadOem = _thinkPad.ReadTelemetry();
        }
        else if (_platform == WindowsPlatformKind.AsusOem)
        {
            snap.AsusOem = _asus.ReadTelemetry();
        }
        else if (_platform == WindowsPlatformKind.FrameworkOem)
        {
            snap.FrameworkOem = _framework.ReadTelemetry();
        }
        else if (_platform == WindowsPlatformKind.DellOem)
        {
            snap.DellOem = _dell.ReadTelemetry();
        }
        else if (_platform == WindowsPlatformKind.AcerOem)
        {
            snap.AcerOem = _acer.ReadTelemetry();
        }

        // CPU / iGPU power: HWiNFO -> EMI RAPL -> LHM WMI
        double pkgW = 0, coresW = 0, igpuW = 0, dramW = 0;
        if (hwinfo is not null && (hwinfo.CpuPackageW is > 0 || hwinfo.CpuCoresW is > 0))
        {
            pkgW = hwinfo.CpuPackageW ?? ((hwinfo.CpuCoresW ?? 0) + (hwinfo.IgpuW ?? 0));
            coresW = hwinfo.CpuCoresW ?? 0;
            igpuW = hwinfo.IgpuW ?? 0;
            dramW = hwinfo.DramW ?? 0;
            snap.CpuPowerSource = "HWiNFO";
        }
        else if (emi is not null && (emi.PackageW is > 0 || emi.CoresW is > 0))
        {
            pkgW = emi.PackageW ?? ((emi.CoresW ?? 0) + (emi.IgpuW ?? 0));
            coresW = emi.CoresW ?? 0;
            igpuW = emi.IgpuW ?? 0;
            dramW = emi.DramW ?? 0;
            snap.CpuPowerSource = "EMI RAPL";
        }
        else if (lhm is not null && (lhm.CpuPackageW is > 0 || lhm.CpuCoresW is > 0))
        {
            pkgW = lhm.CpuPackageW ?? ((lhm.CpuCoresW ?? 0) + (lhm.IgpuW ?? 0));
            coresW = lhm.CpuCoresW ?? 0;
            igpuW = lhm.IgpuW ?? 0;
            dramW = lhm.DramW ?? 0;
            snap.CpuPowerSource = lhm.Source;
        }
        else
        {
            snap.CpuPowerSource = "";
        }
        snap.Soc = new SoCPowerBreakdown(
            CpuTotalW: coresW,
            GpuW: igpuW,
            DramW: dramW,
            PackageSmcW: pkgW
        );

        // Discrete GPU: NVML -> AMD ADL2 (both with RTD3 D3cold guard) -> HWiNFO -> LHM WMI
        if (nvmlGpu is not null)
        {
            snap.DiscreteGpu = nvmlGpu;
        }
        else if (amdGpu is not null)
        {
            snap.DiscreteGpu = amdGpu;
        }
        else if (hwinfo?.DgpuW is > 0)
        {
            snap.DiscreteGpu = new DiscreteGpuTelemetry(
                true, "独立显卡", false, hwinfo.DgpuW.Value, hwinfo.GpuTempC, null, null, null, "HWiNFO");
        }
        else if (lhm?.DgpuW is > 0)
        {
            snap.DiscreteGpu = new DiscreteGpuTelemetry(
                true, "独立显卡", false, lhm.DgpuW.Value, lhm.GpuTempC, null, null, null, lhm.Source);
        }

        // Temperatures: HWiNFO -> Lenovo WMI -> LHM WMI -> NVML/AMD -> ACPI thermal zone
        snap.CpuTempC = hwinfo?.CpuTempC ?? lenovoSensors?.CpuTempC ?? lhm?.CpuTempC ?? _sensors.ReadAcpiThermalZoneTempC();
        snap.GpuTempC = nvmlGpu?.TempC ?? amdGpu?.TempC ?? hwinfo?.GpuTempC ?? lenovoSensors?.GpuTempC ?? lhm?.GpuTempC;

        // Fans: Lenovo WMI -> ASUS ATKACPI -> AMD ADL2 -> HWiNFO -> LHM WMI
        if (lenovoSensors?.Fans.Count > 0)
            snap.Fans = lenovoSensors.Fans.ToList();
        else if (_platform == WindowsPlatformKind.AsusOem)
        {
            var af = _asus.ReadFans();
            if (af.Count > 0) snap.Fans = af.ToList();
        }
        if (snap.Fans.Count == 0 && _amd.LastFanRpm is > 0)
            snap.Fans.Add(new FanTelemetry(0, _amd.LastFanRpm.Value, 0, 0, 0, 0xFF));
        if (snap.Fans.Count == 0 && hwinfo?.Fans.Count > 0)
            snap.Fans = hwinfo.Fans.ToList();
        else if (snap.Fans.Count == 0 && lhm?.Fans.Count > 0)
            snap.Fans = lhm.Fans.ToList();

        UpdateCapabilities(emi, hwinfo, lhm, nvmlGpu, amdGpu);
        return snap;
    }

    private void UpdateCapabilities(
        EmiRaplSample? emi,
        ExternalSensorSample? hwinfo,
        ExternalSensorSample? lhm,
        DiscreteGpuTelemetry? nvmlGpu,
        DiscreteGpuTelemetry? amdGpu)
    {
        _caps.HasEmiRapl = _emi.IsAvailable || emi is not null;
        _caps.HasNvmlGpu = _nvml.IsLibraryLoaded || _nvml.HasNvidiaDisplayAdapter || nvmlGpu is not null;
        _caps.HasAmdAdlGpu = _amd.IsLibraryLoaded || _amd.HasAmdDisplayAdapter || amdGpu is not null;
        _caps.HasHWiNfo = _sensors.HasHWiNfo || hwinfo is not null;
        _caps.HasLhmWmi = _sensors.HasLhmWmi || lhm is not null;
        _caps.HasLenovoEnergyDrv = _lenovo.IsEnergyDrvConnected;
        _caps.HasLenovoSmartFan = _lenovo.HasSmartFan;
        _caps.SupportsLenovoExtreme = _lenovo.SupportsExtreme;
        _caps.SupportsLenovoCustom = _lenovo.SupportsCustom;
        _caps.HasThinkPadIbmPmDrv = _thinkPad.IsConnected;
        _caps.HasAsusAtkAcpi = _asus.IsConnected;
        _caps.HasDellDcimBios = _dell.IsAvailable;
        _caps.HasAcerBatteryControl = _acer.IsAvailable;
        _caps.HasFrameworkCrosEc = _framework.IsConnected;

        var sources = new List<string> { "Win32" };
        if (_caps.HasHWiNfo) sources.Add("HWiNFO");
        if (_caps.HasEmiRapl) sources.Add("EMI");
        if (_caps.HasLhmWmi) sources.Add("LHM");
        if (_caps.HasNvmlGpu) sources.Add("NVML");
        if (_caps.HasAmdAdlGpu) sources.Add("ADL2");
        _caps.TelemetrySourceLabel = string.Join(" + ", sources);

        _caps.Kind = _platform switch
        {
            WindowsPlatformKind.LenovoOem => SmcDriverKind.LenovoEnergyDrv,
            WindowsPlatformKind.ThinkPadOem => SmcDriverKind.ThinkPadIbmPmDrv,
            WindowsPlatformKind.AsusOem => SmcDriverKind.AsusAtkAcpi,
            WindowsPlatformKind.FrameworkOem => SmcDriverKind.FrameworkCrosEc,
            WindowsPlatformKind.DellOem => SmcDriverKind.DellDcimBios,
            WindowsPlatformKind.AcerOem => SmcDriverKind.AcerBatteryControl,
            _ => (_caps.HasHWiNfo || _caps.HasEmiRapl || _caps.HasLhmWmi || _caps.HasNvmlGpu || _caps.HasAmdAdlGpu)
                ? SmcDriverKind.WindowsPcSensors
                : SmcDriverKind.Win32BatteryOnly
        };

        _caps.StatusNote = _platform switch
        {
            WindowsPlatformKind.LenovoOem => _lenovo.IsReadOnly
                ? "检测到联想 EnergyDrv（当前只读，管理员运行可切换养护/快充/USB）"
                : $"联想 EnergyDrv 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            WindowsPlatformKind.ThinkPadOem => _thinkPad.IsReadOnly
                ? "检测到 ThinkPad IBMPmDrv（当前只读，管理员运行可写起停充阈值）"
                : $"ThinkPad IBMPmDrv 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            WindowsPlatformKind.AsusOem => $"华硕 ATKACPI 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            WindowsPlatformKind.FrameworkOem => $"Framework CrosEC 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            WindowsPlatformKind.DellOem => $"Dell BIOS/CCTK 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            WindowsPlatformKind.AcerOem => $"Acer BatteryControl 已就绪（遥测源：{_caps.TelemetrySourceLabel}）",
            _ => $"通用 PC 模式（遥测源：{_caps.TelemetrySourceLabel}；无通用厂商限充接口，可开启 HWiNFO 共享内存获取 CPU 瓦数）"
        };
    }

    public (bool Ok, string Message) SetLenovoBatteryMode(LenovoBatteryMode mode) => _lenovo.SetBatteryMode(mode);
    public (bool Ok, string Message) SetLenovoAlwaysOnUsb(LenovoAlwaysOnUsbMode mode) => _lenovo.SetAlwaysOnUsb(mode);
    public (bool Ok, string Message) SetLenovoFnLock(bool enabled) => _lenovo.SetFnLock(enabled);
    public (bool Ok, string Message) SetLenovoSmartFanMode(int rawMode) => _lenovo.SetSmartFanMode(rawMode);
    public (bool Ok, string Message) SetThinkPadThresholds(int startPercent, int stopPercent) => _thinkPad.SetThresholds(startPercent, stopPercent);
    public (bool Ok, string Message) SetAsusChargeLimit(int percent) => _asus.SetBatteryLimit(percent);
    public (bool Ok, string Message) SetAsusPerformanceMode(AsusPerformanceMode mode) => _asus.SetPerformanceMode(mode);
    public (bool Ok, string Message) SetDellChargeLimit(bool enabled, int startPercent, int stopPercent) => _dell.SetChargeLimit(enabled, startPercent, stopPercent);
    public (bool Ok, string Message) SetAcerChargeLimit(bool enabled) => _acer.SetChargeLimit(enabled);
    public (bool Ok, string Message) SetFrameworkChargeLimit(bool enabled, int maxPercent) => _framework.SetChargeLimit(enabled, maxPercent);

    public SmcWriteOutcome SetChargeLimitFn7(int percent) => new(false, true, null, "PC 后端不使用 FN7");
    public SmcWriteOutcome SetChargeInhibit(bool inhibit) => new(false, true, null, "PC 后端不使用 CHTE");
    public SmcWriteOutcome SetAdapterInhibit(bool inhibit) => new(false, true, null, "PC 后端不使用 CHIE");
    public SmcWriteOutcome SetMagSafeLed(byte mode) => new(false, true, null, "PC 后端不使用 ACLC");

    public void Dispose()
    {
        _win32.Dispose();
        _emi.Dispose();
        _nvml.Dispose();
        _amd.Dispose();
        _lenovo.Dispose();
        _thinkPad.Dispose();
        _asus.Dispose();
        _framework.Dispose();
    }
}
