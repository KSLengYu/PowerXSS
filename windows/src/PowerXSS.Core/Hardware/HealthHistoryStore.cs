using System.Text.Json;
using PowerXSS.Core.Models;

namespace PowerXSS.Core.Hardware;

public sealed class HealthHistoryStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string BaseDirectory { get; }
    public string ConfigPath => Path.Combine(BaseDirectory, "config.json");
    public string HistoryPath => Path.Combine(BaseDirectory, "battery_health.jsonl");

    public HealthHistoryStore(string? customDirectory = null)
    {
        BaseDirectory = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerXSS");
    }

    public ChargePolicyConfig LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return new ChargePolicyConfig();
            return JsonSerializer.Deserialize<ChargePolicyConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? new ChargePolicyConfig();
        }
        catch { return new ChargePolicyConfig(); }
    }

    public void SaveConfig(ChargePolicyConfig config)
    {
        try
        {
            Directory.CreateDirectory(BaseDirectory);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, JsonOpts));
        }
        catch { }
    }

    public List<BatteryHealthRecord> LoadRecentRecords(int limit = 60)
    {
        var list = new List<BatteryHealthRecord>();
        try
        {
            if (!File.Exists(HistoryPath)) return list;
            foreach (var line in File.ReadLines(HistoryPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var rec = JsonSerializer.Deserialize<BatteryHealthRecord>(line, CompactJsonOpts);
                if (rec is not null) list.Add(rec);
            }
        }
        catch { }
        return list.Count > limit ? list.Skip(list.Count - limit).ToList() : list;
    }

    public void AppendRecord(BatteryHealthRecord record)
    {
        try
        {
            Directory.CreateDirectory(BaseDirectory);
            File.AppendAllText(HistoryPath, JsonSerializer.Serialize(record, CompactJsonOpts) + Environment.NewLine);
        }
        catch { }
    }
}
