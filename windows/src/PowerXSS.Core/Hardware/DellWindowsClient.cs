using System.Diagnostics;
using System.Management;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

/// <summary>
/// Dell battery charge configuration via root\dcim\sysman DCIM_BIOSService
/// (with optional Dell Command | Configure cctk.exe fallback).
/// </summary>
public sealed class DellWindowsClient
{
    private bool _probed;
    private bool _hasWmi;
    private string? _cctkPath;

    public bool IsAvailable => OperatingSystem.IsWindows() && (_hasWmi || _cctkPath is not null);

    public static string FormatCustomChargeValue(int startPercent, int stopPercent)
    {
        int stop = Math.Clamp(stopPercent, 55, 100);
        int start = Math.Clamp(startPercent, 50, Math.Min(95, stop - 5));
        return $"Custom:{start}-{stop}";
    }

    public static (string Mode, int? Start, int? Stop) ParseChargeConfig(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ("Unknown", null, null);

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("Custom:", StringComparison.OrdinalIgnoreCase))
        {
            var body = trimmed["Custom:".Length..];
            var parts = body.Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length == 2
                && int.TryParse(parts[0], out int s)
                && int.TryParse(parts[1], out int e))
            {
                return ("Custom", s, e);
            }
            return ("Custom", null, null);
        }

        return (trimmed, null, null);
    }

    public bool TryOpen()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!_probed)
        {
            _probed = true;
            _cctkPath = FindCctk();
            try
            {
                var scope = new ManagementScope(@"\\.\root\dcim\sysman");
                scope.Connect();
                using var cls = new ManagementClass(scope, new ManagementPath("DCIM_BIOSService"), null);
                using var instances = cls.GetInstances();
                foreach (ManagementObject _ in instances)
                {
                    _hasWmi = true;
                    break;
                }
            }
            catch
            {
                _hasWmi = false;
            }
        }
        return IsAvailable;
    }

    public DellOemTelemetry? ReadTelemetry()
    {
        if (!TryOpen())
            return null;

        string mode = "Unknown";
        int? start = null;
        int? stop = null;

        if (_hasWmi)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\dcim\sysman");
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT AttributeName, CurrentValue FROM DCIM_BIOSEnumeration WHERE AttributeName = 'PrimaryBattChargeCfg'"));
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    var cur = obj["CurrentValue"] switch
                    {
                        string[] arr when arr.Length > 0 => arr[0],
                        string s => s,
                        _ => null
                    };
                    (mode, start, stop) = ParseChargeConfig(cur);
                    break;
                }
            }
            catch { }
        }

        return new DellOemTelemetry(true, mode, start, stop);
    }

    public (bool Ok, string Message) SetChargeLimit(bool enabled, int startPercent, int stopPercent)
    {
        if (!TryOpen())
            return (false, "未检测到 Dell DCIM_BIOSService 或 cctk.exe");

        string value = enabled ? FormatCustomChargeValue(startPercent, stopPercent) : "Standard";
        if (_hasWmi)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\dcim\sysman");
                scope.Connect();
                using var cls = new ManagementClass(scope, new ManagementPath("DCIM_BIOSService"), null);
                using var instances = cls.GetInstances();
                foreach (ManagementObject svc in instances)
                {
                    using var inParams = svc.GetMethodParameters("SetBIOSAttributes");
                    inParams["AttributeName"] = new[] { "PrimaryBattChargeCfg" };
                    inParams["AttributeValue"] = new[] { value };
                    svc.InvokeMethod("SetBIOSAttributes", inParams, null);
                    return (true, $"Dell PrimaryBattChargeCfg 已设为 {value}");
                }
            }
            catch (Exception ex)
            {
                if (_cctkPath is null)
                    return (false, $"Dell WMI 写入失败（可能需要管理员权限）：{ex.Message}");
            }
        }

        if (_cctkPath is not null)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = _cctkPath,
                    Arguments = $"--PrimaryBattChargeCfg={value}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(5000);
                if (p?.ExitCode == 0)
                    return (true, $"Dell CCTK 已设为 {value}");
                return (false, $"Dell CCTK 返回错误码 {p?.ExitCode}");
            }
            catch (Exception ex)
            {
                return (false, $"Dell CCTK 执行失败：{ex.Message}");
            }
        }

        return (false, "Dell 充电配置写入失败");
    }

    private static string? FindCctk()
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "cctk.exe"),
            Path.Combine(pf86, "Dell", "Command Configure", "X86_64", "cctk.exe"),
            Path.Combine(pf, "Dell", "Command Configure", "X86_64", "cctk.exe")
        };
        foreach (var path in candidates)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return path;
        }
        return null;
    }
}
