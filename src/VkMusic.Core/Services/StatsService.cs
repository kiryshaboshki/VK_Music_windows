using System.Text.Json;
using VkMusic.Core.Models;

namespace VkMusic.Core.Services;

public sealed class TrackStat
{
    public string FullId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int PlayCount { get; set; }
    public long ListenSeconds { get; set; }
}

public sealed class ListeningStatsData
{
    public long TotalListenSeconds { get; set; }
    public int TotalTrackPlays { get; set; }
    public Dictionary<string, TrackStat> Tracks { get; set; } = new();
    public Dictionary<string, long> ArtistSeconds { get; set; } = new();
}

public sealed class StatsService
{
    private readonly string _path;
    private readonly object _lock = new();
    private ListeningStatsData _data;
    private string? _lastRecordedTrackId;

    public StatsService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VkMusic");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "stats.json");
        _data = Load();
    }

    public ListeningStatsData Snapshot()
    {
        lock (_lock)
        {
            return new ListeningStatsData
            {
                TotalListenSeconds = _data.TotalListenSeconds,
                TotalTrackPlays = _data.TotalTrackPlays,
                Tracks = new Dictionary<string, TrackStat>(_data.Tracks),
                ArtistSeconds = new Dictionary<string, long>(_data.ArtistSeconds)
            };
        }
    }

    public void RecordTrackStarted(Track track)
    {
        lock (_lock)
        {
            if (_lastRecordedTrackId == track.FullId) return;
            _lastRecordedTrackId = track.FullId;
            _data.TotalTrackPlays++;

            if (!_data.Tracks.TryGetValue(track.FullId, out var st))
            {
                st = new TrackStat
                {
                    FullId = track.FullId,
                    Title = track.Title,
                    Artist = track.Artist
                };
                _data.Tracks[track.FullId] = st;
            }
            st.PlayCount++;
            SaveInternal();
        }
    }

    public void AddListenSeconds(Track track, int seconds)
    {
        if (seconds <= 0) return;
        lock (_lock)
        {
            _data.TotalListenSeconds += seconds;
            if (_data.Tracks.TryGetValue(track.FullId, out var st))
                st.ListenSeconds += seconds;

            var artist = string.IsNullOrWhiteSpace(track.Artist) ? "Неизвестный" : track.Artist;
            _data.ArtistSeconds[artist] = _data.ArtistSeconds.GetValueOrDefault(artist) + seconds;
            SaveInternal();
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _data = new ListeningStatsData();
            _lastRecordedTrackId = null;
            SaveInternal();
        }
    }

    private ListeningStatsData Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                return JsonSerializer.Deserialize<ListeningStatsData>(json) ?? new ListeningStatsData();
            }
        }
        catch { }
        return new ListeningStatsData();
    }

    private void SaveInternal()
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_data));
        }
        catch { }
    }
}
