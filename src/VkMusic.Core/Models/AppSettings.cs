using System.Text.Json.Serialization;

namespace VkMusic.Core.Models;

public enum RepeatMode
{
    None = 0,
    All = 1,
    One = 2
}

public sealed class HotkeyBinding
{
    public uint Modifiers { get; set; } // Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint VirtualKey { get; set; } // Win32 VK_*
    public string DisplayText { get; set; } = string.Empty;
}

public sealed class AppSettings
{
    public double Volume { get; set; } = 0.7;
    public bool Shuffle { get; set; }
    public RepeatMode Repeat { get; set; } = RepeatMode.None;
    public double CrossfadeSeconds { get; set; } = 2.0;
    public bool NormalizeVolume { get; set; } = true;
    public bool EqualizerEnabled { get; set; }
    public string EqualizerPreset { get; set; } = "Flat";
    public float[] EqualizerBands { get; set; } = new float[24];

    public bool CacheEnabled { get; set; } = true;
    public int MaxCacheSizeMb { get; set; } = 1024;
    public string DownloadFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "VK Music");
    public bool AskFolderOnDownload { get; set; } = true;
    public bool EmbedTagsOnDownload { get; set; } = true;

    public bool GameModeEnabled { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool EnableDiscordRpc { get; set; } = true;
    public bool EnableBroadcastStatus { get; set; }
    public bool ShowMiniOverlay { get; set; }
    public bool OverlayClickThrough { get; set; }
    public string Theme { get; set; } = "Dark";
    public bool DynamicAccentFromCover { get; set; } = true;
    public string CustomAccentHex { get; set; } = "#3B82F6";

    public Dictionary<string, HotkeyBinding> Hotkeys { get; set; } = new()
    {
        ["PlayPause"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0x50, DisplayText = "Ctrl+Alt+P" },
        ["NextTrack"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xDD, DisplayText = "Ctrl+Alt+]" },
        ["PrevTrack"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xDB, DisplayText = "Ctrl+Alt+[" },
        ["VolumeUp"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xBB, DisplayText = "Ctrl+Alt+=" },
        ["VolumeDown"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0xBD, DisplayText = "Ctrl+Alt+-" },
        ["DuckVolume"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0x44, DisplayText = "Ctrl+Alt+D" },
        ["ToggleOverlay"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0x4F, DisplayText = "Ctrl+Alt+O" },
        ["LikeTrack"] = new HotkeyBinding { Modifiers = 2 | 1, VirtualKey = 0x4C, DisplayText = "Ctrl+Alt+L" }
    };
}
