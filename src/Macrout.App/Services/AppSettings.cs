using System.IO;
using System.Text.Json;

namespace Macrout.App.Services;

public sealed class AppSettings
{
    public string RecordHotkey { get; set; } = "Ctrl+Alt+R";
    public string PlayHotkey { get; set; } = "Ctrl+Alt+P";
    public bool AlwaysOnTop { get; set; }
    public bool SyncCoordinates { get; set; } = true;
    public bool SmartDelete { get; set; } = true;
    public bool HideReleaseEvents { get; set; }
    public bool CaptureKeys { get; set; } = true;
    public bool IgnoreOwnWindowClicks { get; set; } = true;
    public bool EnableCornerFailSafe { get; set; } = true;
    public int WindowOpacityPercent { get; set; } = 100;

    private static string SettingsFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Macrout",
            "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    loaded.WindowOpacityPercent = Math.Clamp(loaded.WindowOpacityPercent, 20, 100);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Ignore non-fatal persistence errors
        }
    }
}
