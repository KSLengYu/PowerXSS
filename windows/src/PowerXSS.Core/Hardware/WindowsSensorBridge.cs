using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Text;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed record ExternalSensorSample(
    string Source,
    double? CpuPackageW,
    double? CpuCoresW,
    double? IgpuW,
    double? DramW,
    double? DgpuW,
    double? CpuTempC,
    double? GpuTempC,
    IReadOnlyList<FanTelemetry> Fans
);

/// <summary>
/// Optional read-only bridges for HWiNFO Shared Memory (Global\HWiNFO_SENS_SM2),
/// LibreHardwareMonitor / OpenHardwareMonitor WMI, and MSAcpi_ThermalZoneTemperature.
/// </summary>
public sealed class WindowsSensorBridge
{
    public const uint HWiNfoMagic = 0x53695748u; // "SiWH"
    private const uint SensorTemp = 1u;
    private const uint SensorFan = 3u;
    private const uint SensorPower = 5u;

    private string? _cachedLhmNamespace;
    private DateTimeOffset _lastLhmProbe = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHWiNfoProbe = DateTimeOffset.MinValue;
    private bool _hwinfoAvailable;
    private bool _acpiChecked;
    private bool _acpiAvailable;

    public bool HasHWiNfo => _hwinfoAvailable;
    public bool HasLhmWmi => _cachedLhmNamespace is not null;

