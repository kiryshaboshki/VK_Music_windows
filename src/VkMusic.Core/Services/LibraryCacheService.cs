using System.Text.Json;
using VkMusic.Core.Models;

namespace VkMusic.Core.Services;

public sealed class LibraryCacheService
{
    private readonly string _dir;

    public LibraryCacheService()
    {
        _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VkMusic", "library_cache");
        Directory.CreateDirectory(_dir);
    }

    public List<Track>? LoadTracks(long userId, string key)
    {
        try
        {
            var path = Path.Combine(_dir, $"{userId}_{key}.json");
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<Track>>(json);
        }
        catch
        {
            return null;
        }
    }

    public void SaveTracks(long userId, string key, IReadOnlyList<Track> tracks)
    {
        try
        {
            var path = Path.Combine(_dir, $"{userId}_{key}.json");
            var json = JsonSerializer.Serialize(tracks);
            File.WriteAllText(path, json);
        }
        catch { }
    }

    public List<Playlist>? LoadPlaylists(long userId)
    {
        try
        {
            var path = Path.Combine(_dir, $"{userId}_playlists.json");
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<Playlist>>(json);
        }
        catch
        {
            return null;
        }
    }

    public void SavePlaylists(long userId, IReadOnlyList<Playlist> playlists)
    {
        try
        {
            var path = Path.Combine(_dir, $"{userId}_playlists.json");
            var json = JsonSerializer.Serialize(playlists);
            File.WriteAllText(path, json);
        }
        catch { }
    }
}
