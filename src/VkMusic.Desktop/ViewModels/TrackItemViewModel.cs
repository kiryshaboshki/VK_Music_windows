using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using VkMusic.Core.Models;
using VkMusic.Desktop.Services;

namespace VkMusic.Desktop.ViewModels;

public sealed class TrackItemViewModel : INotifyPropertyChanged
{
    private BitmapImage? _cover;
    private bool _coverRequested;
    private bool _isPlayingNow;
    private bool _isDownloaded;

    public Track Track { get; }
    public int Index { get; }

    public string Title => Track.Title;
    public string Artist => Track.Artist;
    public string Duration => Track.DurationFormatted;
    public bool IsExplicit => Track.IsExplicit;

    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (_isDownloaded == value) return;
            _isDownloaded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadIcon));
            OnPropertyChanged(nameof(DownloadTooltip));
        }
    }

    public string DownloadIcon => _isDownloaded ? "✓" : "⬇";
    public string DownloadTooltip => _isDownloaded ? "Уже скачано на диск" : "Скачать трек";

    public bool IsPlayingNow
    {
        get => _isPlayingNow;
        set
        {
            if (_isPlayingNow == value) return;
            _isPlayingNow = value;
            OnPropertyChanged();
        }
    }

    public BitmapImage? Cover
    {
        get
        {
            if (!_coverRequested && _cover is null)
            {
                _coverRequested = true;
                _ = LoadCoverAsync();
            }
            return _cover;
        }
    }

    private readonly ImageCacheService _imageCache;

    public TrackItemViewModel(Track track, int index, ImageCacheService imageCache, bool isDownloaded = false)
    {
        Track = track;
        Index = index;
        _imageCache = imageCache;
        _isDownloaded = isDownloaded;
    }

    private async Task LoadCoverAsync()
    {
        var url = Track.CoverThumbUrl ?? Track.CoverUrl;
        if (string.IsNullOrEmpty(url)) return;
        var img = await _imageCache.GetImageAsync(url, decodeWidth: 88);
        if (img is not null)
        {
            _cover = img;
            OnPropertyChanged(nameof(Cover));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
