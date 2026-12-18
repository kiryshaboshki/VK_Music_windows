using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VkMusic.Audio.Dsp;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Audio;

public sealed class AudioEngine : IDisposable
{
    private readonly AudioCacheService _cacheService;
    private readonly VkMusicService _vkService;
    private readonly SettingsService _settings;

    private readonly object _gate = new();
    private readonly WaveFormat _mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

    private WasapiOut? _output;
    private MixingSampleProvider? _mixer;
    private EqualizerSampleProvider? _equalizer;
    private LoudnessNormalizerProvider? _normalizer;
    private SpectrumSampleProvider? _spectrum;
    private VolumeSampleProvider? _masterVolume;

    private ActiveDeck? _currentDeck;
    private ActiveDeck? _fadingDeck;
    private readonly System.Timers.Timer _positionTimer;
    private CancellationTokenSource? _loadCts;
    private bool _trackEndedFired;
    private bool _prefetchFired;
    private bool _disposed;

    public Track? CurrentTrack { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool IsLoading { get; private set; }

    public TimeSpan Position => _currentDeck?.Reader.CurrentTime ?? TimeSpan.Zero;
    public TimeSpan Duration
    {
        get
        {
            var d = _currentDeck?.Reader.TotalTime ?? TimeSpan.Zero;
            if (d > TimeSpan.Zero) return d;
            return CurrentTrack is not null
                ? TimeSpan.FromSeconds(CurrentTrack.DurationSeconds)
                : TimeSpan.Zero;
        }
    }

    public event Action<Track?>? TrackChanged;
    public event Action<bool>? PlaybackStateChanged;
    public event Action<TimeSpan, TimeSpan>? PositionChanged;
    public event Action? TrackEnded;
    public event Action? PrefetchRequested;
    public event Action<string>? TrackLoadFailed;

    public AudioEngine(AudioCacheService cacheService, VkMusicService vkService, SettingsService settings)
    {
        _cacheService = cacheService;
        _vkService = vkService;
        _settings = settings;

        _positionTimer = new System.Timers.Timer(250);
        _positionTimer.Elapsed += OnPositionTimerElapsed;
    }

    public static float ToPerceptualGain(double linear01)
    {
        var v = Math.Clamp(linear01, 0.0, 1.0);
        if (v <= 0.0001) return 0f;
        return (float)Math.Pow(v, 2.6);
    }

    public void ApplySettings()
    {
        if (_masterVolume is not null)
            _masterVolume.Volume = ToPerceptualGain(_settings.Current.Volume);
        if (_equalizer is not null)
        {
            _equalizer.Enabled = _settings.Current.EqualizerEnabled;
            _equalizer.SetBands(_settings.Current.EqualizerBands);
        }
        if (_normalizer is not null)
            _normalizer.Enabled = _settings.Current.NormalizeVolume;
    }

    public void SetVolume(double volume)
    {
        _settings.Current.Volume = Math.Clamp(volume, 0.0, 1.0);
        if (_masterVolume is not null)
            _masterVolume.Volume = ToPerceptualGain(_settings.Current.Volume);
    }

    public void SetVisualizerEnabled(bool enabled)
    {
        if (_spectrum is not null)
            _spectrum.Enabled = enabled;
    }

    public void CopySpectrumBands(float[] destination)
    {
        if (_spectrum is not null && IsPlaying)
            _spectrum.CopyBands(destination);
        else
            Array.Clear(destination);
    }

    public void UpdateEqualizer(bool enabled, float[] bands)
    {
        _settings.Current.EqualizerEnabled = enabled;
        Array.Copy(bands, _settings.Current.EqualizerBands, Math.Min(EqualizerSampleProvider.BandCount, bands.Length));
        if (_equalizer is not null)
        {
            _equalizer.Enabled = enabled;
            _equalizer.SetBands(_settings.Current.EqualizerBands);
        }
    }

    public void SetNormalizeVolume(bool enabled)
    {
        _settings.Current.NormalizeVolume = enabled;
        if (_normalizer is not null)
            _normalizer.Enabled = enabled;
    }

    public async Task PlayTrackAsync(Track track, CancellationToken externalCt = default)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _loadCts.Token;

        IsLoading = true;
        _trackEndedFired = false;
        _prefetchFired = false;
        CurrentTrack = track;
        TrackChanged?.Invoke(track);

        try
        {
            var sourcePathOrUrl = (!string.IsNullOrEmpty(track.Url) && File.Exists(track.Url))
                ? track.Url
                : _cacheService.TryGetCachedPath(track.FullId);
            if (sourcePathOrUrl is null)
            {
                if (string.IsNullOrEmpty(track.Url))
                    await _vkService.RefreshTrackUrlAsync(track);

                if (string.IsNullOrEmpty(track.Url))
                    throw new InvalidOperationException("Трек недоступен (VK не вернул ссылку на аудио).");

                if (track.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    sourcePathOrUrl = await _cacheService.EnsureCachedAsync(track, ct)
                        ?? throw new InvalidOperationException("Не удалось загрузить HLS-поток (.m3u8) трека.");
                }
                else
                {
                    sourcePathOrUrl = track.Url;
                    _ = Task.Run(() => _cacheService.EnsureCachedAsync(track, CancellationToken.None));
                }
            }

            if (ct.IsCancellationRequested)
                return;

            var newDeck = await Task.Run(() => CreateDeck(sourcePathOrUrl), ct);

            if (ct.IsCancellationRequested)
            {
                newDeck.Dispose();
                return;
            }

            lock (_gate)
            {
                EnsureOutputInitialized();

                var crossfade = _settings.Current.CrossfadeSeconds;
                if (_currentDeck is not null && crossfade > 0.2 && IsPlaying)
                {
                    _fadingDeck?.Dispose();
                    _fadingDeck = _currentDeck;
                    _mixer?.RemoveMixerInput(_fadingDeck.OutputProvider);
                    _fadingDeck.FadeProvider.BeginFadeOut(crossfade * 1000.0);
                    _mixer?.AddMixerInput(_fadingDeck.OutputProvider);

                    newDeck.FadeProvider.BeginFadeIn(crossfade * 1000.0);
                    _ = ScheduleDeckCleanupAsync(_fadingDeck, TimeSpan.FromSeconds(crossfade + 0.3));
                }
                else
                {
                    _fadingDeck?.Dispose();
                    _fadingDeck = null;
                    if (_currentDeck is not null)
                    {
                        _mixer?.RemoveMixerInput(_currentDeck.OutputProvider);
                        _currentDeck.Dispose();
                    }
                }

                _currentDeck = newDeck;
                _mixer!.AddMixerInput(newDeck.OutputProvider);

                if (_output!.PlaybackState != PlaybackState.Playing)
                    _output.Play();
            }

            IsPlaying = true;
            _positionTimer.Start();
            PlaybackStateChanged?.Invoke(true);
            PositionChanged?.Invoke(TimeSpan.Zero, Duration);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track selection
        }
        catch (Exception ex)
        {
            IsPlaying = false;
            PlaybackStateChanged?.Invoke(false);
            TrackLoadFailed?.Invoke($"{track.Artist} — {track.Title}: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_output is null || !IsPlaying) return;
            _output.Pause();
            IsPlaying = false;
            _positionTimer.Stop();
        }
        PlaybackStateChanged?.Invoke(false);
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_output is null || _currentDeck is null || IsPlaying) return;
            _output.Play();
            IsPlaying = true;
            _positionTimer.Start();
        }
        PlaybackStateChanged?.Invoke(true);
    }

    public void TogglePlayPause()
    {
        if (IsPlaying) Pause();
        else Resume();
    }

    public void Seek(TimeSpan position)
    {
        lock (_gate)
        {
            if (_currentDeck is null) return;
            var total = _currentDeck.Reader.TotalTime;
            if (total <= TimeSpan.Zero) return;
            var clamped = TimeSpan.FromMilliseconds(Math.Clamp(position.TotalMilliseconds, 0, total.TotalMilliseconds - 100));
            _currentDeck.Reader.CurrentTime = clamped;
            PositionChanged?.Invoke(clamped, Duration);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _positionTimer.Stop();
            _mixer?.RemoveAllMixerInputs();
            _currentDeck?.Dispose();
            _currentDeck = null;
            _fadingDeck?.Dispose();
            _fadingDeck = null;
            _output?.Stop();
            IsPlaying = false;
        }
        PlaybackStateChanged?.Invoke(false);
    }

    private void EnsureOutputInitialized()
    {
        if (_output is not null)
            return;

        _mixer = new MixingSampleProvider(_mixFormat) { ReadFully = true };
        _equalizer = new EqualizerSampleProvider(_mixer)
        {
            Enabled = _settings.Current.EqualizerEnabled
        };
        _equalizer.SetBands(_settings.Current.EqualizerBands);

        _normalizer = new LoudnessNormalizerProvider(_equalizer)
        {
            Enabled = _settings.Current.NormalizeVolume
        };

        _spectrum = new SpectrumSampleProvider(_normalizer);

        _masterVolume = new VolumeSampleProvider(_spectrum)
        {
            Volume = ToPerceptualGain(_settings.Current.Volume)
        };

        _output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
        _output.Init(_masterVolume);
    }

    private ActiveDeck CreateDeck(string sourcePathOrUrl)
    {
        var reader = new MediaFoundationReader(sourcePathOrUrl);
        ISampleProvider sample = reader.ToSampleProvider();

        if (sample.WaveFormat.Channels == 1)
            sample = new MonoToStereoSampleProvider(sample);
        else if (sample.WaveFormat.Channels > 2)
            sample = new MultiplexingSampleProvider([sample], 2);

        if (sample.WaveFormat.SampleRate != _mixFormat.SampleRate)
            sample = new WdlResamplingSampleProvider(sample, _mixFormat.SampleRate);

        var fade = new FadeInOutSampleProvider(sample, initiallySilent: false);
        var eof = new EndOfStreamSampleProvider(fade, OnDeckEndOfStream);
        return new ActiveDeck(reader, fade, eof);
    }

    private void OnDeckEndOfStream(EndOfStreamSampleProvider sender)
    {
        ActiveDeck? current;
        lock (_gate)
        {
            current = _currentDeck;
        }
        if (current is not null && ReferenceEquals(current.OutputProvider, sender) && !_trackEndedFired)
        {
            _trackEndedFired = true;
            _ = Task.Run(() => TrackEnded?.Invoke());
        }
    }

    private async Task ScheduleDeckCleanupAsync(ActiveDeck deck, TimeSpan delay)
    {
        await Task.Delay(delay);
        lock (_gate)
        {
            _mixer?.RemoveMixerInput(deck.OutputProvider);
            deck.Dispose();
            if (ReferenceEquals(_fadingDeck, deck))
                _fadingDeck = null;
        }
    }

    private void OnPositionTimerElapsed(object? sender, System.Timers.ElapsedEventArgs e)
    {
        ActiveDeck? deck;
        lock (_gate)
        {
            deck = _currentDeck;
        }

        if (deck is null || !IsPlaying)
            return;

        var pos = deck.Reader.CurrentTime;
        var dur = Duration;
        PositionChanged?.Invoke(pos, dur);

        if (dur.TotalSeconds > 5)
        {
            if (!_prefetchFired && pos.TotalSeconds >= dur.TotalSeconds * 0.75)
            {
                _prefetchFired = true;
                PrefetchRequested?.Invoke();
            }

            if (!_trackEndedFired && pos.TotalMilliseconds >= dur.TotalMilliseconds - 250)
            {
                _trackEndedFired = true;
                TrackEnded?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _positionTimer.Dispose();
        Stop();
        _output?.Dispose();
    }

    private sealed class ActiveDeck(
        MediaFoundationReader reader,
        FadeInOutSampleProvider fadeProvider,
        EndOfStreamSampleProvider outputProvider) : IDisposable
    {
        public MediaFoundationReader Reader { get; } = reader;
        public FadeInOutSampleProvider FadeProvider { get; } = fadeProvider;
        public EndOfStreamSampleProvider OutputProvider { get; } = outputProvider;

        public void Dispose()
        {
            try { Reader.Dispose(); } catch { }
        }
    }

    private sealed class EndOfStreamSampleProvider(
        ISampleProvider source,
        Action<EndOfStreamSampleProvider> onEnded) : ISampleProvider
    {
        private bool _ended;
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = source.Read(buffer, offset, count);
            if (read == 0 && !_ended)
            {
                _ended = true;
                onEnded(this);
            }
            return read;
        }
    }
}
