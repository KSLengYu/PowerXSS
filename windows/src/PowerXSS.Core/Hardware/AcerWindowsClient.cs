using System.Management;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Acer WMI BatteryControl (root\WMI) 80% battery health limit interface.
/// </summary>
public sealed class AcerWindowsClient
{
    private const byte FunctionMaskChargeLimit = 0x01;

    private bool _probed;
    private bool _available;

    public bool IsAvailable => OperatingSystem.IsWindows() && _available;

    public static (bool ChargeLimitSupported, bool ChargeLimitEnabled) ParseHealthStatus(
        byte functionList,
        ReadOnlySpan<byte> functionStatus)
    {
        bool supported = (functionList & FunctionMaskChargeLimit) != 0;
        bool enabled = functionStatus.Length > 0 && (functionStatus[0] & FunctionMaskChargeLimit) != 0;
        return (supported, enabled);
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!_probed)
        {
            _probed = true;
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM BatteryControl");
                using var results = searcher.Get();
                foreach (ManagementObject _ in results)
                {
                    _available = true;
                    break;
                }
            }
            catch
            {
                _available = false;
            }
        }
        return _available;
    }

    public AcerOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM BatteryControl");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters("GetBatteryHealthControlStatus");
                inParams["uBatteryNo"] = (byte)1;
                inParams["uFunctionQuery"] = (byte)1;
                inParams["uReserved"] = new byte[2];
                using var outParams = obj.InvokeMethod("GetBatteryHealthControlStatus", inParams, null);
                if (outParams?["uReturn"] is null || Convert.ToInt32(outParams["uReturn"]) != 0)
                    continue;

                byte fnList = outParams["uFunctionList"] is not null ? Convert.ToByte(outParams["uFunctionList"]) : (byte)0;
                byte[] fnStatus = outParams["uFunctionStatus"] as byte[] ?? Array.Empty<byte>();
                var (supported, enabled) = ParseHealthStatus(fnList, fnStatus);
                return new AcerOemTelemetry(true, supported, enabled);
            }
        }
        catch { }

        return new AcerOemTelemetry(true, false, false);
    }

    public (bool Ok, string Message) SetChargeLimit(bool enabled)
    {
        if (!TryOpen())
            return (false, "未检测到 Acer BatteryControl WMI 接口");

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM BatteryControl");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var inParams = obj.GetMethodParameters("SetBatteryHealthControl");
                inParams["uBatteryNo"] = (byte)1;
                inParams["uFunctionMask"] = FunctionMaskChargeLimit;
                inParams["uFunctionStatus"] = (byte)(enabled ? 1 : 0);
                inParams["uReservedIn"] = new byte[5];
                using var outParams = obj.InvokeMethod("SetBatteryHealthControl", inParams, null);
                int ret = outParams?["uReturn"] is not null ? Convert.ToInt32(outParams["uReturn"]) : -1;
                return ret == 0
                    ? (true, enabled ? "Acer 80% 养护限充已开启" : "Acer 80% 养护限充已关闭")
                    : (false, $"Acer BatteryControl 返回错误码 {ret}");
            }
            return (false, "未找到 Acer BatteryControl 实例");
        }
        catch (Exception ex)
        {
            return (false, $"Acer 限充写入失败（可能需要管理员权限）：{ex.Message}");
        }
    }
}
