using System.Buffers.Binary;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed record LenovoSensorExtras(
    double? CpuTempC,
    double? GpuTempC,
    IReadOnlyList<FanTelemetry> Fans
);

/// <summary>
/// Lenovo EnergyDrv (\\.\EnergyDrv) + WMI (LENOVO_GAMEZONE_DATA / LENOVO_OTHER_METHOD / LENOVO_FAN_METHOD).
/// Matches verified Lenovo Legion Toolkit IOCTL contracts.
/// </summary>
public sealed class LenovoWindowsClient : IDisposable
{
    public const uint IoctlEnergySettings = 0x831020E8u;
    public const uint IoctlEnergyBatteryChargeMode = 0x831020F8u;
    public const uint IoctlEnergyBatteryInformation = 0x83102138u;

    private const uint FileReadData = 0x0001u;
    private const uint FileWriteData = 0x0002u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private const uint CapSupportedPowerModes = 0x00070000u;
    private const uint CapCpuFanSpeed = 0x04030001u;
    private const uint CapGpuFanSpeed = 0x04030002u;
    private const uint CapCpuTemp = 0x05040000u;
    private const uint CapGpuTemp = 0x05050000u;

    private SafeDeviceHandle _energyHandle = new();
    private bool _readOnly;
    private bool _wmiProbed;
    private bool _smartFanSupported;
    private bool _supportsExtreme;
    private bool _supportsCustom;
    private bool _otherMethodExists;
    private bool _fanMethodExists;
    private LenovoBatteryMode _lastBatteryMode = LenovoBatteryMode.Normal;

    public bool IsEnergyDrvConnected => OperatingSystem.IsWindows() && !_energyHandle.IsInvalid;
    public bool IsReadOnly => _readOnly;
    public bool HasSmartFan => _smartFanSupported;
    public bool SupportsExtreme => _supportsExtreme;
    public bool SupportsCustom => _supportsCustom;

    public static LenovoBatteryMode? DecodeBatteryChargeMode(uint raw)
    {
        uint rev = BinaryPrimitives.ReverseEndianness(raw);
        if ((rev & (1u << 17)) != 0)
            return (rev & (1u << 26)) != 0 ? LenovoBatteryMode.RapidCharge : LenovoBatteryMode.Normal;
        if ((rev & (1u << 29)) != 0)
            return LenovoBatteryMode.Conservation;
        return null;
    }

    public static uint[] EncodeBatteryChargeModeTransition(LenovoBatteryMode current, LenovoBatteryMode target) =>
        target switch
        {
            LenovoBatteryMode.Conservation => current == LenovoBatteryMode.RapidCharge ? new[] { 0x8u, 0x3u } : new[] { 0x3u },
            LenovoBatteryMode.Normal => current == LenovoBatteryMode.Conservation ? new[] { 0x5u } : new[] { 0x8u },
            LenovoBatteryMode.RapidCharge => current == LenovoBatteryMode.Conservation ? new[] { 0x5u, 0x7u } : new[] { 0x7u },
            _ => Array.Empty<uint>()
        };

    public static bool DecodeFnLock(uint raw) => (raw & (1u << 10)) != 0;

    public static LenovoAlwaysOnUsbMode DecodeAlwaysOnUsb(uint raw)
    {
        uint rev = BinaryPrimitives.ReverseEndianness(raw);
        if ((rev & (1u << 31)) != 0)
            return (rev & (1u << 23)) != 0 ? LenovoAlwaysOnUsbMode.OnAlways : LenovoAlwaysOnUsbMode.OnWhenSleeping;
        return LenovoAlwaysOnUsbMode.Off;
    }

    public static double? DecodeBatteryTemperatureC(ReadOnlySpan<byte> buf)
    {
        // LENOVO_BATTERY_INFORMATION: 13B padding + ushort Temperature (offset 13..15 in Pack=1, offset 14 with Sequential alignment)
        if (buf.Length < 16)
            return null;

        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(14, 2));
        if (raw is 0 or ushort.MaxValue)
            return null;

