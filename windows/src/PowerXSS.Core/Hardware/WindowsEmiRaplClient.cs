using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PowerXSS.Core.Hardware;

public sealed record EmiRaplSample(
    double? PackageW,
    double? CoresW,
    double? IgpuW,
    double? DramW,
    int DeviceCount,
    int ChannelCount
);

/// <summary>
/// Reads Windows Energy Metering Interface (EMI / RAPL) devices when exposed by OEM/SoC firmware.
/// </summary>
public sealed class WindowsEmiRaplClient : IDisposable
{
    private static readonly Guid GuidDeviceEnergyMeter = new("45bd8344-7ed6-49cf-a440-c276c933b053");

    private const uint IoctlEmiGetVersion = 0x00224000u;
    private const uint IoctlEmiGetMetadataSize = 0x00224004u;
    private const uint IoctlEmiGetMetadata = 0x00224008u;
    private const uint IoctlEmiGetMeasurement = 0x0022400Cu;

    private const uint GenericRead = 0x80000000u;
    private const uint FileShareReadWrite = 0x00000003u;
    private const uint OpenExisting = 3u;

    private sealed class MeterDevice : IDisposable
    {
        public required SafeDeviceHandle Handle { get; init; }
        public required ushort Version { get; init; }
        public required string[] ChannelNames { get; init; }
        public (ulong EnergyPwh, ulong Time100ns)[]? LastReadings { get; set; }

        public void Dispose()
        {
            if (!Handle.IsInvalid)
                Handle.Dispose();
        }
    }

    private readonly List<MeterDevice> _devices = new();
    private bool _enumerated;
    private DateTimeOffset _lastEnumerateAt = DateTimeOffset.MinValue;

    public bool IsAvailable => _devices.Count > 0;
    public int DeviceCount => _devices.Count;

    public static string[] ParseV2ChannelNames(ReadOnlySpan<byte> meta)
    {
        // EMI_METADATA_V2: HardwareOEM[16] (32B) + HardwareModel[16] (32B) + HardwareRevision (2B) + ChannelCount (2B) = 68B
        if (meta.Length < 68)
            return Array.Empty<string>();

        int channelCount = BinaryPrimitives.ReadUInt16LittleEndian(meta.Slice(66, 2));
        if (channelCount is <= 0 or > 64)
            return Array.Empty<string>();

        var names = new List<string>(channelCount);
        int offset = 68;
        for (int i = 0; i < channelCount; i++)
        {
            // EMI_CHANNEL_V2: MeasurementUnit (4B) + ChannelNameSize (2B) + ChannelName (variable UTF-16LE bytes)
            if (offset + 6 > meta.Length)
                break;

            int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(meta.Slice(offset + 4, 2));
            if (nameSize < 0 || offset + 6 + nameSize > meta.Length)
                break;

            var nameBytes = meta.Slice(offset + 6, nameSize);
            var rawName = Encoding.Unicode.GetString(nameBytes).TrimEnd('\0');
            names.Add(rawName);
            offset += 6 + nameSize;
        }
        return names.ToArray();
    }

    public static string ParseV1ChannelName(ReadOnlySpan<byte> meta)
    {
        // EMI_METADATA: Unit (4B) + OEM[16] (32B) + Model[16] (32B) + Rev (2B) + NameSize (2B) + Name (UTF-16LE)
        if (meta.Length < 72)
            return string.Empty;

        int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(meta.Slice(70, 2));
        if (nameSize <= 0 || 72 + nameSize > meta.Length)
            return string.Empty;

        return Encoding.Unicode.GetString(meta.Slice(72, nameSize)).TrimEnd('\0');
    }

    public static double? ComputeWattsFromDelta(
        ulong prevEnergyPwh,
        ulong prevTime100ns,
        ulong curEnergyPwh,
        ulong curTime100ns)
    {
        if (curEnergyPwh <= prevEnergyPwh || curTime100ns <= prevTime100ns)
            return null;

        ulong dTime = curTime100ns - prevTime100ns;
        if (dTime < 1_000_000UL) // < 100 ms
            return null;

        ulong dEnergy = curEnergyPwh - prevEnergyPwh;
        // 1 pWh / 100ns = 1e-12 Wh / (1e-7 / 3600 h) = 0.036 W
        double watts = (dEnergy * 0.036) / dTime;
        if (!double.IsFinite(watts) || watts < 0 || watts > 500.0)
            return null;
        return watts;
    }

    public EmiRaplSample? ReadSample()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var now = DateTimeOffset.UtcNow;
        if (!_enumerated || (_devices.Count == 0 && (now - _lastEnumerateAt) > TimeSpan.FromSeconds(30)))
        {
            EnumerateDevices();
            _enumerated = true;
            _lastEnumerateAt = now;
        }

        if (_devices.Count == 0)
            return null;

        double? pkgW = null, coresW = null, igpuW = null, dramW = null;
        int totalChannels = 0;

