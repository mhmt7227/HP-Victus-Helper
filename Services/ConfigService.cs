using System.IO;
using System.Text.Json;
using VHelper.Models;

namespace VHelper.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _configPath;

    public AppConfig Current { get; private set; }

    public ConfigService()
    {
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "V-Helper");
        Directory.CreateDirectory(appDataDir);
        _configPath = Path.Combine(appDataDir, "config.json");
        Current = Load();
    }

    private AppConfig Load()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var json = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null)
                {
                    if (cfg.Language != "tr" && cfg.Language != "en")
                        cfg.Language = "tr";
                    return cfg;
                }
            }
        }
        catch
        {
            // Fallback to defaults if config file is corrupted
        }

        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_configPath, json);
        }
        catch
        {
            // Non-fatal
        }
    }
}
