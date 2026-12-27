using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class Win32BatteryBackend : ISmcBackend
{
    private static readonly Guid GuidDeviceBattery = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

    private const uint IoctlBatteryQueryTag = 0x00294040u;
    private const uint IoctlBatteryQueryInformation = 0x00294044u;
    private const uint IoctlBatteryQueryStatus = 0x0029404Cu;

    private const uint BatteryInformationLevel = 0u;
    private const uint BatteryTemperatureLevel = 2u;

    private const uint BatteryPowerOnLine = 0x00000001u;
    private const uint BatteryDischarging = 0x00000002u;
    private const uint BatteryCharging = 0x00000004u;

    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private readonly DriverCapabilities _caps = new()
    {
        Kind = SmcDriverKind.Win32BatteryOnly,
        StatusNote = "使用 Windows 原生电池接口（只读，不含分流与硬件限充）"
    };

    private SafeDeviceHandle _handle = new();

    public bool IsConnected => OperatingSystem.IsWindows() && !_handle.IsInvalid;
    public DriverCapabilities Capabilities => _caps;

    public bool TryOpenOrRefresh()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (IsConnected)
            return true;

        DisposeHandle();
        var path = FindFirstBatteryPath();
        if (path is null)
        {
            _caps.SessionUp = false;
            _caps.StatusNote = "未检测到 Windows 电池设备";
            return false;
        }

        _handle = CreateFileW(path, GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);
        if (_handle.IsInvalid)
            _handle = CreateFileW(path, 0x80000000u, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);

        _caps.SessionUp = !_handle.IsInvalid;
        _caps.Kind = SmcDriverKind.Win32BatteryOnly;
        return !_handle.IsInvalid;
    }

    public PowerSnapshot? ReadSnapshot()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var snap = new PowerSnapshot { Timestamp = DateTimeOffset.UtcNow };
        if (GetSystemPowerStatus(out var sps))
        {
            if (sps.BatteryLifePercent <= 100)
                snap.UiPercent = sps.BatteryLifePercent;
            snap.HardwarePercent = snap.UiPercent;
            snap.PhysicalCableAttached = sps.AcLineStatus == 1;
            if (sps.BatteryLifeTime != uint.MaxValue && sps.BatteryLifeTime > 60)
                snap.TimeRemainingMinutes = (int)(sps.BatteryLifeTime / 60);
        }

        if (!TryOpenOrRefresh())
            return snap;

        uint waitTimeout = 0;
        var tagBuf = new byte[4];
        if (!DeviceIoControl(_handle.DangerousGetHandle(), IoctlBatteryQueryTag,
                BitConverter.GetBytes(waitTimeout), 4, tagBuf, 4, out _, IntPtr.Zero))
            return snap;

        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(tagBuf);
        if (tag == 0)
            return snap;

        var qInfo = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(qInfo.AsSpan(0, 4), tag);
        BinaryPrimitives.WriteUInt32LittleEndian(qInfo.AsSpan(4, 4), BatteryInformationLevel);
        var infoOut = new byte[48];
        if (DeviceIoControl(_handle.DangerousGetHandle(), IoctlBatteryQueryInformation,
                qInfo, (uint)qInfo.Length, infoOut, (uint)infoOut.Length, out _, IntPtr.Zero))
        {
            int designed = BinaryPrimitives.ReadInt32LittleEndian(infoOut.AsSpan(16, 4));
            int full = BinaryPrimitives.ReadInt32LittleEndian(infoOut.AsSpan(20, 4));
            int cycles = BinaryPrimitives.ReadInt32LittleEndian(infoOut.AsSpan(36, 4));
            if (designed > 0) snap.DesignCapacityMah = designed;
            if (full > 0) snap.RawMaxMah = full;
            if (cycles >= 0) snap.CycleCount = cycles;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(qInfo.AsSpan(4, 4), BatteryTemperatureLevel);
        var tempOut = new byte[4];
        if (DeviceIoControl(_handle.DangerousGetHandle(), IoctlBatteryQueryInformation,
                qInfo, (uint)qInfo.Length, tempOut, 4, out _, IntPtr.Zero))
        {
            uint dk = BinaryPrimitives.ReadUInt32LittleEndian(tempOut);
            if (dk > 2000 && dk < 4000)
                snap.BatteryTempC = (dk - 2732) / 10.0;
        }

        var waitStatus = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(waitStatus.AsSpan(0, 4), tag);
        var statusOut = new byte[16];
        if (DeviceIoControl(_handle.DangerousGetHandle(), IoctlBatteryQueryStatus,
                waitStatus, (uint)waitStatus.Length, statusOut, (uint)statusOut.Length, out _, IntPtr.Zero))
        {
            uint powerState = BinaryPrimitives.ReadUInt32LittleEndian(statusOut.AsSpan(0, 4));
            uint capacity = BinaryPrimitives.ReadUInt32LittleEndian(statusOut.AsSpan(4, 4));
            uint voltageMv = BinaryPrimitives.ReadUInt32LittleEndian(statusOut.AsSpan(8, 4));
            int rateMw = BinaryPrimitives.ReadInt32LittleEndian(statusOut.AsSpan(12, 4));

            if (capacity != uint.MaxValue) snap.RawCurrentMah = (int)capacity;
            if (voltageMv != uint.MaxValue && voltageMv > 0) snap.BatteryVoltageV = voltageMv / 1000.0;
            if (rateMw != int.MinValue && rateMw != unchecked((int)0x80000000))
            {
                double w = rateMw / 1000.0;
                if ((powerState & BatteryDischarging) != 0 && w > 0) w = -w;
                if ((powerState & BatteryCharging) != 0 && w < 0) w = -w;
                snap.BatteryNetW = w;
                if (snap.BatteryVoltageV > 1.0)
                    snap.BatteryCurrentA = w / snap.BatteryVoltageV;
            }
            if ((powerState & BatteryPowerOnLine) != 0)
                snap.PhysicalCableAttached = true;

            if (snap.RawMaxMah > 0 && snap.RawCurrentMah > 0)
            {
                snap.HardwarePercent = Math.Clamp((double)snap.RawCurrentMah / snap.RawMaxMah * 100.0, 0, 100);
                if (snap.UiPercent == 0) snap.UiPercent = (int)Math.Round(snap.HardwarePercent);
            }

            if (!snap.PhysicalCableAttached && snap.BatteryNetW < 0)
                snap.SystemLoadW = Math.Max(0.2, -snap.BatteryNetW);
            else if (snap.PhysicalCableAttached)
                snap.AdapterInputW = Math.Max(0, snap.BatteryNetW);
        }

        if (snap.BatteryVoltageV > 5.0 && snap.DesignCapacityMah > 20000)
        {
            snap.DesignCapacityMah = (int)Math.Round(snap.DesignCapacityMah / snap.BatteryVoltageV);
            snap.RawMaxMah = (int)Math.Round(snap.RawMaxMah / snap.BatteryVoltageV);
            snap.RawCurrentMah = (int)Math.Round(snap.RawCurrentMah / snap.BatteryVoltageV);
        }

        return snap;
    }

    public SmcWriteOutcome SetChargeLimitFn7(int percent) => new(false, true, null, "Win32 回退模式不支持硬件限充");
    public SmcWriteOutcome SetChargeInhibit(bool inhibit) => new(false, true, null, "Win32 回退模式不支持 CHTE");
    public SmcWriteOutcome SetAdapterInhibit(bool inhibit) => new(false, true, null, "Win32 回退模式不支持 CHIE");
    public SmcWriteOutcome SetMagSafeLed(byte mode) => new(false, true, null, "Win32 回退模式不支持 ACLC");

    private static string? FindFirstBatteryPath()
    {
        var guid = GuidDeviceBattery;
        if (CM_Get_Device_Interface_List_SizeW(out var len, ref guid, null, 0) != 0 || len <= 1)
            return null;
        var buffer = new char[len];
        if (CM_Get_Device_Interface_ListW(ref guid, null, buffer, len, 0) != 0)
            return null;
        var all = new string(buffer);
        var end = all.IndexOf('\0');
        return end > 0 ? all[..end] : null;
    }

    private void DisposeHandle()
    {
        if (!_handle.IsInvalid) _handle.Dispose();
        _handle = new SafeDeviceHandle();
    }

    public void Dispose() => DisposeHandle();

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(
        out uint len, ref Guid guid, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(
        ref Guid guid, string? deviceId, char[] buffer, uint bufferLen, uint flags);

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
