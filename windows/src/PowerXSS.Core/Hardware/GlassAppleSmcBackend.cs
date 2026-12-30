using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class GlassAppleSmcBackend : ISmcBackend
{
    private const uint GenericRead = 0x80000000u;
    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private const int ErrInvalidFunction = 1;
    private const int ErrAccessDenied = 5;
    private const int ErrBadCommand = 22;
    private const int ErrNotSupported = 50;
    private const int ErrInvalidParameter = 87;

    private readonly object _handleLock = new();
    private SafeDeviceHandle _handle = new();
    private bool _v4ProbeDone;
    private readonly DriverCapabilities _caps = new();

    public bool IsConnected
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            lock (_handleLock) return !_handle.IsInvalid && !_handle.IsClosed;
        }
    }
    public DriverCapabilities Capabilities => _caps;

    public bool TryOpenOrRefresh()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (IsConnected)
            return true;

        DisposeHandle();
        var path = FindInterfacePath();
        if (path is null)
        {
            _caps.Kind = SmcDriverKind.None;
            _caps.SessionUp = false;
            _caps.StatusNote = "未找到 GUID_DEVINTERFACE_APPLE_SMC（AppleSmcGpio 未加载）";
            return false;
        }

        _handle = CreateFileW(path, GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);
        _caps.ReadOnlyHandle = false;
        if (_handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrAccessDenied)
            {
                _handle = CreateFileW(path, GenericRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);
                if (!_handle.IsInvalid)
                    _caps.ReadOnlyHandle = true;
            }
            if (_handle.IsInvalid)
            {
                err = Marshal.GetLastWin32Error();
                _caps.Kind = SmcDriverKind.None;
                _caps.SessionUp = false;
                _caps.StatusNote = $"无法打开 AppleSmcGpio 设备 (Win32 err={err})";
                return false;
            }
        }

        ProbeCapabilities();
        return true;
    }

    private void ProbeCapabilities()
    {
        var statusIn = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnGetStatus);
        if (Call(statusIn, out var statusOut, out _))
        {
            var hdr = GlassSmcWireCodec.ParseHeader(statusOut);
            _caps.SessionUp = hdr.SessionUp;
        }

        if (ReadKey("#KEY", 4, out var keyBytes))
            _caps.KeyCount = GlassSmcWireCodec.DecodeKeyCountBigEndian(keyBytes);

        _caps.HasChTe = KeyExists("CHTE");
        _caps.HasChIe = KeyExists("CHIE");
        _caps.HasAcLc = KeyExists("ACLC");
        _caps.HasChWa = KeyExists("CHWA");
        _caps.HasChLs = KeyExists("CHLS");
        _caps.HasChLt = KeyExists("CHLT");
        _caps.HasCh0B = KeyExists("CH0B");
        _caps.HasCh0I = KeyExists("CH0I");
        _caps.HasPstr = KeyExists("PSTR");
        _caps.HasPdtr = KeyExists("PDTR");
        _caps.HasPhpc = KeyExists("PHPC");
        _caps.HasPdbr = KeyExists("PDBR");

        if (GetKeyInfo("BCF0", out var bcfSz, out _))
        {
            _caps.HasBcf0 = true;
            _caps.B0RmLittleEndian = bcfSz == 1;
        }
        else
        {
            _caps.HasBcf0 = false;
            _caps.B0RmLittleEndian = true;
        }

        if (ReadU8("FNum", out var fNum))
            _caps.FanCount = Math.Min(4, (int)fNum);

        _caps.SupportsFn7ChargeLimit = !_caps.ReadOnlyHandle && (_caps.HasChWa || _caps.HasChLs);
        _caps.Kind = _caps.SupportsV4WriteIoCtl
            ? SmcDriverKind.GlassAppleSmcV4
            : SmcDriverKind.GlassAppleSmcV3;

        if (!_v4ProbeDone)
        {
            if (_caps.ReadOnlyHandle)
                _caps.StatusNote = "当前为非管理员只读句柄，遥测正常；以管理员运行可启用写入控制";
            else
                _caps.StatusNote = _caps.HasChTe
                    ? "检测到 J316s CHTE/CHIE/ACLC 键；若限充失败请合入 driver-patch/applesmcgpio-powerxss-v4.patch"
                    : (_caps.SupportsFn7ChargeLimit ? "已启用 AppleSmcGpio FN7 (CHWA/CHLS) 限充" : "只读遥测模式");
        }
    }

    public PowerSnapshot? ReadSnapshot()
    {
        if (!IsConnected)
            return null;

        var snap = new PowerSnapshot
        {
            Timestamp = DateTimeOffset.UtcNow,
            B0RmLittleEndian = _caps.B0RmLittleEndian
        };

        if (ReadU8("BUIC", out var buic))
            snap.UiPercent = Math.Clamp((int)buic, 0, 100);

        if (GetKeyInfo("BRSC", out var brscSz, out _) && brscSz is 1 or 2 && ReadKey("BRSC", brscSz, out var brscBuf))
            snap.HardwarePercent = brscSz == 1 ? brscBuf[0] : BinaryPrimitives.ReadUInt16LittleEndian(brscBuf);
        else
            snap.HardwarePercent = snap.UiPercent;

        if (ReadU8("CHLT", out var chlt))
            snap.SystemNativeLimit = chlt;

        if (ReadU16("B0DC", out var b0dc)) snap.DesignCapacityMah = b0dc;
        if (ReadU16("B0FC", out var b0fc)) snap.RawMaxMah = b0fc;
        if (ReadU16("B0RM", out var b0rmRaw))
        {
            Span<byte> tmp = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, b0rmRaw);
            snap.RawCurrentMah = GlassSmcWireCodec.DecodeB0Rm(tmp, _caps.B0RmLittleEndian);
            if (snap.RawMaxMah > 0 && snap.HardwarePercent <= 0)
                snap.HardwarePercent = (double)snap.RawCurrentMah / snap.RawMaxMah * 100.0;
        }
        if (ReadU16("B0AV", out var b0av)) snap.BatteryVoltageV = b0av / 1000.0;
        if (ReadS16("B0AC", out var b0ac)) snap.BatteryCurrentA = b0ac / 1000.0;
        if (ReadS32("B0AP", out var b0ap))
            snap.BatteryNetW = b0ap / 1000.0;
        else
            snap.BatteryNetW = snap.BatteryVoltageV * snap.BatteryCurrentA;

        if (ReadU16("B0CT", out var b0ct)) snap.CycleCount = b0ct;

        if (snap.BatteryNetW > 0.2 && ReadU16("B0TF", out var b0tf) && b0tf != 0xFFFF && b0tf > 0)
            snap.TimeRemainingMinutes = b0tf;
        else if (snap.BatteryNetW < -0.2 && ReadU16("B0TE", out var b0te) && b0te != 0xFFFF && b0te > 0)
            snap.TimeRemainingMinutes = b0te;

        if (ReadFloat("TB0T", out var tb0t) && tb0t is > 0 and < 120)
            snap.BatteryTempC = tb0t;
        else if (ReadU16("B0AT", out var b0at) && b0at > 2000)
            snap.BatteryTempC = (b0at - 2732) / 10.0;

        if (ReadFloat("TVD0", out var tvd0) && tvd0 is > 0 and < 130) snap.SocDieTempC = tvd0;
        if (ReadFloat("Tp00", out var tp00) && tp00 is > 0 and < 130) snap.CpuTempC = tp00;
        if (ReadFloat("Tf34", out var tf34) && tf34 is > 0 and < 130) snap.GpuTempC = tf34;
        if (ReadFloat("Ts0P", out var ts0p) && ts0p is > 0 and < 100) snap.SkinTempC = ts0p;

        bool acOnline = false;
        if (ReadU32("CHIS", out var chis)) acOnline = chis != 0;
        bool acWire = false;
        if (ReadU8("AC-W", out var acw)) acWire = acw != 0;
        snap.PhysicalCableAttached = acOnline || acWire;

        if (ReadU32("ACPW", out var acpw))
            snap.AdapterRatedWatts = (int)Math.Round(GlassSmcWireCodec.NormalizeAdapterWatts(acpw));

        if (ReadFloat("VD0R", out var vd0r) && vd0r is >= 0 and < 35) snap.AdapterVoltageV = vd0r;
        if (ReadFloat("ID0R", out var id0r) && id0r is >= 0 and < 15) snap.AdapterCurrentA = id0r;

        if (ReadFloat("PDTR", out var pdtr) && pdtr is >= 0 and < 300)
            snap.AdapterInputW = pdtr;
        else if (snap.AdapterVoltageV > 0 && snap.AdapterCurrentA > 0)
            snap.AdapterInputW = snap.AdapterVoltageV * snap.AdapterCurrentA;

        if (ReadFloat("PSTR", out var pstr) && pstr is > 0 and < 300)
            snap.SystemLoadW = pstr;
        else
            snap.SystemLoadW = Math.Max(0.2, snap.AdapterInputW - snap.BatteryNetW);

        if (ReadFloat("PDBR", out var pdbr) && pdbr is >= 0 and < 80)
            snap.DisplayW = pdbr;

        if (ReadFloat("PHPC", out var phpc) && phpc is >= 0 and < 200)
            snap.Soc = new SoCPowerBreakdown(PackageSmcW: phpc);

        for (int i = 0; i < _caps.FanCount; i++)
        {
            double ac = 0, mn = 0, mx = 0, tg = 0;
            byte md = 0xFF;
            if (ReadFloat($"F{i}Ac", out var fAc)) ac = fAc;
            if (ReadFloat($"F{i}Mn", out var fMn)) mn = fMn;
            if (ReadFloat($"F{i}Mx", out var fMx)) mx = fMx;
            if (ReadFloat($"F{i}Tg", out var fTg)) tg = fTg;
            if (ReadU8($"F{i}Md", out var fMd)) md = fMd;
            snap.Fans.Add(new FanTelemetry(i, ac, mn, mx, tg, md));
        }

        if (snap.BatteryVoltageV <= 0 && snap.UiPercent == 0 && !_caps.SessionUp)
        {
            DisposeHandle();
            return null;
        }
        return snap;
    }

    public SmcWriteOutcome SetChargeLimitFn7(int percent)
    {
        if (!IsConnected || _caps.ReadOnlyHandle)
            return new(false, true, null, "驱动未连接或当前为只读句柄");

        var clamped = (uint)Math.Clamp(percent, 0, 100);
        var input = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnSetChargeLimit, size: clamped);
        if (!Call(input, out var output, out var win32Err))
        {
            var unsupported = win32Err is ErrInvalidFunction or ErrNotSupported or ErrBadCommand;
            return new(false, unsupported, null, $"FN7 SET_CHARGE_LIMIT 失败 (err={win32Err})");
        }
        var hdr = GlassSmcWireCodec.ParseHeader(output);
        int applied = hdr.Size == 4 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(36, 4)) : (int)clamped;
        _caps.LastFn7AppliedPercent = applied;
        return new(true, false, applied, $"FN7 已应用限充 {applied}%");
    }

    public SmcWriteOutcome SetChargeInhibit(bool inhibit) =>
        CallV4Write(GlassSmcWireCodec.FnSetChargeInhibit, inhibit ? 1u : 0u, "FN9 CHTE");

    public SmcWriteOutcome SetAdapterInhibit(bool inhibit) =>
        CallV4Write(GlassSmcWireCodec.FnSetAdapterInhibit, inhibit ? 1u : 0u, "FN10 CHIE");

    public SmcWriteOutcome SetMagSafeLed(byte mode) =>
        CallV4Write(GlassSmcWireCodec.FnSetMagSafeLed, mode, "FN11 ACLC");

    private SmcWriteOutcome CallV4Write(uint function, uint value, string label)
    {
        if (!IsConnected || _caps.ReadOnlyHandle)
            return new(false, true, null, "驱动未连接或当前为只读句柄");

        var input = GlassSmcWireCodec.BuildInput(function, size: value);
        if (!Call(input, out var output, out var win32Err))
        {
            var unsupported = win32Err is ErrInvalidFunction or ErrNotSupported or ErrBadCommand or ErrInvalidParameter;
            if (unsupported)
            {
                _v4ProbeDone = true;
                _caps.SupportsV4WriteIoCtl = false;
                _caps.Kind = SmcDriverKind.GlassAppleSmcV3;
                _caps.StatusNote = "当前 AppleSmcGpio 为 0.7.9.0，未包含 FN9/10/11 (CHTE/CHIE/ACLC) 补丁";
            }
            return new(false, unsupported, null, $"{label} 失败 (err={win32Err})");
        }

        _v4ProbeDone = true;
        _caps.SupportsV4WriteIoCtl = true;
        _caps.Kind = SmcDriverKind.GlassAppleSmcV4;
        var hdr = GlassSmcWireCodec.ParseHeader(output);
        int applied = hdr.Size == 4 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(36, 4)) : (int)value;
        return new(true, false, applied, $"{label} -> {applied}");
    }

    private bool KeyExists(string key) => GetKeyInfo(key, out _, out _);

    private bool GetKeyInfo(string key, out int size, out string type)
    {
        size = 0;
        type = "";
        var input = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnGetKeyInfo, key: key);
        if (!Call(input, out var output, out _))
            return false;
        var hdr = GlassSmcWireCodec.ParseHeader(output);
        if (!hdr.SessionUp || hdr.KeySize is 0 or > GlassSmcWireCodec.MaxReadBytes)
            return false;
        size = (int)hdr.KeySize;
        type = hdr.KeyTypeCode;
        return true;
    }

    private bool ReadKey(string key, int size, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (size is < 1 or > GlassSmcWireCodec.MaxReadBytes)
            return false;
        var input = GlassSmcWireCodec.BuildInput(GlassSmcWireCodec.FnReadKey, key: key, size: (uint)size);
        if (!Call(input, out var output, out _))
            return false;
        var hdr = GlassSmcWireCodec.ParseHeader(output);
        if (!hdr.SessionUp || hdr.Size == 0)
            return false;
        var take = Math.Min(size, (int)hdr.Size);
        data = new byte[take];
        Array.Copy(output, 36, data, 0, take);
        return data.Length == size;
    }

    private bool ReadFloat(string key, out float value)
    {
        value = 0;
        if (!ReadKey(key, 4, out var d)) return false;
        value = BinaryPrimitives.ReadSingleLittleEndian(d);
        return float.IsFinite(value);
    }

    private bool ReadU8(string key, out byte value)
    {
        value = 0;
        if (!ReadKey(key, 1, out var d)) return false;
        value = d[0];
        return true;
    }

    private bool ReadU16(string key, out ushort value)
    {
        value = 0;
        if (!ReadKey(key, 2, out var d)) return false;
        value = BinaryPrimitives.ReadUInt16LittleEndian(d);
        return true;
    }

    private bool ReadS16(string key, out short value)
    {
        value = 0;
        if (!ReadKey(key, 2, out var d)) return false;
        value = BinaryPrimitives.ReadInt16LittleEndian(d);
        return true;
    }

    private bool ReadU32(string key, out uint value)
    {
        value = 0;
        if (!ReadKey(key, 4, out var d)) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(d);
        return true;
    }

    private bool ReadS32(string key, out int value)
    {
        value = 0;
        if (!ReadKey(key, 4, out var d)) return false;
        value = BinaryPrimitives.ReadInt32LittleEndian(d);
        return true;
    }

    private bool Call(byte[] input, out byte[] output, out int lastError)
    {
        output = new byte[GlassSmcWireCodec.DiagOutSize];
        lastError = 0;
        lock (_handleLock)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
            {
                lastError = 6;
                return false;
            }
            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                bool ok = DeviceIoControl(
                    _handle.DangerousGetHandle(),
                    GlassSmcWireCodec.DiagIoctl,
                    input,
                    (uint)input.Length,
                    output,
                    (uint)output.Length,
                    out _,
                    IntPtr.Zero);
                if (!ok)
                    lastError = Marshal.GetLastWin32Error();
                return ok;
            }
            catch (ObjectDisposedException)
            {
                lastError = 6;
                return false;
            }
            finally
            {
                if (added) _handle.DangerousRelease();
            }
        }
    }

    private static string? FindInterfacePath()
    {
        var guid = GlassSmcWireCodec.AppleSmcInterfaceGuid;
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
        lock (_handleLock)
        {
            if (!_handle.IsInvalid)
                _handle.Dispose();
            _handle = new SafeDeviceHandle();
        }
    }

    public void Dispose() => DisposeHandle();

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