        foreach (var dev in _devices)
        {
            int chCount = dev.ChannelNames.Length;
            if (chCount == 0) continue;
            totalChannels += chCount;

            var outBuf = new byte[chCount * 16];
            if (!DeviceIoControl(dev.Handle.DangerousGetHandle(), IoctlEmiGetMeasurement,
                    Array.Empty<byte>(), 0, outBuf, (uint)outBuf.Length, out var returned, IntPtr.Zero))
                continue;

            int actualCount = Math.Min(chCount, (int)(returned / 16));
            if (actualCount <= 0) continue;

            var cur = new (ulong Energy, ulong Time)[actualCount];
            for (int i = 0; i < actualCount; i++)
            {
                cur[i] = (
                    BinaryPrimitives.ReadUInt64LittleEndian(outBuf.AsSpan(i * 16, 8)),
                    BinaryPrimitives.ReadUInt64LittleEndian(outBuf.AsSpan(i * 16 + 8, 8))
                );
            }

            if (dev.LastReadings is not null && dev.LastReadings.Length == actualCount)
            {
                for (int i = 0; i < actualCount; i++)
                {
                    var w = ComputeWattsFromDelta(
                        dev.LastReadings[i].EnergyPwh, dev.LastReadings[i].Time100ns,
                        cur[i].Energy, cur[i].Time);
                    if (w is null) continue;

                    var name = dev.ChannelNames[i];
                    if (ContainsAny(name, "_PKG", "PACKAGE"))
                        pkgW ??= w;
                    else if (ContainsAny(name, "_PP0", "CORES", "IA_"))
                        coresW ??= w;
                    else if (ContainsAny(name, "_PP1", "IGPU", "_GT", "GPU"))
                        igpuW ??= w;
                    else if (ContainsAny(name, "_DRAM", "MEMORY"))
                        dramW ??= w;
                }
            }

            dev.LastReadings = cur;
        }

        if (pkgW is null && coresW is null && igpuW is null && dramW is null)
            return null;

        return new EmiRaplSample(pkgW, coresW, igpuW, dramW, _devices.Count, totalChannels);
    }

    private void EnumerateDevices()
    {
        ClearDevices();
        var paths = FindAllInterfacePaths(GuidDeviceEnergyMeter);
        foreach (var path in paths)
        {
            var handle = CreateFileW(path, GenericRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0u, IntPtr.Zero);
            if (handle.IsInvalid)
                continue;

            try
            {
                var verBuf = new byte[2];
                if (!DeviceIoControl(handle.DangerousGetHandle(), IoctlEmiGetVersion,
                        Array.Empty<byte>(), 0, verBuf, 2, out var verRet, IntPtr.Zero) || verRet < 2)
                {
                    handle.Dispose();
                    continue;
                }
                ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(verBuf);

                var szBuf = new byte[4];
                if (!DeviceIoControl(handle.DangerousGetHandle(), IoctlEmiGetMetadataSize,
                        Array.Empty<byte>(), 0, szBuf, 4, out var szRet, IntPtr.Zero) || szRet < 4)
                {
                    handle.Dispose();
                    continue;
                }
                uint metaSize = BinaryPrimitives.ReadUInt32LittleEndian(szBuf);
                if (metaSize is < 68 or > 65536)
                {
                    handle.Dispose();
                    continue;
                }

                var metaBuf = new byte[metaSize];
                if (!DeviceIoControl(handle.DangerousGetHandle(), IoctlEmiGetMetadata,
                        Array.Empty<byte>(), 0, metaBuf, metaSize, out var metaRet, IntPtr.Zero) || metaRet < 68)
                {
                    handle.Dispose();
                    continue;
                }

                var span = metaBuf.AsSpan(0, (int)metaRet);
                string[] channels = ver >= 2
                    ? ParseV2ChannelNames(span)
                    : new[] { ParseV1ChannelName(span) };

                if (channels.Length == 0)
                {
                    handle.Dispose();
                    continue;
                }

                _devices.Add(new MeterDevice
                {
                    Handle = handle,
                    Version = ver,
                    ChannelNames = channels
                });
            }
            catch
            {
                handle.Dispose();
            }
        }
    }

    private static bool ContainsAny(string text, params string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<string> FindAllInterfacePaths(Guid guid)
    {
        var result = new List<string>();
        var g = guid;
        if (CM_Get_Device_Interface_List_SizeW(out var len, ref g, null, 0) != 0 || len <= 1)
            return result;

        var buffer = new char[len];
        if (CM_Get_Device_Interface_ListW(ref g, null, buffer, len, 0) != 0)
            return result;

        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\0') continue;
            if (i > start)
                result.Add(new string(buffer, start, i - start));
            else
                break;
            start = i + 1;
        }
        return result;
    }

    private void ClearDevices()
    {
        foreach (var d in _devices) d.Dispose();
        _devices.Clear();
    }

    public void Dispose() => ClearDevices();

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
