using VkMusic.Core.Models;
using Windows.Media;
using Windows.Storage.Streams;
using WinRtMediaPlayer = Windows.Media.Playback.MediaPlayer;

namespace VkMusic.Desktop.Services;

public sealed class SmtcService : IDisposable
{
    private readonly WinRtMediaPlayer _dummyPlayer;
    private readonly SystemMediaTransportControls _smtc;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public SmtcService()
    {
        _dummyPlayer = new WinRtMediaPlayer();
        _dummyPlayer.CommandManager.IsEnabled = false;
        _smtc = _dummyPlayer.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsNextEnabled = true;
        _smtc.IsPreviousEnabled = true;
        _smtc.ButtonPressed += OnButtonPressed;
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play:
                PlayRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Pause:
                PauseRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Next:
                NextRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Previous:
                PreviousRequested?.Invoke();
                break;
        }
    }

    public void UpdateState(bool isPlaying)
    {
        try
        {
            _smtc.PlaybackStatus = isPlaying
                ? MediaPlaybackStatus.Playing
                : MediaPlaybackStatus.Paused;
        }
        catch { }
    }

    public void UpdateTrack(Track? track)
    {
        try
        {
            if (track is null)
            {
                _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                return;
            }

            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = track.Title;
            updater.MusicProperties.Artist = track.Artist;

            if (!string.IsNullOrEmpty(track.CoverUrl) && Uri.TryCreate(track.CoverUrl, UriKind.Absolute, out var uri))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            else
                updater.Thumbnail = null;

            updater.Update();
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            _smtc.ButtonPressed -= OnButtonPressed;
            _smtc.IsEnabled = false;
            _dummyPlayer.Dispose();
        }
        catch { }
    }
}
