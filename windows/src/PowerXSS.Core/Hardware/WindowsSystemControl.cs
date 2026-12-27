using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class WindowsSystemControl
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "PowerXSS";

    private const uint EsContinuous = 0x80000000u;
    private const uint EsSystemRequired = 0x00000001u;

    private Dictionary<int, (TimeSpan Cpu, DateTimeOffset At)> _lastCpuSamples = new();

    public void SetPreventSleep(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return;
        SetThreadExecutionState(enable ? (EsContinuous | EsSystemRequired) : EsContinuous);
    }

    public bool GetLaunchAtLogin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public void SetLaunchAtLogin(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    public bool ApplyEnergyMode(SystemEnergyMode mode)
    {
        if (!OperatingSystem.IsWindows()) return false;

        var scheme = mode switch
        {
            SystemEnergyMode.LowPower => "a1841308-3541-4fab-bc81-f71556f20b4a",
            SystemEnergyMode.HighPerformance => "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
            _ => "381b4222-f694-41f0-9685-ff5bb260df2e"
        };

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = $"/setactive {scheme}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(2000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    public List<ProcessEnergyItem> SampleTopProcesses(int limit = 6)
    {
        var now = DateTimeOffset.UtcNow;
        var nextSamples = new Dictionary<int, (TimeSpan Cpu, DateTimeOffset At)>();
        var items = new List<ProcessEnergyItem>();
        int cores = Math.Max(1, Environment.ProcessorCount);

        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return items; }

        foreach (var p in procs)
        {
            try
            {
                if (p.Id <= 4) continue;
                var cpu = p.TotalProcessorTime;
                nextSamples[p.Id] = (cpu, now);

                if (_lastCpuSamples.TryGetValue(p.Id, out var prev))
                {
                    var wallMs = (now - prev.At).TotalMilliseconds;
                    if (wallMs > 200)
                    {
                        var cpuMs = (cpu - prev.Cpu).TotalMilliseconds;
                        var pct = Math.Max(0, (cpuMs / (wallMs * cores)) * 100.0 * cores);
                        if (pct >= 0.2)
                        {
                            items.Add(new ProcessEnergyItem(
                                p.Id, p.ProcessName, pct,
                                p.WorkingSet64 / (1024.0 * 1024.0),
                                p.MainWindowHandle != IntPtr.Zero));
                        }
                    }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }

        _lastCpuSamples = nextSamples;
        return items.OrderByDescending(i => i.CpuPercent).Take(Math.Max(1, limit)).ToList();
    }

    public bool TryQuitProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.MainWindowHandle != IntPtr.Zero && p.CloseMainWindow())
                return true;
            p.Kill(entireProcessTree: false);
            return true;
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
