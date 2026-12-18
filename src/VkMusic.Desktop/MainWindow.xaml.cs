using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using VkMusic.Audio;
using VkMusic.Audio.Dsp;
using VkMusic.Core.Models;
using VkMusic.Core.Services;
using VkMusic.Desktop.Services;
using VkMusic.Desktop.ViewModels;
using VkMusic.Desktop.Views;
using Forms = System.Windows.Forms;

namespace VkMusic.Desktop;

public partial class MainWindow : Window
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly VkMusicService _vk;
    private readonly AudioEngine _audio;
    private readonly AudioCacheService _cache;
    private readonly LibraryCacheService _libraryCache;
    private readonly StatsService _stats;
    private readonly SettingsService _settings;
    private readonly SecureTokenStore _tokenStore;
    private readonly ImageCacheService _imageCache;
    private readonly PlaybackQueueService _queue;
    private readonly GlobalHotkeyService _hotkeys;
    private readonly DiscordRpcService _discord;
    private readonly SmtcService _smtc;

    private readonly ObservableCollection<TrackItemViewModel> _displayedTracks = [];
    private readonly Slider[] _eqSliders = new Slider[24];
    private readonly Border[] _bottomSpectrumBars = new Border[16];
    private readonly float[] _spectrumBuffer = new float[16];
    private readonly DispatcherTimer _ramTimer;
    private readonly DispatcherTimer _vizTimer;
    private Forms.NotifyIcon? _trayIcon;
    private MiniOverlayWindow? _overlay;
    private GamingToastWindow? _toast;
    private AmbientWindow? _ambient;

    private string _currentSection = "MyMusic";
    private bool _isSeeking;
    private bool _isInitializedUi;
    private bool _suppressEqEvents;
    private bool _suppressAccentEvents;
    private bool _isLoadingMore;
    private bool _hasMoreTracks;
    private bool _isDucked;
    private double _volumeBeforeDuck = 0.7;
    private double _volumeBeforeMute = 0.7;
    private string? _rebindingAction;
    private System.Windows.Point _dragStartPoint;
    private CancellationTokenSource? _sectionCts;
    private CancellationTokenSource? _downloadCts;
    private volatile bool _downloadPaused;
    private List<Track> _currentSourceTracks = [];
    private List<Playlist>? _cachedUserPlaylists;
    private Playlist? _openedPlaylist;

    public event Action? SwitchAccountRequested;

    public MainWindow(
        VkMusicService vk,
        AudioEngine audio,
        AudioCacheService cache,
        LibraryCacheService libraryCache,
        StatsService stats,
        SettingsService settings,
        SecureTokenStore tokenStore,
        ImageCacheService imageCache,
        PlaybackQueueService queue,
        GlobalHotkeyService hotkeys,
        DiscordRpcService discord,
        SmtcService smtc)
    {
        _vk = vk;
        _audio = audio;
        _cache = cache;
        _libraryCache = libraryCache;
        _stats = stats;
        _settings = settings;
        _tokenStore = tokenStore;
        _imageCache = imageCache;
        _queue = queue;
        _hotkeys = hotkeys;
        _discord = discord;
        _smtc = smtc;

        InitializeComponent();
        TracksListBox.ItemsSource = _displayedTracks;

        BuildEqualizerUi();
        BuildBottomVisualizerUi();
        LoadSettingsToUi();
        WireEvents();
        SetupTrayIcon();

        _ramTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _ramTimer.Tick += (_, _) =>
        {
            UpdateRamBadge();
            if (_audio.IsPlaying && _audio.CurrentTrack is not null)
                _stats.AddListenSeconds(_audio.CurrentTrack, 5);
        };
        _ramTimer.Start();
        UpdateRamBadge();

        _vizTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _vizTimer.Tick += OnVisualizerTick;
        _vizTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        ThemeManager.ApplyTheme(_settings.Current.Theme, this);

        _hotkeys.Attach(hwnd, _settings.Current.Hotkeys);
        _ = LoadSectionAsync("MyMusic");

        if (_settings.Current.ShowMiniOverlay)
            ShowOrCreateOverlay();
    }

    private void WireEvents()
    {
        _audio.TrackChanged += track => Dispatcher.InvokeAsync(() => OnTrackChanged(track));
        _audio.PlaybackStateChanged += playing => Dispatcher.InvokeAsync(() => OnPlaybackStateChanged(playing));
        _audio.PositionChanged += (pos, dur) => Dispatcher.InvokeAsync(() => OnPositionChanged(pos, dur));
        _audio.TrackLoadFailed += err => Dispatcher.InvokeAsync(() =>
        {
            ContentStatusText.Text = $"Ошибка воспроизведения: {err}";
            ContentStatusText.Visibility = Visibility.Visible;
        });

        _queue.QueueChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (_currentSection == "Queue")
                DisplayTracks(_queue.Queue);
        });

        _hotkeys.HotkeyPressed += OnGlobalHotkey;

        _smtc.PlayRequested += () => Dispatcher.Invoke(_audio.Resume);
        _smtc.PauseRequested += () => Dispatcher.Invoke(_audio.Pause);
        _smtc.NextRequested += () => Dispatcher.Invoke(() => _ = _queue.PlayNextAsync());
        _smtc.PreviousRequested += () => Dispatcher.Invoke(() => _ = _queue.PlayPreviousAsync());
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = Environment.ProcessPath is not null
                ? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath)
                : System.Drawing.SystemIcons.Application,
            Text = "VK Music",
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть VK Music", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("Пауза / Воспроизведение", null, (_, _) => Dispatcher.Invoke(_audio.TogglePlayPause));
        menu.Items.Add("Следующий трек", null, (_, _) => Dispatcher.Invoke(() => _ = _queue.PlayNextAsync()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _audio.SetVisualizerEnabled(true);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && _settings.Current.MinimizeToTray)
        {
            Hide();
            _audio.SetVisualizerEnabled(_ambient?.IsVisible == true);
            if (_settings.Current.GameModeEnabled)
            {
                _imageCache.Clear();
                MemoryTrimmer.TrimWorkingSet(aggressive: true);
            }
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_settings.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _audio.SetVisualizerEnabled(_ambient?.IsVisible == true);
            if (_settings.Current.GameModeEnabled)
            {
                _imageCache.Clear();
                MemoryTrimmer.TrimWorkingSet(aggressive: true);
            }
            return;
        }
        base.OnClosing(e);
    }

    private void ExitApplication()
    {
        _settings.Current.MinimizeToTray = false;
        _settings.Save();
        _vizTimer.Stop();
        _trayIcon?.Dispose();
        _overlay?.Close();
        _toast?.Close();
        _ambient?.Close();
        _hotkeys.Dispose();
        _smtc.Dispose();
        _discord.Dispose();
        _audio.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private void BuildEqualizerUi()
    {
        var labels = EqualizerPresets.Labels;
        for (int i = 0; i < 24; i++)
        {
            int idx = i;
            var panel = new Grid { Margin = new Thickness(1, 0, 1, 0) };
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var slider = new Slider
            {
                Orientation = System.Windows.Controls.Orientation.Vertical,
                Minimum = -12,
                Maximum = 12,
                Value = _settings.Current.EqualizerBands[i],
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                TickFrequency = 1,
                IsSnapToTickEnabled = true
            };
            slider.ValueChanged += (_, e) =>
            {
                if (_suppressEqEvents) return;
                _settings.Current.EqualizerBands[idx] = (float)e.NewValue;
                _audio.UpdateEqualizer(_settings.Current.EqualizerEnabled, _settings.Current.EqualizerBands);
                _settings.Save();
            };

            var lbl = new TextBlock
            {
                Text = labels[i],
                FontSize = 9.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0)
            };

            Grid.SetRow(slider, 0);
            Grid.SetRow(lbl, 1);
            panel.Children.Add(slider);
            panel.Children.Add(lbl);
            EqBandsGrid.Children.Add(panel);
            _eqSliders[i] = slider;
        }

        EqPresetCombo.ItemsSource = EqualizerPresets.Presets.Keys;
        EqPresetCombo.SelectedItem = _settings.Current.EqualizerPreset;
    }

    private void BuildBottomVisualizerUi()
    {
        for (int i = 0; i < 16; i++)
        {
            var bar = new Border
            {
                Width = 3,
                Height = 2,
                CornerRadius = new CornerRadius(1.5),
                Background = (Brush)Resources["DynamicAccentBrush"],
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            _bottomSpectrumBars[i] = bar;
            BottomSpectrumGrid.Children.Add(bar);
        }
    }

    private void OnVisualizerTick(object? sender, EventArgs e)
    {
        bool anyVisible = IsVisible || (_ambient?.IsVisible == true);
        if (!anyVisible || !_audio.IsPlaying)
        {
            for (int i = 0; i < 16; i++)
                _bottomSpectrumBars[i].Height = 2;
            return;
        }

        _audio.CopySpectrumBands(_spectrumBuffer);
        var accent = (Brush)Resources["DynamicAccentBrush"];
        if (IsVisible)
        {
            for (int i = 0; i < 16; i++)
            {
                _bottomSpectrumBars[i].Height = 2 + _spectrumBuffer[i] * 18;
                _bottomSpectrumBars[i].Background = accent;
            }
        }
        if (_ambient?.IsVisible == true)
            _ambient.UpdateSpectrum(_spectrumBuffer);
    }

    private void LoadSettingsToUi()
    {
        UserNameText.Text = _vk.CurrentAccount?.FullName ?? "Пользователь VK";
        VolumeSlider.Value = _settings.Current.Volume * 100.0;
        EqEnabledCheck.IsChecked = _settings.Current.EqualizerEnabled;
        NormalizeCheck.IsChecked = _settings.Current.NormalizeVolume;
        CrossfadeSlider.Value = _settings.Current.CrossfadeSeconds;
        CrossfadeLabel.Text = $"Плавный переход (Crossfade): {_settings.Current.CrossfadeSeconds:0.0} сек";

        GameModeCheck.IsChecked = _settings.Current.GameModeEnabled;
        MinimizeTrayCheck.IsChecked = _settings.Current.MinimizeToTray;
        MiniOverlayCheck.IsChecked = _settings.Current.ShowMiniOverlay;
        OverlayClickThroughCheck.IsChecked = _settings.Current.OverlayClickThrough;
        DiscordRpcCheck.IsChecked = _settings.Current.EnableDiscordRpc;
        BroadcastCheck.IsChecked = _settings.Current.EnableBroadcastStatus;
        CacheEnabledCheck.IsChecked = _settings.Current.CacheEnabled;
        AskFolderCheck.IsChecked = _settings.Current.AskFolderOnDownload;
        EmbedTagsCheck.IsChecked = _settings.Current.EmbedTagsOnDownload;
        DownloadFolderBox.Text = _settings.Current.DownloadFolder;
        ThemeCombo.SelectedIndex = string.Equals(_settings.Current.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        foreach (ComboBoxItem item in CacheLimitCombo.Items)
        {
            if (item.Tag?.ToString() == _settings.Current.MaxCacheSizeMb.ToString())
            {
                CacheLimitCombo.SelectedItem = item;
                break;
            }
        }
        if (CacheLimitCombo.SelectedItem is null)
            CacheLimitCombo.SelectedIndex = 2;

        AccentAutoRadio.IsChecked = _settings.Current.DynamicAccentFromCover;
        AccentCustomRadio.IsChecked = !_settings.Current.DynamicAccentFromCover;
        RgbPickerPanel.IsEnabled = !_settings.Current.DynamicAccentFromCover;
        RgbPickerPanel.Opacity = _settings.Current.DynamicAccentFromCover ? 0.5 : 1.0;

        var customColor = ThemeManager.ParseHexColor(_settings.Current.CustomAccentHex);
        SyncRgbSliders(customColor);
        if (!_settings.Current.DynamicAccentFromCover)
            ApplyAccentToWindow(customColor);

        UpdatePlaybackModeButtons();
        UpdateCacheSizeText();
        RefreshHotkeysEditor();
        GameModeBadge.Text = _settings.Current.GameModeEnabled ? "Игровой режим: ВКЛ" : "Игровой режим: ВЫКЛ";
        _isInitializedUi = true;
    }

    private sealed class HotkeyRow(string action, string label, string displayText)
    {
        public string Action { get; } = action;
        public string Label { get; } = label;
        public string DisplayText { get; } = displayText;
    }

    private void RefreshHotkeysEditor()
    {
        var labels = new Dictionary<string, string>
        {
            ["PlayPause"] = "Пауза / Воспроизведение",
            ["NextTrack"] = "Следующий трек",
            ["PrevTrack"] = "Предыдущий трек",
            ["VolumeUp"] = "Громкость плеера +5%",
            ["VolumeDown"] = "Громкость плеера -5%",
            ["DuckVolume"] = "Приглушить для войса (15%)",
            ["ToggleOverlay"] = "Показать / скрыть мини-оверлей",
            ["LikeTrack"] = "Добавить текущий трек"
        };

        var rows = new List<HotkeyRow>();
        foreach (var (action, label) in labels)
        {
            var text = _settings.Current.Hotkeys.TryGetValue(action, out var b) ? b.DisplayText : "Не задано";
            if (_rebindingAction == action) text = "Нажмите клавиши...";
            rows.Add(new HotkeyRow(action, label, text));
        }
        HotkeysEditorList.ItemsSource = rows;
    }

    private void RebindHotkey_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HotkeyRow row) return;
        _rebindingAction = row.Action;
        RefreshHotkeysEditor();
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_rebindingAction is not null)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
                return;

            e.Handled = true;
            if (key == Key.Escape)
            {
                _rebindingAction = null;
                RefreshHotkeysEditor();
                return;
            }

            uint mods = 0;
            var parts = new List<string>();
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { mods |= 2; parts.Add("Ctrl"); }
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) { mods |= 1; parts.Add("Alt"); }
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) { mods |= 4; parts.Add("Shift"); }

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            parts.Add(key.ToString());

            _settings.Current.Hotkeys[_rebindingAction] = new HotkeyBinding
            {
                Modifiers = mods,
                VirtualKey = vk,
                DisplayText = string.Join("+", parts)
            };
            _settings.Save();
            _hotkeys.RegisterAll(_settings.Current.Hotkeys);
            _rebindingAction = null;
            RefreshHotkeysEditor();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void UpdateRamBadge()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var mb = proc.WorkingSet64 / (1024.0 * 1024.0);
            RamUsageText.Text = $"ОЗУ: {mb:0} МБ";
        }
        catch { }
    }

    private void UpdateCacheSizeText()
    {
        var mb = _cache.GetCacheSizeBytes() / (1024.0 * 1024.0);
        CacheSizeText.Text = $"Занято кэшем: {mb:0.0} МБ";
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string section)
            return;

        _ = LoadSectionAsync(section);
    }

    private async Task LoadSectionAsync(string section)
    {
        _sectionCts?.Cancel();
        _sectionCts?.Dispose();
        _sectionCts = new CancellationTokenSource();
        var ct = _sectionCts.Token;

        _currentSection = section;
        _openedPlaylist = null;
        BackPlaylistBtn.Visibility = Visibility.Collapsed;
        DownloadPlaylistBtn.Visibility = Visibility.Collapsed;
        CreatePlaylistBtn.Visibility = Visibility.Collapsed;

        TracksListBox.Visibility = Visibility.Collapsed;
        PlaylistsView.Visibility = Visibility.Collapsed;
        LyricsView.Visibility = Visibility.Collapsed;
        EqualizerView.Visibility = Visibility.Collapsed;
        StatsView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        ContentStatusText.Visibility = Visibility.Collapsed;

        switch (section)
        {
            case "MyMusic":
                SectionTitle.Text = "Моя музыка";
                _hasMoreTracks = true;
                await LoadTracksWithCacheAsync("my_music", () => _vk.GetMyAudioAsync(60), ct);
                break;
            case "Playlists":
                SectionTitle.Text = "Плейлисты";
                CreatePlaylistBtn.Visibility = Visibility.Visible;
                await LoadPlaylistsAsync(ct);
                break;
            case "Downloaded":
                SectionTitle.Text = "Скачанные (офлайн)";
                LoadDownloadedPlaylists();
                break;
            case "Recommendations":
                SectionTitle.Text = "Рекомендации";
                _hasMoreTracks = true;
                await LoadTracksAsync(() => _vk.GetRecommendationsAsync(60), ct);
                break;
            case "Mix":
                SectionTitle.Text = "Микс дня";
                _hasMoreTracks = false;
                await LoadTracksAsync(() => _vk.GetStreamMixAudiosAsync("common", 80), ct);
                break;
            case "Search":
                SectionTitle.Text = string.IsNullOrWhiteSpace(SearchBox.Text)
                    ? "Популярное (Поиск)"
                    : $"Поиск: {SearchBox.Text}";
                _hasMoreTracks = !string.IsNullOrWhiteSpace(SearchBox.Text);
                await LoadTracksAsync(() => string.IsNullOrWhiteSpace(SearchBox.Text)
                    ? _vk.GetPopularAsync(60)
                    : _vk.SearchAudioAsync(SearchBox.Text, 60), ct);
                break;
            case "Queue":
                SectionTitle.Text = "Очередь воспроизведения";
                _hasMoreTracks = false;
                DisplayTracks(_queue.Queue);
                TracksListBox.Visibility = Visibility.Visible;
                break;
            case "Lyrics":
                SectionTitle.Text = "Текст песни";
                LyricsView.Visibility = Visibility.Visible;
                await LoadCurrentTrackLyricsAsync();
                break;
            case "Equalizer":
                SectionTitle.Text = "Эквалайзер и звук";
                EqualizerView.Visibility = Visibility.Visible;
                break;
            case "Stats":
                SectionTitle.Text = "Моя статистика";
                LoadStatsView();
                StatsView.Visibility = Visibility.Visible;
                break;
            case "Settings":
                SectionTitle.Text = "Настройки";
                UpdateCacheSizeText();
                SettingsView.Visibility = Visibility.Visible;
                break;
        }
    }

    private async Task LoadTracksWithCacheAsync(string cacheKey, Func<Task<List<Track>>> loader, CancellationToken ct)
    {
        var userId = _vk.CurrentAccount?.UserId ?? 0;
        var cached = userId > 0 ? _libraryCache.LoadTracks(userId, cacheKey) : null;
        if (cached is { Count: > 0 } && !ct.IsCancellationRequested)
        {
            DisplayTracks(cached);
            TracksListBox.Visibility = Visibility.Visible;
            ContentStatusText.Visibility = Visibility.Collapsed;
        }
        else if (!ct.IsCancellationRequested)
        {
            ContentStatusText.Text = "Загрузка треков...";
            ContentStatusText.Visibility = Visibility.Visible;
        }

        try
        {
            var fresh = await loader();
            if (ct.IsCancellationRequested || _currentSection != "MyMusic") return;
            DisplayTracks(fresh);
            ContentStatusText.Visibility = fresh.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (fresh.Count == 0)
                ContentStatusText.Text = "Треки не найдены.";
            TracksListBox.Visibility = Visibility.Visible;
            if (userId > 0)
                _libraryCache.SaveTracks(userId, cacheKey, fresh);
            if (_settings.Current.GameModeEnabled)
                MemoryTrimmer.TrimWorkingSet(aggressive: false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && _currentSection == "MyMusic" && (cached is null or { Count: 0 }))
            {
                ContentStatusText.Text = $"Ошибка загрузки: {ex.Message}";
                ContentStatusText.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task LoadTracksAsync(Func<Task<List<Track>>> loader, CancellationToken ct = default)
    {
        ContentStatusText.Text = "Загрузка треков...";
        ContentStatusText.Visibility = Visibility.Visible;
        try
        {
            var tracks = await loader();
            if (ct.IsCancellationRequested) return;
            if ((_currentSection is "Playlists" or "Downloaded") && _openedPlaylist is null) return;

            DisplayTracks(tracks);
            ContentStatusText.Visibility = tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (tracks.Count == 0)
                ContentStatusText.Text = "Треки не найдены.";
            TracksListBox.Visibility = Visibility.Visible;
            if (_settings.Current.GameModeEnabled)
                MemoryTrimmer.TrimWorkingSet(aggressive: false);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ContentStatusText.Text = $"Ошибка загрузки: {ex.Message}";
            ContentStatusText.Visibility = Visibility.Visible;
        }
    }

    private void DisplayTracks(IReadOnlyList<Track> tracks)
    {
        _currentSourceTracks = [.. tracks];
        ApplyLocalFilter();
    }

    private void ApplyLocalFilter()
    {
        var query = LocalFilterBox.Text.Trim();
        var downloaded = _cache.BuildDownloadedIndex(_settings.Current.DownloadFolder);
        _displayedTracks.Clear();
        for (int i = 0; i < _currentSourceTracks.Count; i++)
        {
            var t = _currentSourceTracks[i];
            if (string.IsNullOrEmpty(query)
                || t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || t.Artist.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                bool isDl = (_currentSection == "Downloaded")
                    || downloaded.Contains(AudioCacheService.GetTrackBaseFileName(t));
                _displayedTracks.Add(new TrackItemViewModel(t, i, _imageCache, isDl));
            }
        }
    }

    private void LocalFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyLocalFilter();
    }

    private async void TracksListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_hasMoreTracks || _isLoadingMore || _currentSourceTracks.Count == 0)
            return;

        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 120)
            return;

        _isLoadingMore = true;
        try
        {
            int offset = _currentSourceTracks.Count;
            List<Track> more = _currentSection switch
            {
                "MyMusic" => await _vk.GetMyAudioAsync(60, offset),
                "Recommendations" => await _vk.GetRecommendationsAsync(60, offset),
                "Search" when !string.IsNullOrWhiteSpace(SearchBox.Text) => await _vk.SearchAudioAsync(SearchBox.Text, 60, offset),
                "Playlists" when _openedPlaylist is not null => await _vk.GetPlaylistTracksAsync(_openedPlaylist.OwnerId, _openedPlaylist.Id, _openedPlaylist.AccessKey, 60, offset),
                _ => []
            };

            if (more.Count < 10)
                _hasMoreTracks = false;

            foreach (var t in more)
            {
                int idx = _currentSourceTracks.Count;
                _currentSourceTracks.Add(t);
                bool isDl = _cache.FindExistingDownloadedFile(t, _settings.Current.DownloadFolder) is not null;
                _displayedTracks.Add(new TrackItemViewModel(t, idx, _imageCache, isDl));
            }
        }
        catch { }
        finally
        {
            _isLoadingMore = false;
        }
    }

    private async Task LoadPlaylistsAsync(CancellationToken ct = default)
    {
        ContentStatusText.Text = "Загрузка плейлистов...";
        ContentStatusText.Visibility = Visibility.Visible;
        try
        {
            var playlists = await _vk.GetPlaylistsAsync(60);
            if (ct.IsCancellationRequested || _currentSection != "Playlists") return;
            _cachedUserPlaylists = playlists;
            PlaylistsItems.ItemsSource = playlists;
            ContentStatusText.Visibility = playlists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (playlists.Count == 0)
                ContentStatusText.Text = "Плейлисты не найдены.";
            PlaylistsView.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ContentStatusText.Text = $"Ошибка загрузки плейлистов: {ex.Message}";
            ContentStatusText.Visibility = Visibility.Visible;
        }
    }

    private void LoadDownloadedPlaylists()
    {
        var playlists = _cache.ScanDownloadedPlaylists(_settings.Current.DownloadFolder);
        PlaylistsItems.ItemsSource = playlists;
        PlaylistsView.Visibility = Visibility.Visible;
        ContentStatusText.Visibility = playlists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (playlists.Count == 0)
            ContentStatusText.Text = $"В папке '{_settings.Current.DownloadFolder}' пока нет скачанных треков или плейлистов.";
    }

    private async void PlaylistCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Playlist playlist) return;
        _openedPlaylist = playlist;
        PlaylistsView.Visibility = Visibility.Collapsed;
        BackPlaylistBtn.Visibility = Visibility.Visible;
        SectionTitle.Text = playlist.Title;

        if (_currentSection == "Downloaded" || playlist.OwnerId == -1)
        {
            _hasMoreTracks = false;
            DownloadPlaylistBtn.Visibility = Visibility.Collapsed;
            DisplayTracks(playlist.Tracks);
            TracksListBox.Visibility = Visibility.Visible;
            return;
        }

        _hasMoreTracks = true;
        DownloadPlaylistBtn.Visibility = Visibility.Visible;
        await LoadTracksAsync(() => _vk.GetPlaylistTracksAsync(playlist.OwnerId, playlist.Id, playlist.AccessKey, 60));
    }

    private void BackPlaylist_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadSectionAsync(_currentSection == "Downloaded" ? "Downloaded" : "Playlists");
    }

    private string? PickDownloadFolderIfNeeded()
    {
        if (!_settings.Current.AskFolderOnDownload)
            return _settings.Current.DownloadFolder;

        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Куда сохранить музыку?",
            SelectedPath = _settings.Current.DownloadFolder,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return null;

        _settings.Current.DownloadFolder = dlg.SelectedPath;
        DownloadFolderBox.Text = dlg.SelectedPath;
        _settings.Save();
        return dlg.SelectedPath;
    }

    private async Task WaitIfDownloadPausedAsync(CancellationToken ct)
    {
        while (_downloadPaused)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct);
        }
    }

    private void DownloadPause_Click(object sender, RoutedEventArgs e)
    {
        _downloadPaused = !_downloadPaused;
        DownloadPauseBtn.Content = _downloadPaused ? "▶ Продолжить" : "⏸ Пауза";
    }

    private void DownloadCancel_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
    }

    private async void DownloadPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_openedPlaylist is null || _currentSourceTracks.Count == 0) return;

        var playlist = _openedPlaylist;
        var playlistTitle = playlist.Title;
        var targetFolder = PickDownloadFolderIfNeeded();
        if (targetFolder is null) return;

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;
        _downloadPaused = false;

        DownloadPlaylistBtn.IsEnabled = false;
        DownloadPauseBtn.Content = "⏸ Пауза";
        DownloadProgressBar.Value = 0;
        DownloadStatusText.Text = $"Загрузка полного списка треков «{playlistTitle}»...";
        DownloadBar.Visibility = Visibility.Visible;

        try
        {
            var tracksSnapshot = playlist.OwnerId > 0 || playlist.OwnerId < -1
                ? await _vk.GetAllPlaylistTracksAsync(playlist.OwnerId, playlist.Id, playlist.AccessKey, ct)
                : _currentSourceTracks.ToList();
            if (tracksSnapshot.Count == 0)
                tracksSnapshot = _currentSourceTracks.ToList();

            var count = await _cache.DownloadPlaylistAsync(
                playlistTitle,
                tracksSnapshot,
                targetFolder,
                t => _vk.RefreshTrackUrlAsync(t),
                (done, total, currentName) => Dispatcher.Invoke(() =>
                {
                    DownloadProgressBar.Value = total > 0 ? done * 100.0 / total : 0;
                    DownloadStatusText.Text = $"Скачивание «{playlistTitle}» ({done}/{total}): {currentName}";
                }),
                WaitIfDownloadPausedAsync,
                ct);

            foreach (var vm in _displayedTracks)
                vm.IsDownloaded = true;
            ShowGamingToast("💾", "Плейлист скачан", $"{playlistTitle} ({count} треков)");
        }
        catch (OperationCanceledException)
        {
            ShowGamingToast("✕", "Скачивание отменено", playlistTitle);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка скачивания плейлиста: {ex.Message}", "VK Music");
        }
        finally
        {
            DownloadBar.Visibility = Visibility.Collapsed;
            DownloadPlaylistBtn.IsEnabled = true;
        }
    }

    private async void TracksListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        await PlayTrackFromViewModelAsync(vm);
    }

    private async void TrackPlay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TrackItemViewModel vm) return;
        TracksListBox.SelectedItem = vm;
        await PlayTrackFromViewModelAsync(vm);
    }

    private async Task PlayTrackFromViewModelAsync(TrackItemViewModel vm)
    {
        if (_currentSection == "Queue")
            await _queue.PlayIndexAsync(vm.Index);
        else
            await _queue.PlayFromListAsync(_currentSourceTracks, vm.Index);
    }

    private async void PlayAllShuffled_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSourceTracks.Count == 0) return;
        if (!_settings.Current.Shuffle)
        {
            _settings.Current.Shuffle = true;
            _settings.Save();
            UpdatePlaybackModeButtons();
        }
        await _queue.PlayFromListAsync(_currentSourceTracks, 0);
    }

    private async void TrackToggleAdd_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TrackItemViewModel vm) return;
        await ToggleTrackLibraryAsync(vm.Track);
    }

    private async void PlayerLike_Click(object sender, RoutedEventArgs e)
    {
        if (_audio.CurrentTrack is null) return;
        await ToggleTrackLibraryAsync(_audio.CurrentTrack);
    }

    private async Task ToggleTrackLibraryAsync(Track track)
    {
        try
        {
            if (track.IsAdded)
            {
                await _vk.DeleteTrackAsync(track);
                ShowGamingToast("💔", "Удалено из Моей музыки", track.Title);
            }
            else
            {
                await _vk.AddTrackAsync(track);
                ShowGamingToast("♥", "Добавлено в Мою музыку", track.Title);
            }

            foreach (var item in _displayedTracks)
            {
                if (item.Track.FullId == track.FullId)
                {
                    item.Track.IsAdded = track.IsAdded;
                    item.RefreshAddedState();
                }
            }
            UpdateLikeButton();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Не удалось обновить Мою музыку: {ex.Message}", "VK Music");
        }
    }

    private async void TrackDownload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TrackItemViewModel vm) return;

        var targetFolder = PickDownloadFolderIfNeeded();
        if (targetFolder is null) return;

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;
        _downloadPaused = false;

        DownloadPauseBtn.Content = "⏸ Пауза";
        DownloadProgressBar.Value = 25;
        DownloadStatusText.Text = $"Скачивание: {vm.Artist} — {vm.Title}";
        DownloadBar.Visibility = Visibility.Visible;

        try
        {
            if (string.IsNullOrEmpty(vm.Track.Url))
                await _vk.RefreshTrackUrlAsync(vm.Track);

            await WaitIfDownloadPausedAsync(ct);
            var path = await _cache.DownloadToFolderAsync(vm.Track, targetFolder, ct);
            vm.IsDownloaded = true;
            DownloadProgressBar.Value = 100;
            ShowGamingToast("💾", "Трек скачан", Path.GetFileName(path));
        }
        catch (OperationCanceledException)
        {
            ShowGamingToast("✕", "Скачивание отменено");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка скачивания: {ex.Message}", "VK Music");
        }
        finally
        {
            DownloadBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnTrackChanged(Track? track)
    {
        PlayerTitle.Text = track?.Title ?? "Выберите трек";
        PlayerArtist.Text = track?.Artist ?? "VK Music";
        UpdateLikeButton();

        if (_trayIcon is not null && track is not null)
        {
            var trayText = $"{track.Artist} — {track.Title}";
            _trayIcon.Text = trayText.Length > 63 ? trayText[..62] + "…" : trayText;
        }

        var cover = track is not null
            ? await _imageCache.GetImageAsync(track.CoverUrl ?? track.CoverThumbUrl, decodeWidth: 256)
            : null;
        PlayerCover.Source = cover;

        if (track is not null)
            _stats.RecordTrackStarted(track);

        var accent = _settings.Current.DynamicAccentFromCover
            ? ImageCacheService.ExtractDominantColor(cover)
            : ThemeManager.ParseHexColor(_settings.Current.CustomAccentHex);
        ApplyAccentToWindow(accent);

        _smtc.UpdateTrack(track);
        _discord.UpdatePresence(track, _audio.IsPlaying);
        _overlay?.UpdateTrack(track, cover);

        if (_ambient is not null)
        {
            _ambient.UpdateTrack(track, cover, accent);
            if (track is not null && _ambient.IsVisible)
            {
                var lyrics = await _vk.GetLyricsResultAsync(track);
                _ambient.UpdateLyrics(lyrics);
            }
        }

        if (_currentSection == "Lyrics")
            await LoadCurrentTrackLyricsAsync();
    }

    private void OnPlaybackStateChanged(bool isPlaying)
    {
        PlayPauseBtn.Content = isPlaying ? "⏸" : "▶";
        _smtc.UpdateState(isPlaying);
        _discord.UpdatePresence(_audio.CurrentTrack, isPlaying);
        _overlay?.UpdateState(isPlaying);
        _ambient?.UpdateState(isPlaying);
    }

    private void OnPositionChanged(TimeSpan pos, TimeSpan dur)
    {
        CurrentTimeText.Text = pos.ToString(@"m\:ss");
        TotalTimeText.Text = dur.ToString(@"m\:ss");

        if (!_isSeeking && dur.TotalSeconds > 0)
            SeekSlider.Value = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds * 100.0, 0, 100);

        _overlay?.UpdateProgress(pos, dur);
        _ambient?.UpdateProgress(pos, dur);
    }

    private async Task LoadCurrentTrackLyricsAsync()
    {
        var track = _audio.CurrentTrack;
        if (track is null)
        {
            LyricsHeader.Text = "Текст песни";
            LyricsBody.Text = "Включите трек, чтобы увидеть текст.";
            return;
        }

        LyricsHeader.Text = $"{track.Artist} — {track.Title}";
        LyricsBody.Text = "Загрузка текста...";
        var text = await _vk.GetLyricsAsync(track);
        LyricsBody.Text = string.IsNullOrWhiteSpace(text) ? "Текст для этого трека не найден." : text;
    }

    private void UpdateLikeButton()
    {
        var added = _audio.CurrentTrack?.IsAdded ?? false;
        PlayerLikeBtn.Foreground = added
            ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            : new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
    }

    private void UpdatePlaybackModeButtons()
    {
        ShuffleBtn.Foreground = _settings.Current.Shuffle
            ? (Brush)Resources["DynamicAccentBrush"]
            : new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));

        RepeatBtn.Content = _settings.Current.Repeat == RepeatMode.One ? "🔂" : "🔁";
        RepeatBtn.Foreground = _settings.Current.Repeat != RepeatMode.None
            ? (Brush)Resources["DynamicAccentBrush"]
            : new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
    }

    private void ShowGamingToast(string icon, string title, string? subtitle = null)
    {
        _toast ??= new GamingToastWindow();
        _toast.ShowToast(icon, title, subtitle);
    }

    private void OnGlobalHotkey(string action)
    {
        switch (action)
        {
            case "PlayPause":
                _audio.TogglePlayPause();
                ShowGamingToast(_audio.IsPlaying ? "▶" : "⏸", _audio.IsPlaying ? "Воспроизведение" : "Пауза", _audio.CurrentTrack?.Title);
                break;
            case "NextTrack":
                _ = _queue.PlayNextAsync();
                break;
            case "PrevTrack":
                _ = _queue.PlayPreviousAsync();
                break;
            case "VolumeUp":
                _isDucked = false;
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + (VolumeSlider.Value < 20 ? 2 : 5));
                ShowGamingToast("🔊", $"Громкость: {VolumeSlider.Value:0}%");
                break;
            case "VolumeDown":
                _isDucked = false;
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - (VolumeSlider.Value <= 20 ? 2 : 5));
                ShowGamingToast("🔉", $"Громкость: {VolumeSlider.Value:0}%");
                break;
            case "DuckVolume":
                if (!_isDucked)
                {
                    _volumeBeforeDuck = VolumeSlider.Value;
                    _isDucked = true;
                    double duckTarget = _volumeBeforeDuck > 0
                        ? Math.Min(15, Math.Max(1, Math.Round(_volumeBeforeDuck * 0.3)))
                        : 0;
                    VolumeSlider.Value = duckTarget;
                    ShowGamingToast("🎙", $"Приглушено для войса ({VolumeSlider.Value:0}%)");
                }
                else
                {
                    _isDucked = false;
                    VolumeSlider.Value = _volumeBeforeDuck;
                    ShowGamingToast("🔊", $"Громкость восстановлена: {VolumeSlider.Value:0}%");
                }
                break;
            case "ToggleOverlay":
                ToggleOverlay_Click(this, new RoutedEventArgs());
                break;
            case "LikeTrack":
                PlayerLike_Click(this, new RoutedEventArgs());
                ShowGamingToast("♥", _audio.CurrentTrack?.IsAdded == true ? "Удалено из Моей музыки" : "Добавлено в Мою музыку", _audio.CurrentTrack?.Title);
                break;
        }
    }

    private void ShowOrCreateOverlay()
    {
        if (_overlay is null)
        {
            _overlay = new MiniOverlayWindow();
            _overlay.PlayPauseRequested += _audio.TogglePlayPause;
            _overlay.NextRequested += () => _ = _queue.PlayNextAsync();
            _overlay.PreviousRequested += () => _ = _queue.PlayPreviousAsync();
            _overlay.OverlayClosed += () =>
            {
                _settings.Current.ShowMiniOverlay = false;
                _settings.Save();
                if (_isInitializedUi)
                    MiniOverlayCheck.IsChecked = false;
            };
        }
        _overlay.Show();
        _overlay.SetClickThrough(_settings.Current.OverlayClickThrough);
        _overlay.UpdateTrack(_audio.CurrentTrack, PlayerCover.Source as System.Windows.Media.Imaging.BitmapImage);
        _overlay.UpdateState(_audio.IsPlaying);
    }

    private void ToggleOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is not null && _overlay.IsVisible)
        {
            _overlay.Hide();
            _settings.Current.ShowMiniOverlay = false;
        }
        else
        {
            _settings.Current.ShowMiniOverlay = true;
            ShowOrCreateOverlay();
        }
        _settings.Save();
        if (_isInitializedUi)
            MiniOverlayCheck.IsChecked = _settings.Current.ShowMiniOverlay;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _audio.TogglePlayPause();
    private void Next_Click(object sender, RoutedEventArgs e) => _ = _queue.PlayNextAsync();
    private void Prev_Click(object sender, RoutedEventArgs e) => _ = _queue.PlayPreviousAsync();

    private void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        _queue.ToggleShuffle();
        UpdatePlaybackModeButtons();
    }

    private void Repeat_Click(object sender, RoutedEventArgs e)
    {
        _queue.CycleRepeat();
        UpdatePlaybackModeButtons();
    }

    private void SeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _isSeeking = true;

    private void SeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _isSeeking = false;
        if (_audio.Duration.TotalSeconds > 0)
            _audio.Seek(TimeSpan.FromSeconds(_audio.Duration.TotalSeconds * (SeekSlider.Value / 100.0)));
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitializedUi) return;
        _audio.SetVolume(e.NewValue / 100.0);
        _settings.Save();
        MuteBtn.Content = e.NewValue <= 0.1 ? "🔇" : "🔊";
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0)
        {
            _volumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 70;
        }
    }

    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SearchBtn_Click(sender, e);
    }

    private void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        NavSearch.IsChecked = true;
        _ = LoadSectionAsync("Search");
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_openedPlaylist is not null)
            _ = LoadTracksAsync(() => _vk.GetPlaylistTracksAsync(_openedPlaylist.OwnerId, _openedPlaylist.Id, _openedPlaylist.AccessKey, 150));
        else
            _ = LoadSectionAsync(_currentSection);
    }

    private void EqSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitializedUi) return;
        _settings.Current.EqualizerEnabled = EqEnabledCheck.IsChecked == true;
        _settings.Current.NormalizeVolume = NormalizeCheck.IsChecked == true;
        _audio.UpdateEqualizer(_settings.Current.EqualizerEnabled, _settings.Current.EqualizerBands);
        _audio.SetNormalizeVolume(_settings.Current.NormalizeVolume);
        _settings.Save();
    }

    private void EqPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializedUi || EqPresetCombo.SelectedItem is not string preset) return;
        if (!EqualizerPresets.Presets.TryGetValue(preset, out var bands)) return;

        _settings.Current.EqualizerPreset = preset;
        Array.Copy(bands, _settings.Current.EqualizerBands, 24);

        _suppressEqEvents = true;
        for (int i = 0; i < 24; i++)
            _eqSliders[i].Value = bands[i];
        _suppressEqEvents = false;

        _audio.UpdateEqualizer(_settings.Current.EqualizerEnabled, _settings.Current.EqualizerBands);
        _settings.Save();
    }

    private void CrossfadeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitializedUi) return;
        _settings.Current.CrossfadeSeconds = e.NewValue;
        CrossfadeLabel.Text = $"Плавный переход (Crossfade): {e.NewValue:0.0} сек";
        _settings.Save();
    }

    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        SettingsGeneralPanel.Visibility = SettingsTabGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsAppearancePanel.Visibility = SettingsTabAppearance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsDownloadsPanel.Visibility = SettingsTabDownloads.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsHotkeysPanel.Visibility = SettingsTabHotkeys.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyAccentToWindow(Color accent)
    {
        ThemeManager.ApplyAccent(accent);
        Resources["DynamicAccentBrush"] = new SolidColorBrush(accent);
        CoverGlow.Color = accent;
    }

    private void SyncRgbSliders(Color c)
    {
        _suppressAccentEvents = true;
        RedSlider.Value = c.R;
        GreenSlider.Value = c.G;
        BlueSlider.Value = c.B;
        RedValText.Text = c.R.ToString();
        GreenValText.Text = c.G.ToString();
        BlueValText.Text = c.B.ToString();
        AccentPreviewBox.Background = new SolidColorBrush(c);
        AccentHexText.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _suppressAccentEvents = false;
    }

    private void AccentMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializedUi) return;
        bool auto = AccentAutoRadio.IsChecked == true;
        _settings.Current.DynamicAccentFromCover = auto;
        RgbPickerPanel.IsEnabled = !auto;
        RgbPickerPanel.Opacity = auto ? 0.5 : 1.0;

        if (auto)
        {
            var cover = PlayerCover.Source as System.Windows.Media.Imaging.BitmapImage;
            ApplyAccentToWindow(ImageCacheService.ExtractDominantColor(cover));
        }
        else
        {
            ApplyAccentToWindow(ThemeManager.ParseHexColor(_settings.Current.CustomAccentHex));
        }
        _settings.Save();
    }

    private void HueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitializedUi || _suppressAccentEvents) return;
        var c = HsvToRgb(e.NewValue, 0.85, 0.96);
        ApplyCustomColor(c);
    }

    private void RgbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitializedUi || _suppressAccentEvents) return;
        var c = Color.FromRgb((byte)RedSlider.Value, (byte)GreenSlider.Value, (byte)BlueSlider.Value);
        ApplyCustomColor(c);
    }

    private void AccentPreset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string hex) return;
        AccentCustomRadio.IsChecked = true;
        ApplyCustomColor(ThemeManager.ParseHexColor(hex));
    }

    private void ApplyCustomColor(Color c)
    {
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _settings.Current.DynamicAccentFromCover = false;
        _settings.Current.CustomAccentHex = hex;
        AccentCustomRadio.IsChecked = true;
        RgbPickerPanel.IsEnabled = true;
        RgbPickerPanel.Opacity = 1.0;
        SyncRgbSliders(c);
        ApplyAccentToWindow(c);
        _settings.Save();
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;

        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializedUi) return;
        _settings.Current.GameModeEnabled = GameModeCheck.IsChecked == true;
        _settings.Current.MinimizeToTray = MinimizeTrayCheck.IsChecked == true;
        _settings.Current.EnableDiscordRpc = DiscordRpcCheck.IsChecked == true;
        _settings.Current.EnableBroadcastStatus = BroadcastCheck.IsChecked == true;
        _settings.Current.CacheEnabled = CacheEnabledCheck.IsChecked == true;
        _settings.Current.AskFolderOnDownload = AskFolderCheck.IsChecked == true;
        _settings.Current.EmbedTagsOnDownload = EmbedTagsCheck.IsChecked == true;
        GameModeBadge.Text = _settings.Current.GameModeEnabled ? "Игровой режим: ВКЛ" : "Игровой режим: ВЫКЛ";
        _discord.UpdatePresence(_audio.CurrentTrack, _audio.IsPlaying);
        _settings.Save();
    }

    private void CacheLimitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializedUi || CacheLimitCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int mb))
        {
            _settings.Current.MaxCacheSizeMb = mb;
            _settings.Save();
        }
    }

    private void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.Current.DownloadFolder);
            Process.Start("explorer.exe", _settings.Current.DownloadFolder);
        }
        catch { }
    }

    private void OverlayCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializedUi) return;
        _settings.Current.ShowMiniOverlay = MiniOverlayCheck.IsChecked == true;
        _settings.Current.OverlayClickThrough = OverlayClickThroughCheck.IsChecked == true;

        if (_settings.Current.ShowMiniOverlay)
            ShowOrCreateOverlay();
        else
            _overlay?.Hide();

        _settings.Save();
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        _cache.ClearCache();
        UpdateCacheSizeText();
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializedUi || ThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string theme)
            return;

        _settings.Current.Theme = theme;
        _settings.Save();
        ThemeManager.ApplyTheme(theme, this);
    }

    private void BrowseDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Выберите папку для сохранения треков и плейлистов",
            SelectedPath = _settings.Current.DownloadFolder,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _settings.Current.DownloadFolder = dlg.SelectedPath;
            DownloadFolderBox.Text = dlg.SelectedPath;
            _settings.Save();
        }
    }

    private void VolumeSlider_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double step = VolumeSlider.Value < 20 ? 1 : 3;
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + (e.Delta > 0 ? step : -step), 0, 100);
    }

    private async void ToggleAmbient_Click(object sender, RoutedEventArgs e)
    {
        if (_ambient is null)
        {
            _ambient = new AmbientWindow();
            _ambient.PlayPauseRequested += _audio.TogglePlayPause;
            _ambient.NextRequested += () => _ = _queue.PlayNextAsync();
            _ambient.PreviousRequested += () => _ = _queue.PlayPreviousAsync();
        }

        if (_ambient.IsVisible)
        {
            _ambient.Hide();
            return;
        }

        var track = _audio.CurrentTrack;
        var cover = PlayerCover.Source as System.Windows.Media.Imaging.BitmapImage;
        var accent = CoverGlow.Color;
        _ambient.UpdateTrack(track, cover, accent);
        _ambient.UpdateState(_audio.IsPlaying);
        _ambient.Show();
        _ambient.Activate();
        _audio.SetVisualizerEnabled(true);

        if (track is not null)
        {
            var lyrics = await _vk.GetLyricsResultAsync(track);
            _ambient.UpdateLyrics(lyrics);
        }
    }

    private async void CreatePlaylist_Click(object sender, RoutedEventArgs e)
    {
        var title = PromptText("Новый плейлист VK", "Название плейлиста:");
        if (string.IsNullOrWhiteSpace(title)) return;

        try
        {
            await _vk.CreatePlaylistAsync(title);
            _cachedUserPlaylists = null;
            await LoadPlaylistsAsync();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка создания плейлиста: {ex.Message}", "VK Music");
        }
    }

    private string? PromptText(string caption, string label)
    {
        var win = new Window
        {
            Title = caption,
            Width = 380,
            Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)System.Windows.Application.Current.Resources["BgPrimaryBrush"],
            Foreground = (Brush)System.Windows.Application.Current.Resources["TextPrimaryBrush"]
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) });
        var box = new System.Windows.Controls.TextBox
        {
            Style = (Style)System.Windows.Application.Current.Resources["ModernTextBox"],
            Margin = new Thickness(0, 0, 0, 12)
        };
        panel.Children.Add(box);
        var btn = new System.Windows.Controls.Button
        {
            Content = "Создать",
            Style = (Style)System.Windows.Application.Current.Resources["AccentButton"],
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            IsDefault = true
        };
        btn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        panel.Children.Add(btn);
        win.Content = panel;
        box.Focus();
        return win.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private async void TracksListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm)
        {
            e.Handled = true;
            return;
        }

        ContextAddPlaylistMenu.Items.Clear();
        if (_cachedUserPlaylists is null)
        {
            try { _cachedUserPlaylists = await _vk.GetPlaylistsAsync(40); }
            catch { _cachedUserPlaylists = []; }
        }

        var ownPlaylists = _cachedUserPlaylists
            .Where(p => _vk.CurrentAccount is not null && p.OwnerId == _vk.CurrentAccount.UserId)
            .ToList();

        foreach (var pl in ownPlaylists)
        {
            var mi = new MenuItem { Header = pl.Title, Tag = (vm.Track, pl) };
            mi.Click += async (s, _) =>
            {
                if (s is MenuItem item && item.Tag is ValueTuple<Track, Playlist> pair)
                {
                    try
                    {
                        await _vk.AddToPlaylistAsync(pair.Item1, pair.Item2.OwnerId, pair.Item2.Id);
                        ShowGamingToast("➕", "Добавлено в плейлист", pair.Item2.Title);
                    }
                    catch (Exception ex)
                    {
                        System.Windows.MessageBox.Show($"Ошибка: {ex.Message}", "VK Music");
                    }
                }
            };
            ContextAddPlaylistMenu.Items.Add(mi);
        }

        if (ownPlaylists.Count == 0)
            ContextAddPlaylistMenu.Items.Add(new MenuItem { Header = "(Нет своих плейлистов)", IsEnabled = false });
    }

    private async void ContextPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        await PlayTrackFromViewModelAsync(vm);
    }

    private async void ContextToggleLike_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        await ToggleTrackLibraryAsync(vm.Track);
    }

    private void ContextPlayNext_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        _queue.InsertNext(vm.Track);
        ShowGamingToast("⏭", "Сыграет следующим", vm.Title);
    }

    private void ContextArtistTracks_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        SearchBox.Text = vm.Artist;
        NavSearch.IsChecked = true;
        _ = LoadSectionAsync("Search");
    }

    private void ContextCopyTitle_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItem is not TrackItemViewModel vm) return;
        System.Windows.Clipboard.SetText($"{vm.Artist} - {vm.Title}");
        ShowGamingToast("📋", "Скопировано", $"{vm.Artist} - {vm.Title}");
    }

    private void TracksListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
    }

    private void TracksListBox_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_currentSection != "Queue" || e.LeftButton != MouseButtonState.Pressed)
            return;

        var diff = _dragStartPoint - e.GetPosition(null);
        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            if (TracksListBox.SelectedItem is TrackItemViewModel vm)
                DragDrop.DoDragDrop(TracksListBox, vm, System.Windows.DragDropEffects.Move);
        }
    }

    private void TracksListBox_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (_currentSection != "Queue") return;
        if (!e.Data.GetDataPresent(typeof(TrackItemViewModel))) return;
        var dropped = (TrackItemViewModel)e.Data.GetData(typeof(TrackItemViewModel))!;

        var targetItem = (e.OriginalSource as DependencyObject) is { } dep
            ? FindVisualParent<ListBoxItem>(dep)?.DataContext as TrackItemViewModel
            : null;
        if (targetItem is null || ReferenceEquals(dropped, targetItem)) return;

        _queue.MoveTrack(dropped.Index, targetItem.Index);
    }

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        var current = child;
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void LoadStatsView()
    {
        var snap = _stats.Snapshot();
        var ts = TimeSpan.FromSeconds(snap.TotalListenSeconds);
        StatsTotalTimeText.Text = $"{(int)ts.TotalHours} ч {ts.Minutes} мин";
        StatsTotalPlaysText.Text = snap.TotalTrackPlays.ToString();

        StatsTopTracksList.ItemsSource = snap.Tracks.Values
            .OrderByDescending(t => t.PlayCount)
            .ThenByDescending(t => t.ListenSeconds)
            .Take(10)
            .Select((t, i) => $"{i + 1}. {t.Artist} — {t.Title} ({t.PlayCount} раз)")
            .ToList();

        StatsTopArtistsList.ItemsSource = snap.ArtistSeconds
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select((kv, i) => $"{i + 1}. {kv.Key} ({TimeSpan.FromSeconds(kv.Value):hh\\:mm\\:ss})")
            .ToList();
    }

    private void ResetStats_Click(object sender, RoutedEventArgs e)
    {
        _stats.Reset();
        LoadStatsView();
    }

    private void SwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        _audio.Stop();
        _vk.Logout();
        _trayIcon?.Dispose();
        _overlay?.Close();
        SwitchAccountRequested?.Invoke();
    }
}
