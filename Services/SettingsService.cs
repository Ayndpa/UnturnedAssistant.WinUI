using System.Text.Json;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _dataDir;
    private readonly string _settingsFile;

    public AppSettings Current { get; private set; }
    public string DataDirectory => _dataDir;

    public SettingsService()
    {
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UnturnedAssistantWinUI");
        Directory.CreateDirectory(_dataDir);
        _settingsFile = Path.Combine(_dataDir, "settings.json");
        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsFile))
            {
                var json = File.ReadAllText(_settingsFile);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                    return loaded;
            }
        }
        catch
        {
            // Fallback to defaults if corrupted
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_settingsFile, json);
        }
        catch
        {
            // Ignore write errors
        }
    }
}
