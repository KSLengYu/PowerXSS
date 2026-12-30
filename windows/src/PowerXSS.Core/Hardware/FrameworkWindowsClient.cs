using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Framework Laptop Chrome EC driver (\\.\GLOBALROOT\Device\CrosEC) charge limit control.
/// Matches FrameworkComputer/framework-system windows.rs wire layout.
/// </summary>
public sealed class FrameworkWindowsClient : IDisposable
{
    public const uint IoctlCrosEcXcmd = 0x80ECE004u;
    public const uint EcCmdChargeLimitControl = 0x3E03u;

    public const byte ModeDisable = 0x01;
    public const byte ModeSet = 0x02;
    public const byte ModeGet = 0x08;

    public const int CommandStructBytes = 276; // 20B header + 256B data buffer
    private const int IoctlPayloadBytes = 268; // CommandStructBytes - 8 (EC request/response headers)

    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private SafeDeviceHandle _handle = new();

    public bool IsConnected => OperatingSystem.IsWindows() && !_handle.IsInvalid;

    public static byte[] BuildChargeLimitCommand(byte mode, byte maxPercent, byte minPercent)
    {
        var buf = new byte[CommandStructBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0u);                      // version = 0
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), EcCmdChargeLimitControl); // command = 0x3E03
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 3u);                      // outsize = 3
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 248u);                   // insize = 256 - 8
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 0xFFu);                  // result = 0xFF
        buf[20] = mode;
        buf[21] = maxPercent;
        buf[22] = minPercent;
        return buf;
    }

    public static (int MaxPercent, int MinPercent)? ParseGetChargeLimitResponse(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 22)
            return null;
        uint result = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(16, 4));
        if (result != 0)
            return null;
        return (buf[20], buf[21]);
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (IsConnected)
            return true;

        DisposeHandle();
        _handle = CreateFileW(@"\\.\GLOBALROOT\Device\CrosEC", GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);
        return IsConnected;
    }

    public FrameworkOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        var limits = GetChargeLimit();
        return new FrameworkOemTelemetry(
            Available: true,
            MinPercent: limits?.MinPercent,
            MaxPercent: limits?.MaxPercent
        );
    }

    public (int MaxPercent, int MinPercent)? GetChargeLimit()
    {
        if (!TryOpen())
            return null;

        var buf = BuildChargeLimitCommand(ModeGet, 0, 0);
        if (!DeviceIoControl(_handle.DangerousGetHandle(), IoctlCrosEcXcmd,
                buf, IoctlPayloadBytes, buf, IoctlPayloadBytes, out _, IntPtr.Zero))
            return null;

        return ParseGetChargeLimitResponse(buf);
    }

    public (bool Ok, string Message) SetChargeLimit(bool enabled, int maxPercent)
    {
        if (!TryOpen())
            return (false, "未检测到 Framework CrosEC 驱动");

        byte mode = enabled ? ModeSet : ModeDisable;
        byte maxVal = enabled ? (byte)Math.Clamp(maxPercent, 20, 100) : (byte)100;
        var buf = BuildChargeLimitCommand(mode, maxVal, 0);

        if (!DeviceIoControl(_handle.DangerousGetHandle(), IoctlCrosEcXcmd,
                buf, IoctlPayloadBytes, buf, IoctlPayloadBytes, out _, IntPtr.Zero))
            return (false, $"Framework CrosEC 写入失败 (err={Marshal.GetLastWin32Error()})");

        uint result = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
        if (result != 0)
            return (false, $"Framework EC 返回错误码 {result}");

        return enabled
            ? (true, $"Framework 充电上限已设为 {maxVal}%")
            : (true, "已关闭 Framework 充电上限");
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
