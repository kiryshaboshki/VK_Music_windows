using VkMusic.Audio;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Desktop.Services;

public sealed class PlaybackQueueService
{
    private readonly AudioEngine _audio;
    private readonly AudioCacheService _cache;
    private readonly VkMusicService _vk;
    private readonly SettingsService _settings;
    private readonly Random _rng = new();

    private List<Track> _originalQueue = [];
    private List<Track> _activeQueue = [];
    private int _currentIndex = -1;

    public IReadOnlyList<Track> Queue => _activeQueue;
    public int CurrentIndex => _currentIndex;
    public Track? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _activeQueue.Count)
        ? _activeQueue[_currentIndex]
        : null;

    public event Action? QueueChanged;

    public PlaybackQueueService(
        AudioEngine audio,
        AudioCacheService cache,
        VkMusicService vk,
        SettingsService settings)
    {
        _audio = audio;
        _cache = cache;
        _vk = vk;
        _settings = settings;

        _audio.TrackEnded += () => _ = PlayNextAsync(fromAutoEnd: true);
        _audio.PrefetchRequested += OnPrefetchRequested;
    }

    public async Task PlayFromListAsync(IReadOnlyList<Track> tracks, int startIndex)
    {
        if (tracks.Count == 0) return;

        _originalQueue = [.. tracks];
        var chosen = tracks[Math.Clamp(startIndex, 0, tracks.Count - 1)];

        if (_settings.Current.Shuffle)
        {
            _activeQueue = _originalQueue.Where(t => t.FullId != chosen.FullId).OrderBy(_ => _rng.Next()).ToList();
            _activeQueue.Insert(0, chosen);
            _currentIndex = 0;
        }
        else
        {
            _activeQueue = [.. _originalQueue];
            _currentIndex = Math.Clamp(startIndex, 0, _activeQueue.Count - 1);
        }

        QueueChanged?.Invoke();
        await PlayCurrentAsync();
    }

    public async Task PlayIndexAsync(int index)
    {
        if (index < 0 || index >= _activeQueue.Count) return;
        _currentIndex = index;
        await PlayCurrentAsync();
    }

    public void InsertNext(Track track)
    {
        if (_activeQueue.Count == 0)
        {
            _originalQueue = [track];
            _activeQueue = [track];
            _currentIndex = -1;
        }
        else
        {
            int insertAt = Math.Clamp(_currentIndex + 1, 0, _activeQueue.Count);
            _activeQueue.Insert(insertAt, track);
        }
        QueueChanged?.Invoke();
    }

    public void MoveTrack(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _activeQueue.Count) return;
        if (newIndex < 0 || newIndex >= _activeQueue.Count || oldIndex == newIndex) return;

        var item = _activeQueue[oldIndex];
        _activeQueue.RemoveAt(oldIndex);
        _activeQueue.Insert(newIndex, item);

        if (_currentIndex == oldIndex)
            _currentIndex = newIndex;
        else if (oldIndex < _currentIndex && newIndex >= _currentIndex)
            _currentIndex--;
        else if (oldIndex > _currentIndex && newIndex <= _currentIndex)
            _currentIndex++;

        QueueChanged?.Invoke();
    }

    public async Task PlayNextAsync(bool fromAutoEnd = false)
    {
        if (_activeQueue.Count == 0) return;

        if (fromAutoEnd && _settings.Current.Repeat == RepeatMode.One)
        {
            await PlayCurrentAsync();
            return;
        }

        if (_currentIndex + 1 < _activeQueue.Count)
        {
            _currentIndex++;
            await PlayCurrentAsync();
        }
        else if (_settings.Current.Repeat == RepeatMode.All)
        {
            _currentIndex = 0;
            await PlayCurrentAsync();
        }
        else if (!fromAutoEnd)
        {
            _currentIndex = 0;
            await PlayCurrentAsync();
        }
        else
        {
            _audio.Stop();
        }
    }

    public async Task PlayPreviousAsync()
    {
        if (_activeQueue.Count == 0) return;

        if (_audio.Position.TotalSeconds > 4)
        {
            _audio.Seek(TimeSpan.Zero);
            return;
        }

        if (_currentIndex > 0)
            _currentIndex--;
        else if (_settings.Current.Repeat == RepeatMode.All)
            _currentIndex = _activeQueue.Count - 1;

        await PlayCurrentAsync();
    }

    public void ToggleShuffle()
    {
        _settings.Current.Shuffle = !_settings.Current.Shuffle;
        _settings.Save();

        var current = CurrentTrack;
        if (_originalQueue.Count == 0) return;

        if (_settings.Current.Shuffle)
        {
            _activeQueue = current is null
                ? _originalQueue.OrderBy(_ => _rng.Next()).ToList()
                : _originalQueue.Where(t => t.FullId != current.FullId).OrderBy(_ => _rng.Next()).Prepend(current).ToList();
            _currentIndex = current is null ? -1 : 0;
        }
        else
        {
            _activeQueue = [.. _originalQueue];
            _currentIndex = current is null
                ? -1
                : _activeQueue.FindIndex(t => t.FullId == current.FullId);
        }

        QueueChanged?.Invoke();
    }

    public void CycleRepeat()
    {
        _settings.Current.Repeat = _settings.Current.Repeat switch
        {
            RepeatMode.None => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.None
        };
        _settings.Save();
    }

    private async Task PlayCurrentAsync()
    {
        var track = CurrentTrack;
        if (track is null) return;

        await _audio.PlayTrackAsync(track);

        if (_settings.Current.EnableBroadcastStatus)
            _ = _vk.SetBroadcastAsync(track);
    }

    private void OnPrefetchRequested()
    {
        if (_activeQueue.Count == 0) return;
        int nextIdx = _currentIndex + 1;
        if (nextIdx >= _activeQueue.Count)
        {
            if (_settings.Current.Repeat == RepeatMode.All)
                nextIdx = 0;
            else
                return;
        }

        var nextTrack = _activeQueue[nextIdx];
        _ = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(nextTrack.Url))
                await _vk.RefreshTrackUrlAsync(nextTrack);
            await _cache.EnsureCachedAsync(nextTrack);
        });
    }
}
