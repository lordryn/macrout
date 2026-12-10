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

    // Pro NLE Workspace & Overlay Preferences
    public bool ShowLeftSidebar { get; set; } = true;
    public bool ShowRightInspector { get; set; } = true;
    public bool ShowSpatialReticles { get; set; }
    public bool AutoGhostDuringPlayback { get; set; } = true;
    public double? MiniHudLeft { get; set; }
    public double? MiniHudTop { get; set; }

    // Macro Library & MRU State
    public List<string> RecentFiles { get; set; } = [];
    public List<string> PinnedFiles { get; set; } = [];
    public List<string> LibraryFolders { get; set; } = [];

    private static string SettingsFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Macrout",
            "settings.json");

    public static string DefaultMacroLibraryFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Macrout");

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
                    loaded.RecentFiles ??= [];
                    loaded.PinnedFiles ??= [];
                    loaded.LibraryFolders ??= [];
                    EnsureDefaultLibraryFolder(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file
        }

        var fresh = new AppSettings();
        EnsureDefaultLibraryFolder(fresh);
        return fresh;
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

    private static void EnsureDefaultLibraryFolder(AppSettings settings)
    {
        try
        {
            var defaultDir = DefaultMacroLibraryFolder;
            if (settings.LibraryFolders.Count == 0)
            {
                Directory.CreateDirectory(defaultDir);
                settings.LibraryFolders.Add(defaultDir);
            }
        }
        catch
        {
            // Ignore if Documents folder is restricted
        }
    }
}
