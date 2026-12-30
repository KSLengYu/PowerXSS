using System.Buffers.Binary;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// ASUS ATKACPI (\\.\ATKACPI, IOCTL 0x0022240C) with WMI AsusAtkWmi_WMNB fallback.
/// Matches G-Helper verified DEVS / DSTS packet layout.
/// </summary>
public sealed class AsusWindowsClient : IDisposable
{
    public const uint ControlCode = 0x0022240Cu;
    public const uint MethodDsts = 0x53545344u; // "DSTS"
    public const uint MethodDevs = 0x53564544u; // "DEVS"

    public const uint DevBatteryLimit = 0x00120057u;
    public const uint DevPerformanceMode = 0x00120075u;
    public const uint DevCpuFan = 0x00110013u;
    public const uint DevGpuFan = 0x00110014u;

    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private SafeDeviceHandle _handle = new();
    private bool _wmiProbed;
    private bool _hasWmiFallback;
    private int? _lastLimitPercent;

    public bool IsConnected => OperatingSystem.IsWindows() && (!_handle.IsInvalid || _hasWmiFallback);

    public static byte[] BuildAcpiPacket(uint methodId, uint deviceId, uint status)
    {
        var packet = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), methodId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), 8u);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12, 4), status);
        return packet;
    }

    public static int DecodeDstsInt(ReadOnlySpan<byte> outBuf)
    {
        if (outBuf.Length < 4)
            return -1;
        int raw = BinaryPrimitives.ReadInt32LittleEndian(outBuf[..4]);
        return raw >= 65536 ? raw - 65536 : raw;
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (_handle.IsInvalid)
        {
            _handle = CreateFileW(@"\\.\ATKACPI", GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0x80u, IntPtr.Zero);
        }

        if (_handle.IsInvalid && !_wmiProbed)
        {
            _wmiProbed = true;
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB");
                using var results = searcher.Get();
                foreach (ManagementObject _ in results)
                {
                    _hasWmiFallback = true;
                    break;
                }
            }
            catch { _hasWmiFallback = false; }
        }

        return IsConnected;
    }

    public AsusOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        bool perfOk = false;
        var perfMode = AsusPerformanceMode.Balanced;
        if (!_handle.IsInvalid)
        {
            int rawPerf = DeviceGet(DevPerformanceMode);
            if (rawPerf is >= 0 and <= 2)
            {
                perfOk = true;
                perfMode = (AsusPerformanceMode)rawPerf;
            }
        }

        return new AsusOemTelemetry(
            Available: true,
            ChargeLimitPercent: _lastLimitPercent,
            PerfModeAvailable: perfOk,
            PerfMode: perfMode
        );
    }

    public IReadOnlyList<FanTelemetry> ReadFans()
    {
        if (!OperatingSystem.IsWindows() || _handle.IsInvalid)
            return Array.Empty<FanTelemetry>();

        var fans = new List<FanTelemetry>(2);
        var cpuRpm = NormalizeFanRpm(DeviceGet(DevCpuFan));
        if (cpuRpm.HasValue)
            fans.Add(new FanTelemetry(0, cpuRpm.Value, 0, 0, 0, 0xFF));

        var gpuRpm = NormalizeFanRpm(DeviceGet(DevGpuFan));
        if (gpuRpm.HasValue)
            fans.Add(new FanTelemetry(1, gpuRpm.Value, 0, 0, 0, 0xFF));

        return fans;
    }

    public (bool Ok, string Message) SetBatteryLimit(int percent)
    {
        if (!TryOpen())
            return (false, "未检测到 ASUS ATKACPI 接口");

        int clamped = Math.Clamp(percent, 40, 100);
        int ret = !_handle.IsInvalid
            ? DeviceSet(DevBatteryLimit, (uint)clamped)
            : DeviceSetWmi(DevBatteryLimit, clamped);

        if (ret == 1)
        {
            _lastLimitPercent = clamped;
            return (true, $"ASUS 充电上限已设为 {clamped}%");
        }
        return (false, $"ASUS 充电上限写入失败 (ret={ret})");
    }

    public (bool Ok, string Message) SetPerformanceMode(AsusPerformanceMode mode)
    {
        if (!TryOpen() || _handle.IsInvalid)
            return (false, "当前仅支持 ATKACPI 句柄切换性能模式");

        int ret = DeviceSet(DevPerformanceMode, (uint)mode);
        return ret == 1
            ? (true, $"ASUS 性能模式已设为 {mode}")
            : (false, $"ASUS 性能模式写入失败 (ret={ret})");
    }

    private int DeviceGet(uint deviceId)
    {
        var inBuf = BuildAcpiPacket(MethodDsts, deviceId, 0);
        var outBuf = new byte[16];
        if (!DeviceIoControl(_handle.DangerousGetHandle(), ControlCode,
                inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out _, IntPtr.Zero))
            return -1;
        return DecodeDstsInt(outBuf);
    }

    private int DeviceSet(uint deviceId, uint status)
    {
        var inBuf = BuildAcpiPacket(MethodDevs, deviceId, status);
        var outBuf = new byte[16];
        if (!DeviceIoControl(_handle.DangerousGetHandle(), ControlCode,
                inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out _, IntPtr.Zero))
            return -1;
        return BinaryPrimitives.ReadInt32LittleEndian(outBuf.AsSpan(0, 4));
    }

    private static int DeviceSetWmi(uint deviceId, int status)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters("DEVS");
                inParams["Device_ID"] = deviceId;
                inParams["Control_status"] = (uint)status;
                using var outParams = obj.InvokeMethod("DEVS", inParams, null);
                if (outParams?["result"] is not null)
                    return Convert.ToInt32(outParams["result"]);
            }
        }
        catch { }
        return -1;
    }

    private static double? NormalizeFanRpm(int raw)
    {
        if (raw <= 0 || raw > 15000)
            return null;
        return raw < 100 ? raw * 100.0 : raw;
    }

    public void Dispose()
    {
        if (!_handle.IsInvalid)
            _handle.Dispose();
        _handle = new SafeDeviceHandle();
    }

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