    public static ExternalSensorSample? ParseHWiNfoBuffer(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 44)
            return null;

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0, 4));
        if (magic != HWiNfoMagic)
            return null;

        uint sensorOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(20, 4));
        uint sensorSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(24, 4));
        uint sensorCount = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(28, 4));
        uint entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(32, 4));
        uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(36, 4));
        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(40, 4));

        if (sensorSize < 264 || sensorCount > 256 || entrySize < 316 || entryCount > 4096)
            return null;

        var sensorNames = new string[sensorCount];
        for (uint i = 0; i < sensorCount; i++)
        {
            ulong off = (ulong)sensorOffset + (ulong)i * sensorSize;
            if (off + 264 > (ulong)buf.Length)
                break;
            int ioff = (int)off;
            var orig = ReadUtf8NullTerm(buf.Slice(ioff + 8, 128));
            var user = ReadUtf8NullTerm(buf.Slice(ioff + 136, 128));
            sensorNames[i] = string.IsNullOrWhiteSpace(user) ? orig : user;
        }

        double? cpuPkgW = null, cpuCoresW = null, igpuW = null, dramW = null, dgpuW = null;
        double? cpuTemp = null, gpuTemp = null;
        var fans = new List<FanTelemetry>();

        for (uint i = 0; i < entryCount; i++)
        {
            ulong off = (ulong)entryOffset + (ulong)i * entrySize;
            if (off + 316 > (ulong)buf.Length)
                break;
            int ioff = (int)off;
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(ioff, 4));
            uint sensorIdx = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(ioff + 4, 4));
            var labelOrig = ReadUtf8NullTerm(buf.Slice(ioff + 12, 128));
            var labelUser = ReadUtf8NullTerm(buf.Slice(ioff + 140, 128));
            var label = string.IsNullOrWhiteSpace(labelOrig) ? labelUser : labelOrig;
            double val = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(ioff + 284, 8)));

            if (!double.IsFinite(val) || val < 0)
                continue;

            var sName = sensorIdx < sensorNames.Length ? sensorNames[sensorIdx] : "";
            bool isCpuSensor = ContainsIgnoreCase(sName, "CPU") || ContainsIgnoreCase(sName, "Enhanced") || ContainsIgnoreCase(sName, "Intel") || ContainsIgnoreCase(sName, "AMD");
            bool isDiscreteGpuSensor = ContainsIgnoreCase(sName, "NVIDIA") || ContainsIgnoreCase(sName, "GeForce") || ContainsIgnoreCase(sName, "RTX") || ContainsIgnoreCase(sName, "GTX") || ContainsIgnoreCase(sName, "Radeon RX");

            switch (type)
            {
                case SensorPower:
                    if (val > 400) break;
                    if (ContainsIgnoreCase(label, "CPU Package Power") || (isCpuSensor && ContainsIgnoreCase(label, "Package Power")))
                        cpuPkgW ??= val;
                    else if (ContainsIgnoreCase(label, "IA Cores Power") || ContainsIgnoreCase(label, "CPU Core Power"))
                        cpuCoresW ??= val;
                    else if (ContainsIgnoreCase(label, "GT Cores Power") || (!isDiscreteGpuSensor && isCpuSensor && ContainsIgnoreCase(label, "GPU Power")))
                        igpuW ??= val;
                    else if (ContainsIgnoreCase(label, "DRAM Power") || ContainsIgnoreCase(label, "System Agent"))
                        dramW ??= val;
                    else if (isDiscreteGpuSensor && ContainsIgnoreCase(label, "GPU Power"))
                        dgpuW ??= val;
                    break;

                case SensorTemp:
                    if (val is < 5 or > 130) break;
                    if (ContainsIgnoreCase(label, "CPU Package") || ContainsIgnoreCase(label, "CPU (Tctl/Tdie)") || ContainsIgnoreCase(label, "Core Max"))
                        cpuTemp ??= val;
                    else if (ContainsIgnoreCase(label, "GPU Temperature") && (isDiscreteGpuSensor || gpuTemp is null))
                        gpuTemp = val;
                    break;

                case SensorFan:
                    if (val is > 50 and < 15000 && fans.Count < 4)
                        fans.Add(new FanTelemetry(fans.Count, val, 0, 0, 0, 0xFF));
                    break;
            }
        }

        if (cpuPkgW is null && cpuCoresW is null && igpuW is null && dramW is null && dgpuW is null && cpuTemp is null && gpuTemp is null && fans.Count == 0)
            return null;

        return new ExternalSensorSample("HWiNFO", cpuPkgW, cpuCoresW, igpuW, dramW, dgpuW, cpuTemp, gpuTemp, fans);
    }

    public ExternalSensorSample? ReadHWiNfo()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var now = DateTimeOffset.UtcNow;
        if (!_hwinfoAvailable && (now - _lastHWiNfoProbe) < TimeSpan.FromSeconds(15))
            return null;
        _lastHWiNfoProbe = now;

        foreach (var mapName in new[] { @"Global\HWiNFO_SENS_SM2", "HWiNFO_SENS_SM2" })
        {
            try
            {
                using var mmf = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.Read);
                using var headerAccessor = mmf.CreateViewAccessor(0, 44, MemoryMappedFileAccess.Read);
                var hdr = new byte[44];
                headerAccessor.ReadArray(0, hdr, 0, 44);
                if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4)) != HWiNfoMagic)
                    continue;

                uint sOff = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20, 4));
                uint sSz = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24, 4));
                uint sCnt = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28, 4));
                uint eOff = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(32, 4));
                uint eSz = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(36, 4));
                uint eCnt = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(40, 4));

                ulong totalLen = Math.Max((ulong)sOff + (ulong)sSz * sCnt, (ulong)eOff + (ulong)eSz * eCnt);
                if (totalLen is < 44 or > 8 * 1024 * 1024)
                    continue;

                using var full = mmf.CreateViewAccessor(0, (long)totalLen, MemoryMappedFileAccess.Read);
                var raw = new byte[totalLen];
                full.ReadArray(0, raw, 0, (int)totalLen);
                _hwinfoAvailable = true;
                return ParseHWiNfoBuffer(raw);
            }
            catch
            {
                // Shared memory not active
            }
        }

        _hwinfoAvailable = false;
        return null;
    }

    public ExternalSensorSample? ReadLhmWmi()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var now = DateTimeOffset.UtcNow;
        if (_cachedLhmNamespace is null && (now - _lastLhmProbe) < TimeSpan.FromSeconds(30))
            return null;

        if (_cachedLhmNamespace is null)
        {
            _lastLhmProbe = now;
            foreach (var ns in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
            {
                try
                {
                    using var test = new ManagementObjectSearcher(ns, "SELECT Name FROM Sensor");
                    using var col = test.Get();
                    foreach (ManagementObject _ in col)
                    {
                        _cachedLhmNamespace = ns;
                        break;
                    }
                    if (_cachedLhmNamespace is not null) break;
                }
                catch { }
            }
        }

        if (_cachedLhmNamespace is null)
            return null;

        double? cpuPkgW = null, cpuCoresW = null, igpuW = null, dramW = null, dgpuW = null;
        double? cpuTemp = null, gpuTemp = null;
        var fans = new List<FanTelemetry>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                _cachedLhmNamespace,
                "SELECT SensorType, Name, Value, Identifier FROM Sensor WHERE SensorType='Power' OR SensorType='Temperature' OR SensorType='Fan'");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                var st = obj["SensorType"] as string ?? "";
                var name = obj["Name"] as string ?? "";
                var id = obj["Identifier"] as string ?? "";
                if (obj["Value"] is null) continue;
                double val = Convert.ToDouble(obj["Value"]);
                if (!double.IsFinite(val) || val < 0) continue;

                bool isCpu = ContainsIgnoreCase(id, "/cpu");
                bool isGpuNv = ContainsIgnoreCase(id, "/gpu-nvidia");
                bool isGpuAmd = ContainsIgnoreCase(id, "/gpu-amd");

                if (st == "Power" && val <= 400)
                {
                    if (isCpu && ContainsIgnoreCase(name, "Package")) cpuPkgW ??= val;
                    else if (isCpu && ContainsIgnoreCase(name, "Cores")) cpuCoresW ??= val;
                    else if (isCpu && ContainsIgnoreCase(name, "Graphics")) igpuW ??= val;
                    else if (isCpu && ContainsIgnoreCase(name, "DRAM")) dramW ??= val;
                    else if ((isGpuNv || isGpuAmd) && ContainsIgnoreCase(name, "Package")) dgpuW ??= val;
                }
                else if (st == "Temperature" && val is > 5 and < 130)
                {
                    if (isCpu && (ContainsIgnoreCase(name, "Package") || ContainsIgnoreCase(name, "Tctl") || ContainsIgnoreCase(name, "Core Max")))
                        cpuTemp ??= val;
                    else if ((isGpuNv || isGpuAmd) && ContainsIgnoreCase(name, "GPU Core"))
                        gpuTemp ??= val;
                }
                else if (st == "Fan" && val is > 50 and < 15000 && fans.Count < 4)
                {
                    fans.Add(new FanTelemetry(fans.Count, val, 0, 0, 0, 0xFF));
                }
            }
        }
        catch
        {
            _cachedLhmNamespace = null;
            return null;
        }

        if (cpuPkgW is null && cpuCoresW is null && igpuW is null && dramW is null && dgpuW is null && cpuTemp is null && gpuTemp is null && fans.Count == 0)
            return null;

        var label = _cachedLhmNamespace.Contains("Libre", StringComparison.OrdinalIgnoreCase) ? "LHM WMI" : "OHM WMI";
        return new ExternalSensorSample(label, cpuPkgW, cpuCoresW, igpuW, dramW, dgpuW, cpuTemp, gpuTemp, fans);
    }

    public double? ReadAcpiThermalZoneTempC()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        if (_acpiChecked && !_acpiAvailable)
            return null;

        _acpiChecked = true;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var results = searcher.Get();
            double? maxC = null;
            foreach (ManagementObject obj in results)
            {
                if (obj["CurrentTemperature"] is null) continue;
                uint dk = Convert.ToUInt32(obj["CurrentTemperature"]);
                if (dk < 2832 || dk > 3882) continue;
                double c = (dk - 2732) / 10.0;
                if (maxC is null || c > maxC)
                    maxC = c;
            }
            _acpiAvailable = maxC.HasValue;
            return maxC;
        }
        catch
        {
            _acpiAvailable = false;
            return null;
        }
    }

    private static string ReadUtf8NullTerm(ReadOnlySpan<byte> bytes)
    {
        int zero = bytes.IndexOf((byte)0);
        var slice = zero >= 0 ? bytes[..zero] : bytes;
        return Encoding.UTF8.GetString(slice).Trim();
    }

    private static bool ContainsIgnoreCase(string text, string token) =>
        text.Contains(token, StringComparison.OrdinalIgnoreCase);
}
