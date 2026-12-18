using DiscordRPC;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Desktop.Services;

public sealed class DiscordRpcService : IDisposable
{
    private const string ClientId = "1214283405953630228";
    private readonly SettingsService _settings;
    private DiscordRpcClient? _client;

    public DiscordRpcService(SettingsService settings)
    {
        _settings = settings;
    }

    public void UpdatePresence(Track? track, bool isPlaying)
    {
        if (!_settings.Current.EnableDiscordRpc || track is null || !isPlaying)
        {
            Clear();
            return;
        }

        try
        {
            EnsureInitialized();
            _client?.SetPresence(new RichPresence
            {
                Details = Truncate(track.Title, 120),
                State = Truncate($"by {track.Artist}", 120),
                Assets = new Assets
                {
                    LargeImageKey = string.IsNullOrEmpty(track.CoverUrl) ? "vk_music" : track.CoverUrl,
                    LargeImageText = "VK Music",
                    SmallImageKey = "play",
                    SmallImageText = "Слушает"
                },
                Timestamps = Timestamps.Now
            });
        }
        catch
        {
            // Ignore Discord IPC errors when Discord is not running
        }
    }

    public void Clear()
    {
        try
        {
            _client?.ClearPresence();
        }
        catch { }
    }

    private void EnsureInitialized()
    {
        if (_client is not null && !_client.IsDisposed)
            return;

        _client = new DiscordRpcClient(ClientId);
        _client.Initialize();
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";

    public void Dispose()
    {
        try
        {
            _client?.ClearPresence();
            _client?.Dispose();
        }
        catch { }
        _client = null;
    }
}
