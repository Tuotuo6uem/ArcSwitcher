using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace ArcSwitcher.Core;

public static class ConfigManager
{
    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ArcSwitcher");

    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static ArcLayoutConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<ArcLayoutConfig>(json, JsonOptions);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config.
        }

        return new ArcLayoutConfig();
    }

    public static void Save(ArcLayoutConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            string json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore IO errors during settings persistence.
        }
    }

    public static bool ResolveIsDarkTheme(SwitcherThemeMode mode)
    {
        if (mode == SwitcherThemeMode.Dark) return true;
        if (mode == SwitcherThemeMode.Light) return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // Default to light if registry read fails.
        }

        return false;
    }
}
