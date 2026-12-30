using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Dynamic nvml.dll reader guarded by a zero-wake PnP DEVPKEY_Device_PowerData RTD3 check.
/// </summary>
public sealed class NvmlGpuClient : IDisposable
{
    private const uint CmGetIdListFilterEnumerator = 0x00000001u;
    private const uint CmGetIdListFilterPresent = 0x00000100u;
    private const int NvmlSuccess = 0;
    private const int NvmlTemperatureGpu = 0;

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
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitV2Fn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCountV2Fn(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexV2Fn(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetNameFn(IntPtr device, byte[] name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageFn(IntPtr device, out uint powerMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureFn(IntPtr device, int sensorType, out uint tempC);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMemoryInfoFn(IntPtr device, out NvmlMemory memory);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerStateFn(IntPtr device, out int pState);

    private IntPtr _libHandle;
    private bool _loadAttempted;
    private bool _nvmlInitialized;
    private DateTimeOffset _lastPnpScan = DateTimeOffset.MinValue;
    private uint? _cachedGpuDevInst;
    private string? _cachedGpuName;

    private NvmlInitV2Fn? _init;
    private NvmlShutdownFn? _shutdown;
    private NvmlDeviceGetCountV2Fn? _getCount;
    private NvmlDeviceGetHandleByIndexV2Fn? _getHandle;
    private NvmlDeviceGetNameFn? _getName;
    private NvmlDeviceGetPowerUsageFn? _getPower;
    private NvmlDeviceGetTemperatureFn? _getTemp;
    private NvmlDeviceGetMemoryInfoFn? _getMem;
    private NvmlDeviceGetPowerStateFn? _getPState;

    public bool IsLibraryLoaded => _libHandle != IntPtr.Zero;
    public bool HasNvidiaDisplayAdapter => _cachedGpuDevInst.HasValue;

    public DiscreteGpuTelemetry? ReadTelemetry()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastPnpScan) >= TimeSpan.FromSeconds(20))
        {
            RefreshNvidiaPnpNode();
            _lastPnpScan = now;
        }

        // Zero-wake RTD3 guard: never call nvmlInit_v2 / nvmlDeviceGetPowerUsage while dGPU is in D1-D3.
        if (_cachedGpuDevInst is uint devInst)
        {
            var powerState = ReadDevicePowerState(devInst);
            if (powerState is >= 2)
            {
                return new DiscreteGpuTelemetry(
                    Present: true,
                    Name: _cachedGpuName ?? "NVIDIA dGPU",
                    IsSleepingRtd3: true,
                    PowerW: 0,
                    TempC: null,
                    VramUsedMb: null,
                    VramTotalMb: null,
                    PState: null,
                    Source: "PnP D3cold"
                );
            }
        }

        if (!EnsureNvmlLoaded())
        {
            if (_cachedGpuDevInst.HasValue)
            {
                return new DiscreteGpuTelemetry(
                    Present: true,
                    Name: _cachedGpuName ?? "NVIDIA dGPU",
                    IsSleepingRtd3: false,
                    PowerW: 0,
                    TempC: null,
                    VramUsedMb: null,
                    VramTotalMb: null,
                    PState: null,
                    Source: "PnP (无 NVML)"
                );
            }
            return null;
        }

        if (!_nvmlInitialized)
        {
            if (_init!() != NvmlSuccess)
                return null;
            _nvmlInitialized = true;
        }

        if (_getCount is not null && (_getCount(out var count) != NvmlSuccess || count == 0))
            return null;

        if (_getHandle!(0, out var device) != NvmlSuccess || device == IntPtr.Zero)
            return null;

        var name = _cachedGpuName ?? "NVIDIA dGPU";
        var nameBuf = new byte[96];
        if (_getName is not null && _getName(device, nameBuf, (uint)nameBuf.Length) == NvmlSuccess)
        {
            var zeroIdx = Array.IndexOf(nameBuf, (byte)0);
            var parsed = Encoding.ASCII.GetString(nameBuf, 0, zeroIdx >= 0 ? zeroIdx : nameBuf.Length).Trim();
            if (!string.IsNullOrWhiteSpace(parsed))
                name = parsed;
        }

        double powerW = 0;
        if (_getPower is not null && _getPower(device, out var powerMw) == NvmlSuccess)
            powerW = powerMw / 1000.0;

        double? tempC = null;
        if (_getTemp is not null && _getTemp(device, NvmlTemperatureGpu, out var rawTemp) == NvmlSuccess && rawTemp is > 0 and < 130)
            tempC = rawTemp;

        double? vramUsed = null, vramTotal = null;
        if (_getMem is not null && _getMem(device, out var mem) == NvmlSuccess && mem.Total > 0)
        {
            vramUsed = mem.Used / (1024.0 * 1024.0);
            vramTotal = mem.Total / (1024.0 * 1024.0);
        }

        int? pState = null;
        if (_getPState is not null && _getPState(device, out var ps) == NvmlSuccess && ps is >= 0 and <= 15)
            pState = ps;

        return new DiscreteGpuTelemetry(
            Present: true,
            Name: name,
            IsSleepingRtd3: false,
            PowerW: powerW,
            TempC: tempC,
            VramUsedMb: vramUsed,
            VramTotalMb: vramTotal,
            PState: pState,
            Source: "NVML"
        );
    }

    private void RefreshNvidiaPnpNode()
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

                if (!id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (CM_Locate_DevNodeW(out var devInst, id, 0) != 0)
                    continue;

                var devClass = ReadDevNodeString(devInst, DevKeyDeviceClass);
                if (!string.Equals(devClass, "Display", StringComparison.OrdinalIgnoreCase))
                    continue;

                _cachedGpuDevInst = devInst;
                _cachedGpuName = ReadDevNodeString(devInst, DevKeyDeviceDesc) ?? "NVIDIA dGPU";
                return;
            }
        }
        catch { }
    }

    private static uint? ReadDevicePowerState(uint devInst)
    {
        var key = DevKeyDevicePowerData;
        var buf = new byte[56];
        uint size = (uint)buf.Length;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0) != 0 || size < 8)
            return null;

        // CM_POWER_DATA: PD_Size (4B) + PD_MostRecentPowerState (4B: 1=D0, 2=D1, 3=D2, 4=D3)
        return BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
    }

    private static string? ReadDevNodeString(uint devInst, DevPropKey key)
    {
        uint size = 0;
        var k = key;
        CM_Get_DevNode_PropertyW(devInst, ref k, out _, Array.Empty<byte>(), ref size, 0);
        if (size is < 2 or > 1024)
            return null;

        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref k, out _, buf, ref size, 0) != 0)
            return null;

        return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0').Trim();
    }

    private bool EnsureNvmlLoaded()
    {
        if (_libHandle != IntPtr.Zero)
            return true;
        if (_loadAttempted)
            return false;

        _loadAttempted = true;
        var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            "nvml.dll",
            Path.Combine(sysRoot, "nvml.dll"),
            Path.Combine(progFiles, "NVIDIA Corporation", "NVSMI", "nvml.dll")
        };

        foreach (var path in candidates)
        {
            if (NativeLibrary.TryLoad(path, out var h))
            {
                _libHandle = h;
                break;
            }
        }

        if (_libHandle == IntPtr.Zero)
            return false;

        _init = GetFn<NvmlInitV2Fn>("nvmlInit_v2");
        _shutdown = GetFn<NvmlShutdownFn>("nvmlShutdown");
        _getCount = GetFn<NvmlDeviceGetCountV2Fn>("nvmlDeviceGetCount_v2");
        _getHandle = GetFn<NvmlDeviceGetHandleByIndexV2Fn>("nvmlDeviceGetHandleByIndex_v2");
        _getName = GetFn<NvmlDeviceGetNameFn>("nvmlDeviceGetName");
        _getPower = GetFn<NvmlDeviceGetPowerUsageFn>("nvmlDeviceGetPowerUsage");
        _getTemp = GetFn<NvmlDeviceGetTemperatureFn>("nvmlDeviceGetTemperature");
        _getMem = GetFn<NvmlDeviceGetMemoryInfoFn>("nvmlDeviceGetMemoryInfo");
        _getPState = GetFn<NvmlDeviceGetPowerStateFn>("nvmlDeviceGetPowerState");

        if (_init is null || _getHandle is null)
        {
            NativeLibrary.Free(_libHandle);
            _libHandle = IntPtr.Zero;
            return false;
        }
        return true;
    }

    private T? GetFn<T>(string export) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_libHandle, export, out var addr))
            return null;
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    public void Dispose()
    {
        if (_nvmlInitialized && _shutdown is not null)
        {
            try { _shutdown(); } catch { }
            _nvmlInitialized = false;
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
