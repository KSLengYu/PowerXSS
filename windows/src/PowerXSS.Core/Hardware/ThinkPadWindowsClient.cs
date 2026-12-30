using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Lenovo ThinkPad power management driver (\\.\IBMPmDrv) dual-threshold battery control.
/// </summary>
public sealed class ThinkPadWindowsClient : IDisposable
{
    public const uint IoctlGetStart = 0x0022262Cu;
    public const uint IoctlSetStart = 0x00222630u;
    public const uint IoctlGetStop = 0x00222634u;
    public const uint IoctlSetStop = 0x00222638u;
    public const byte DefaultBatteryId = 0x01;

    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private SafeDeviceHandle _handle = new();
    private bool _readOnly;

    public bool IsConnected => OperatingSystem.IsWindows() && !_handle.IsInvalid;
    public bool IsReadOnly => _readOnly;

    public static byte[] BuildGetPacket(byte batteryId = DefaultBatteryId) =>
        new byte[] { batteryId, 0, 0, 0 };

    public static byte[] BuildSetPacket(byte rawValue, byte batteryId = DefaultBatteryId) =>
        new byte[] { rawValue, batteryId, 0, 0 };

    public static int DecodeStopPercent(ReadOnlySpan<byte> outBuf)
    {
        if (outBuf.Length < 1) return 100;
        byte v = outBuf[0];
        return v == 0 ? 100 : Math.Clamp((int)v, 1, 100);
    }

    public static int DecodeStartPercent(ReadOnlySpan<byte> outBuf)
    {
        if (outBuf.Length < 1) return 0;
        byte v = outBuf[0];
        return v == 0 ? 0 : Math.Clamp(v + 1, 1, 100);
    }

    public static byte EncodeStopRaw(int stopPercent) =>
        stopPercent >= 100 ? (byte)0 : (byte)Math.Clamp(stopPercent, 40, 99);

    public static byte EncodeStartRaw(int startPercent, int stopPercent)
    {
        if (stopPercent >= 100 || startPercent <= 0)
            return 0;
        int clampedStop = Math.Clamp(stopPercent, 40, 99);
        int s = Math.Clamp(startPercent, 35, Math.Max(35, clampedStop - 5));
        return (byte)(s - 1);
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (IsConnected)
            return true;

        DisposeHandle();
        _handle = CreateFileW(@"\\.\IBMPmDrv", GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0x80u, IntPtr.Zero);
        _readOnly = false;
        if (_handle.IsInvalid)
        {
            _handle = CreateFileW(@"\\.\IBMPmDrv", 0x80000000u, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0x80u, IntPtr.Zero);
            if (!_handle.IsInvalid)
                _readOnly = true;
        }
        return IsConnected;
    }

    public ThinkPadOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        int? startPct = null;
        int? stopPct = null;
        var getIn = BuildGetPacket(DefaultBatteryId);
        var outBuf = new byte[4];

        if (DeviceIoControl(_handle.DangerousGetHandle(), IoctlGetStart, getIn, 4, outBuf, 4, out var ret, IntPtr.Zero) && ret >= 1)
            startPct = DecodeStartPercent(outBuf);
        if (DeviceIoControl(_handle.DangerousGetHandle(), IoctlGetStop, getIn, 4, outBuf, 4, out ret, IntPtr.Zero) && ret >= 1)
            stopPct = DecodeStopPercent(outBuf);

        return new ThinkPadOemTelemetry(
            Available: true,
            StartThresholdPercent: startPct,
            StopThresholdPercent: stopPct
        );
    }

    public (bool Ok, string Message) SetThresholds(int startPercent, int stopPercent)
    {
        if (!TryOpen())
            return (false, "未检测到 ThinkPad IBMPmDrv 驱动");
        if (_readOnly)
            return (false, "IBMPmDrv 句柄为只读（请以管理员运行 PowerXSS）");

        byte stopRaw = EncodeStopRaw(stopPercent);
        byte startRaw = EncodeStartRaw(startPercent, stopPercent);
        var outBuf = new byte[4];

        // Set stop threshold first, then start threshold.
        if (!DeviceIoControl(_handle.DangerousGetHandle(), IoctlSetStop, BuildSetPacket(stopRaw), 4, outBuf, 4, out _, IntPtr.Zero))
            return (false, $"ThinkPad 停充阈值写入失败 (err={Marshal.GetLastWin32Error()})");
        if (!DeviceIoControl(_handle.DangerousGetHandle(), IoctlSetStart, BuildSetPacket(startRaw), 4, outBuf, 4, out _, IntPtr.Zero))
            return (false, $"ThinkPad 起充阈值写入失败 (err={Marshal.GetLastWin32Error()})");

        return stopPercent >= 100
            ? (true, "已关闭 ThinkPad 充电阈值限制")
            : (true, $"ThinkPad 阈值已设为 {Math.Max(35, startRaw + 1)}–{stopRaw}%");
    }

    private void DisposeHandle()
    {
        if (!_handle.IsInvalid) _handle.Dispose();
        _handle = new SafeDeviceHandle();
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