        double c = (raw - 2731.6) / 10.0;
        return c is > 0 and < 100 ? c : null;
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!IsEnergyDrvConnected)
        {
            DisposeHandle();
            _energyHandle = CreateFileW(@"\\.\EnergyDrv", FileReadData | FileWriteData, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0x80u, IntPtr.Zero);
            _readOnly = false;
            if (_energyHandle.IsInvalid)
            {
                _energyHandle = CreateFileW(@"\\.\EnergyDrv", FileReadData, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0x80u, IntPtr.Zero);
                if (!_energyHandle.IsInvalid)
                    _readOnly = true;
            }
        }

        if (!_wmiProbed)
        {
            ProbeWmi();
            _wmiProbed = true;
        }

        return IsEnergyDrvConnected || _smartFanSupported;
    }

    public LenovoOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        var batMode = _lastBatteryMode;
        if (IsEnergyDrvConnected && SendIoctl(IoctlEnergyBatteryChargeMode, 0xFFu, out var batRaw))
        {
            var decoded = DecodeBatteryChargeMode(batRaw);
            if (decoded.HasValue)
            {
                batMode = decoded.Value;
                _lastBatteryMode = decoded.Value;
            }
        }

        var usb = LenovoAlwaysOnUsbMode.Off;
        bool fnLock = false;
        if (IsEnergyDrvConnected && SendIoctl(IoctlEnergySettings, 0x2u, out var settingsRaw))
        {
            usb = DecodeAlwaysOnUsb(settingsRaw);
            fnLock = DecodeFnLock(settingsRaw);
        }

        double? batTemp = IsEnergyDrvConnected ? ReadLenovoBatteryTempC() : null;
        int rawFanMode = _smartFanSupported ? (ReadSmartFanMode() ?? 0) : 0;

        if (rawFanMode == (int)LenovoSmartFanMode.Extreme) _supportsExtreme = true;
        if (rawFanMode == (int)LenovoSmartFanMode.Custom) _supportsCustom = true;

        return new LenovoOemTelemetry(
            Available: IsEnergyDrvConnected || _smartFanSupported,
            BatteryMode: batMode,
            AlwaysOnUsb: usb,
            FnLock: fnLock,
            SmartFanAvailable: _smartFanSupported,
            SmartFanRawMode: rawFanMode,
            SupportsExtreme: _supportsExtreme,
            SupportsCustom: _supportsCustom,
            BatteryTempC: batTemp
        );
    }

    public LenovoSensorExtras ReadSensors()
    {
        if (!OperatingSystem.IsWindows())
            return new(null, null, Array.Empty<FanTelemetry>());

        double? cpuTemp = null, gpuTemp = null;
        var fans = new List<FanTelemetry>();

        if (_otherMethodExists)
        {
            var ct = CallOtherGetFeature(CapCpuTemp);
            if (ct is > 5 and < 130) cpuTemp = ct;
            var gt = CallOtherGetFeature(CapGpuTemp);
            if (gt is > 5 and < 130) gpuTemp = gt;
            var cf = CallOtherGetFeature(CapCpuFanSpeed);
            if (cf is > 0 and < 15000) fans.Add(new FanTelemetry(0, cf.Value, 0, 0, 0, 0xFF));
            var gf = CallOtherGetFeature(CapGpuFanSpeed);
            if (gf is > 0 and < 15000) fans.Add(new FanTelemetry(1, gf.Value, 0, 0, 0, 0xFF));
        }

        if (_fanMethodExists && fans.Count == 0)
        {
            foreach (var fid in new[] { 0, 1 })
            {
                var rpm = CallFanMethodInt("Fan_GetCurrentFanSpeed", "FanID", fid, "CurrentFanSpeed");
                if (rpm is > 0 and < 15000)
                    fans.Add(new FanTelemetry(fid, rpm.Value, 0, 0, 0, 0xFF));
            }
            if (cpuTemp is null)
            {
                var t = CallFanMethodInt("Fan_GetCurrentSensorTemperature", "SensorID", 3, "CurrentSensorTemperature");
                if (t is > 5 and < 130) cpuTemp = t;
            }
            if (gpuTemp is null)
            {
                var t = CallFanMethodInt("Fan_GetCurrentSensorTemperature", "SensorID", 4, "CurrentSensorTemperature");
                if (t is > 5 and < 130) gpuTemp = t;
            }
        }

        return new LenovoSensorExtras(cpuTemp, gpuTemp, fans);
    }

    public (bool Ok, string Message) SetBatteryMode(LenovoBatteryMode target)
    {
        if (!TryOpen() || !IsEnergyDrvConnected)
            return (false, "未找到联想 EnergyDrv 接口");
        if (_readOnly)
            return (false, "EnergyDrv 句柄为只读（请以管理员运行 PowerXSS）");

        var current = _lastBatteryMode;
        if (SendIoctl(IoctlEnergyBatteryChargeMode, 0xFFu, out var raw))
            current = DecodeBatteryChargeMode(raw) ?? current;

        foreach (var cmd in EncodeBatteryChargeModeTransition(current, target))
        {
            if (!SendIoctl(IoctlEnergyBatteryChargeMode, cmd, out _))
                return (false, $"EnergyDrv 写入失败 (cmd=0x{cmd:X}, err={Marshal.GetLastWin32Error()})");
        }
        _lastBatteryMode = target;
        return (true, $"已切换为 {target}");
    }

    public (bool Ok, string Message) SetAlwaysOnUsb(LenovoAlwaysOnUsbMode mode)
    {
        if (!TryOpen() || !IsEnergyDrvConnected || _readOnly)
            return (false, _readOnly ? "需要管理员权限写入 EnergyDrv" : "未找到 EnergyDrv");

        uint[] cmds = mode switch
        {
            LenovoAlwaysOnUsbMode.Off => new[] { 0xBu, 0x12u },
            LenovoAlwaysOnUsbMode.OnWhenSleeping => new[] { 0xAu, 0x12u },
            LenovoAlwaysOnUsbMode.OnAlways => new[] { 0xAu, 0x13u },
            _ => Array.Empty<uint>()
        };
        foreach (var c in cmds)
        {
            if (!SendIoctl(IoctlEnergySettings, c, out _))
                return (false, $"关机 USB 写入失败 (err={Marshal.GetLastWin32Error()})");
        }
        return (true, "已更新关机 USB 供电");
    }

    public (bool Ok, string Message) SetFnLock(bool enabled)
    {
        if (!TryOpen() || !IsEnergyDrvConnected || _readOnly)
            return (false, _readOnly ? "需要管理员权限写入 EnergyDrv" : "未找到 EnergyDrv");

        uint cmd = enabled ? 0xEu : 0xFu;
        return SendIoctl(IoctlEnergySettings, cmd, out _)
            ? (true, enabled ? "Fn 锁定已开启" : "Fn 锁定已关闭")
            : (false, $"Fn 锁定写入失败 (err={Marshal.GetLastWin32Error()})");
    }

    public (bool Ok, string Message) SetSmartFanMode(int rawMode)
    {
        if (!OperatingSystem.IsWindows() || !_smartFanSupported)
            return (false, "当前机型不支持 LENOVO_GAMEZONE_DATA SmartFan");

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_GAMEZONE_DATA");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters("SetSmartFanMode");
                inParams["Data"] = (uint)rawMode;
                obj.InvokeMethod("SetSmartFanMode", inParams, null);
                return (true, $"EC 性能模式已设为 {rawMode}");
            }
            return (false, "未找到 LENOVO_GAMEZONE_DATA 实例");
        }
        catch (Exception ex)
        {
            return (false, $"EC 模式切换失败：{ex.Message}");
        }
    }

    private void ProbeWmi()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_GAMEZONE_DATA");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var outParams = obj.InvokeMethod("IsSupportSmartFan", null, null);
                var val = outParams?["Data"];
                _smartFanSupported = val is not null && Convert.ToInt32(val) > 0;
                break;
            }
        }
        catch
        {
            _smartFanSupported = false;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_OTHER_METHOD");
            using var results = searcher.Get();
            foreach (ManagementObject _ in results)
            {
                _otherMethodExists = true;
                break;
            }
        }
        catch { _otherMethodExists = false; }

        if (_otherMethodExists)
        {
            var mask = CallOtherGetFeature(CapSupportedPowerModes);
            if (mask.HasValue)
            {
                if ((mask.Value & (1 << 3)) != 0 || (mask.Value & (1 << 8)) != 0)
                    _supportsExtreme = true;
                if ((mask.Value & (1 << 4)) != 0 || (mask.Value & 0xF0) != 0)
                    _supportsCustom = true;
            }
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_FAN_METHOD");
            using var results = searcher.Get();
            foreach (ManagementObject _ in results)
            {
                _fanMethodExists = true;
                break;
            }
        }
        catch { _fanMethodExists = false; }
    }

    private int? ReadSmartFanMode()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_GAMEZONE_DATA");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var outParams = obj.InvokeMethod("GetSmartFanMode", null, null);
                if (outParams?["Data"] is not null)
                    return Convert.ToInt32(outParams["Data"]);
            }
        }
        catch { }
        return null;
    }

    private int? CallOtherGetFeature(uint id)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_OTHER_METHOD");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters("GetFeatureValue");
                inParams["IDs"] = (int)id;
                using var outParams = obj.InvokeMethod("GetFeatureValue", inParams, null);
                if (outParams?["Value"] is not null)
                    return Convert.ToInt32(outParams["Value"]);
            }
        }
        catch { }
        return null;
    }

    private int? CallFanMethodInt(string methodName, string argName, int argVal, string outName)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_FAN_METHOD");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters(methodName);
                inParams[argName] = argVal;
                using var outParams = obj.InvokeMethod(methodName, inParams, null);
                if (outParams?[outName] is not null)
                    return Convert.ToInt32(outParams[outName]);
            }
        }
        catch { }
        return null;
    }

    private double? ReadLenovoBatteryTempC()
    {
        var outBuf = new byte[84];
        for (uint idx = 0; idx < 3; idx++)
        {
            var inBuf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(inBuf, idx);
            if (!DeviceIoControl(_energyHandle.DangerousGetHandle(), IoctlEnergyBatteryInformation,
                    inBuf, 4, outBuf, (uint)outBuf.Length, out var ret, IntPtr.Zero) || ret < 16)
                continue;
            var t = DecodeBatteryTemperatureC(outBuf);
            if (t.HasValue)
                return t;
        }
        return null;
    }

    private bool SendIoctl(uint code, uint inValue, out uint outValue)
    {
        outValue = 0;
        if (_energyHandle.IsInvalid) return false;
        var inBuf = new byte[4];
        var outBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(inBuf, inValue);
        if (!DeviceIoControl(_energyHandle.DangerousGetHandle(), code,
                inBuf, 4, outBuf, 4, out _, IntPtr.Zero))
            return false;
        outValue = BinaryPrimitives.ReadUInt32LittleEndian(outBuf);
        return true;
    }

    private void DisposeHandle()
    {
        if (!_energyHandle.IsInvalid)
            _energyHandle.Dispose();
        _energyHandle = new SafeDeviceHandle();
    }

    public void Dispose() => DisposeHandle();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeDeviceHandle CreateFileW(
        string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr handle, uint code, byte[] input, uint inputLen,
        byte[] output, uint outputLen, out uint returned, IntPtr overlapped);

    private sealed class SafeDeviceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeDeviceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
