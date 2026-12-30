using System.Text.Json;
using System.Text.Json.Serialization;

namespace DroidBox.Core;

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public enum PlatformToolsMode
{
    Official,
    Custom
}

public sealed class AppConfig
{
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;
    public PlatformToolsMode PlatformToolsMode { get; set; } = PlatformToolsMode.Official;
    public string CustomPlatformToolsPath { get; set; } = string.Empty;
    public bool KillAdbOnExit { get; set; } = true;
    public bool AutoClearTempOnExit { get; set; } = true;
    public bool DeletePayloadAfterExtract { get; set; } = true;
    public bool RememberWindowSize { get; set; } = true;
    public bool DisclaimerAccepted { get; set; } = false;
    public double WindowWidth { get; set; } = 1180;
    public double WindowHeight { get; set; } = 760;
    public double StatusPanelHeight { get; set; } = 190;
    public Dictionary<string, double> ColumnWidths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppConfig Load(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                    return cfg;
            }
        }
        catch
        {
            // Fall back to default configuration on read/parse error.
        }
        return new AppConfig();
    }

    public void Save(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(filePath, json);
    }
}
