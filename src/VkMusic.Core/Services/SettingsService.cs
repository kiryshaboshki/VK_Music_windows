using System.Text.Json;
using VkMusic.Core.Models;

namespace VkMusic.Core.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;
    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        var appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VkMusic");
        Directory.CreateDirectory(appDir);
        _settingsPath = Path.Combine(appDir, "settings.json");
        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (loaded.EqualizerBands.Length != 10)
                        loaded.EqualizerBands = new float[10];

                    // Migrate conflicting Ctrl+Alt+Arrow hotkeys to Ctrl+Alt+[/]/=/−
                    if (loaded.Hotkeys.TryGetValue("VolumeUp", out var vu) && vu.VirtualKey == 0x26)
                        loaded.Hotkeys["VolumeUp"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xBB, DisplayText = "Ctrl+Alt+=" };
                    if (loaded.Hotkeys.TryGetValue("VolumeDown", out var vd) && vd.VirtualKey == 0x28)
                        loaded.Hotkeys["VolumeDown"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xBD, DisplayText = "Ctrl+Alt+-" };
                    if (loaded.Hotkeys.TryGetValue("NextTrack", out var nt) && nt.VirtualKey == 0x27)
                        loaded.Hotkeys["NextTrack"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xDD, DisplayText = "Ctrl+Alt+]" };
                    if (loaded.Hotkeys.TryGetValue("PrevTrack", out var pt) && pt.VirtualKey == 0x25)
                        loaded.Hotkeys["PrevTrack"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xDB, DisplayText = "Ctrl+Alt+[" };
                    if (!loaded.Hotkeys.ContainsKey("DuckVolume"))
                        loaded.Hotkeys["DuckVolume"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0x44, DisplayText = "Ctrl+Alt+D" };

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
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore transient IO failures on save
        }
    }
}
