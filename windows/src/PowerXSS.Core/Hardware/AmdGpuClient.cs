using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed record AmdPmLogSample(double? PowerW, double? TempC, double? FanRpm);

/// <summary>
/// Dynamic atiadlxx.dll (AMD ADL2) reader guarded by a zero-wake PnP DEVPKEY_Device_PowerData RTD3 check.
/// </summary>
public sealed class AmdGpuClient : IDisposable
{
    public const int AdlMaxSensors = 256;
    public const int AdlMaxPath = 256;
    private const int AdlOk = 0;
    private const int AmdVendorId = 0x1002;
    private const uint CmGetIdListFilterEnumerator = 0x00000001u;
    private const uint CmGetIdListFilterPresent = 0x00000100u;

    private static readonly DevPropKey DevKeyDeviceDesc = new()
    {
        FmtId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        Pid = 2u
    };

    private static readonly DevPropKey DevKeyDeviceClass = new()
    {
        FmtId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        Pid = 9u
    };

    private static readonly DevPropKey DevKeyDevicePowerData = new()
    {
        FmtId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        Pid = 32u
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string Udid;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string PnpString;
        public int OsDisplayIndex;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlAllocDelegate(int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlCreateFn(AdlAllocDelegate alloc, int connectedOnly, ref IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlDestroyFn(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterNumberOfAdaptersGetFn(IntPtr context, ref int numAdapters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterAdapterInfoGetFn(IntPtr context, IntPtr infoArray, int inputSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2NewQueryPmLogDataGetFn(IntPtr context, int adapterIndex, byte[] pmLogOutput);

    // Rooted callback delegate so GC never collects it while atiadlxx.dll holds the pointer.
    private readonly AdlAllocDelegate _allocCallback = Marshal.AllocHGlobal;
    private IntPtr _libHandle;
    private bool _loadAttempted;
    private IntPtr _context;
    private int? _adapterIndex;
    private string? _adapterName;
    private DateTimeOffset _lastPnpScan = DateTimeOffset.MinValue;
    private uint? _cachedGpuDevInst;
    private string? _cachedGpuName;

    private Adl2MainControlCreateFn? _create;
    private Adl2MainControlDestroyFn? _destroy;
    private Adl2AdapterNumberOfAdaptersGetFn? _getCount;
    private Adl2AdapterAdapterInfoGetFn? _getInfo;
    private Adl2NewQueryPmLogDataGetFn? _queryPmLog;

    public bool IsLibraryLoaded => _libHandle != IntPtr.Zero;
    public bool HasAmdDisplayAdapter => _cachedGpuDevInst.HasValue;
    public double? LastFanRpm { get; private set; }

    public static AmdPmLogSample? ParsePmLogSensors(ReadOnlySpan<byte> buf)
    {
        // ADLPMLogDataOutput: int size (4B) + ADLSingleSensorData[256] (8B each: int supported, int value)
        if (buf.Length < 4 + AdlMaxSensors * 8)
            return null;

        static int? ReadSensor(ReadOnlySpan<byte> data, int id)
        {
            if (id < 0 || id >= AdlMaxSensors) return null;
            int off = 4 + id * 8;
            int supported = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(off, 4));
            if (supported == 0) return null;
            return BinaryPrimitives.ReadInt32LittleEndian(data.Slice(off + 4, 4));
        }

        // Priority: BOARD_POWER(73) -> ASIC_POWER(23) -> GFX_POWER(30) -> SOC_POWER(17)
        double? powerW = null;
        foreach (int id in new[] { 73, 23, 30, 17 })
        {
            var raw = ReadSensor(buf, id);
            if (raw is > 0 and < 1000)
            {
                powerW = raw.Value;
                break;
            }
        }

        // Priority: EDGE(8) -> GFX(28) -> HOTSPOT(27)
        double? tempC = null;
        foreach (int id in new[] { 8, 28, 27 })
        {
            var raw = ReadSensor(buf, id);
            if (raw is > 5 and < 130)
            {
                tempC = raw.Value;
                break;
            }
        }

        double? fanRpm = null;
        var rawFan = ReadSensor(buf, 14);
        if (rawFan is > 50 and < 15000)
            fanRpm = rawFan.Value;

        if (powerW is null && tempC is null && fanRpm is null)
            return null;

        return new AmdPmLogSample(powerW, tempC, fanRpm);
    }

    public DiscreteGpuTelemetry? ReadTelemetry()
    {
        LastFanRpm = null;
        if (!OperatingSystem.IsWindows())
            return null;

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastPnpScan) >= TimeSpan.FromSeconds(20))
        {
            RefreshAmdPnpNode();
            _lastPnpScan = now;
        }

        if (!_cachedGpuDevInst.HasValue)
            return null;

        // Zero-wake RTD3 guard before touching atiadlxx.dll
        var powerState = ReadDevicePowerState(_cachedGpuDevInst.Value);
        if (powerState is >= 2)
        {
            return new DiscreteGpuTelemetry(
                Present: true,
                Name: _cachedGpuName ?? "AMD Radeon",
                IsSleepingRtd3: true,
                PowerW: 0,
                TempC: null,
                VramUsedMb: null,
                VramTotalMb: null,
                PState: null,
                Source: "PnP D3cold"
            );
        }

        if (!EnsureAdlInitialized() || _adapterIndex is not int idx || _queryPmLog is null)
            return null;

        var buf = new byte[4 + AdlMaxSensors * 8];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), buf.Length);
        if (_queryPmLog(_context, idx, buf) != AdlOk)
            return null;

        var parsed = ParsePmLogSensors(buf);
        if (parsed is null)
            return null;

        LastFanRpm = parsed.FanRpm;
        return new DiscreteGpuTelemetry(
            Present: true,
            Name: _adapterName ?? _cachedGpuName ?? "AMD Radeon",
            IsSleepingRtd3: false,
            PowerW: parsed.PowerW ?? 0,
            TempC: parsed.TempC,
            VramUsedMb: null,
            VramTotalMb: null,
            PState: null,
            Source: "ADL2"
        );
    }

    private void RefreshAmdPnpNode()
    {
        _cachedGpuDevInst = null;
        _cachedGpuName = null;

        try
        {
            uint flags = CmGetIdListFilterEnumerator | CmGetIdListFilterPresent;
            if (CM_Get_Device_ID_List_SizeW(out var len, "PCI", flags) != 0 || len <= 1)
                return;

            var buf = new char[len];
            if (CM_Get_Device_ID_ListW("PCI", buf, len, flags) != 0)
                return;

            int start = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] != '\0') continue;
                if (i == start) break;

                var id = new string(buf, start, i - start);
                start = i + 1;

                if (!id.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (CM_Locate_DevNodeW(out var devInst, id, 0) != 0)
                    continue;
                var cls = ReadDevNodeString(devInst, DevKeyDeviceClass);
                if (!string.Equals(cls, "Display", StringComparison.OrdinalIgnoreCase))
                    continue;

                var desc = ReadDevNodeString(devInst, DevKeyDeviceDesc) ?? "AMD Radeon";
                // Prefer discrete Radeon RX/Pro over integrated Radeon Graphics when multiple exist
                if (_cachedGpuDevInst is null || desc.Contains("RX", StringComparison.OrdinalIgnoreCase))
                {
                    _cachedGpuDevInst = devInst;
                    _cachedGpuName = desc;
                }
            }
        }
        catch { }
    }

    private bool EnsureAdlInitialized()
    {
        if (_context != IntPtr.Zero && _adapterIndex.HasValue)
            return true;
        if (_loadAttempted && _libHandle == IntPtr.Zero)
            return false;

        if (_libHandle == IntPtr.Zero)
        {
            _loadAttempted = true;
            var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out _libHandle)
                && !NativeLibrary.TryLoad(Path.Combine(sysRoot, "atiadlxx.dll"), out _libHandle))
                return false;

            _create = GetFn<Adl2MainControlCreateFn>("ADL2_Main_Control_Create");
            _destroy = GetFn<Adl2MainControlDestroyFn>("ADL2_Main_Control_Destroy");
            _getCount = GetFn<Adl2AdapterNumberOfAdaptersGetFn>("ADL2_Adapter_NumberOfAdapters_Get");
            _getInfo = GetFn<Adl2AdapterAdapterInfoGetFn>("ADL2_Adapter_AdapterInfo_Get");
            _queryPmLog = GetFn<Adl2NewQueryPmLogDataGetFn>("ADL2_New_QueryPMLogData_Get");

            if (_create is null || _getCount is null || _getInfo is null || _queryPmLog is null)
            {
                NativeLibrary.Free(_libHandle);
                _libHandle = IntPtr.Zero;
                return false;
            }
        }

        if (_context == IntPtr.Zero)
        {
            if (_create!(_allocCallback, 1, ref _context) != AdlOk || _context == IntPtr.Zero)
                return false;
        }

        int count = 0;
        if (_getCount!(_context, ref count) != AdlOk || count <= 0)
            return false;

        int elemSize = Marshal.SizeOf<AdlAdapterInfo>();
        int totalSize = elemSize * count;
        var ptr = Marshal.AllocHGlobal(totalSize);
        try
        {
            if (_getInfo!(_context, ptr, totalSize) != AdlOk)
                return false;

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<AdlAdapterInfo>(IntPtr.Add(ptr, i * elemSize));
                if (info.VendorId != AmdVendorId || info.Exist == 0)
                    continue;
                if (_adapterIndex is null || (info.AdapterName?.Contains("RX", StringComparison.OrdinalIgnoreCase) == true))
                {
                    _adapterIndex = info.AdapterIndex;
                    _adapterName = string.IsNullOrWhiteSpace(info.AdapterName) ? _cachedGpuName : info.AdapterName.Trim();
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        return _adapterIndex.HasValue;
    }

    private static uint? ReadDevicePowerState(uint devInst)
    {
        var key = DevKeyDevicePowerData;
        var buf = new byte[56];
        uint size = (uint)buf.Length;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0) != 0 || size < 8)
            return null;
        return BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
    }

    private static string? ReadDevNodeString(uint devInst, DevPropKey key)
    {
        uint size = 0;
        var k = key;
        CM_Get_DevNode_PropertyW(devInst, ref k, out _, Array.Empty<byte>(), ref size, 0);
        if (size is < 2 or > 1024) return null;
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != 0) return null;
        return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0').Trim();
    }

    private T? GetFn<T>(string export) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_libHandle, export, out var addr))
            return null;
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    public void Dispose()
    {
        if (_context != IntPtr.Zero && _destroy is not null)
        {
            try { _destroy(_context); } catch { }
            _context = IntPtr.Zero;
        }
        if (_libHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_libHandle); } catch { }
            _libHandle = IntPtr.Zero;
        }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, uint bufferLen, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(
        uint devInst, ref DevPropKey propertyKey, out uint propertyType,
        byte[] propertyBuffer, ref uint propertyBufferSize, uint flags);
}
