using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using VkMusic.Core.Models;
using VkMusic.Core.Services;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace VkMusic.Desktop.Views;

public partial class AmbientWindow : Window
{
    public sealed class SyncedLineVm : INotifyPropertyChanged
    {
        private bool _isActive;
        public TimeSpan Begin { get; }
        public TimeSpan End { get; }
        public string Text { get; }

        public bool IsActive
        {
            get => _isActive;
            set
            {
                if (_isActive == value) return;
                _isActive = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FontSize));
                OnPropertyChanged(nameof(Weight));
                OnPropertyChanged(nameof(ColorBrush));
            }
        }

        public double FontSize => _isActive ? 25 : 18.5;
        public FontWeight Weight => _isActive ? FontWeights.Bold : FontWeights.Normal;
        public SolidColorBrush ColorBrush => _isActive
            ? new SolidColorBrush(Colors.White)
            : new SolidColorBrush(Color.FromArgb(140, 220, 225, 235));

        public SyncedLineVm(TimeSpan begin, TimeSpan end, string text)
        {
            Begin = begin;
            End = end;
            Text = text;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly ObservableCollection<SyncedLineVm> _lines = [];
    private readonly Border[] _bars = new Border[16];
    private bool _isFullscreen;

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public AmbientWindow()
    {
        InitializeComponent();
        SyncedLyricsItems.ItemsSource = _lines;

        for (int i = 0; i < 16; i++)
        {
            var bar = new Border
            {
                Width = 8,
                Height = 4,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            _bars[i] = bar;
            SpectrumGrid.Children.Add(bar);
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_isFullscreen) ToggleFullscreen();
                else Hide();
            }
            else if (e.Key == Key.F11)
            {
                ToggleFullscreen();
            }
        };
    }

    public void UpdateTrack(Track? track, BitmapImage? cover, Color accent)
    {
        TitleText.Text = track?.Title ?? "Выберите трек";
        ArtistText.Text = track?.Artist ?? "VK Music";
        CoverImg.Source = cover;
        CoverGlow.Color = accent;
        BgGrad1.Color = Color.FromRgb((byte)(accent.R * 0.55), (byte)(accent.G * 0.55), (byte)(accent.B * 0.55));
    }

    public void UpdateState(bool isPlaying)
    {
        PlayPauseBtn.Content = isPlaying ? "⏸" : "▶";
    }

    public void UpdateLyrics(VkMusicService.LyricsResult? lyrics)
    {
        _lines.Clear();
        if (lyrics is null)
        {
            PlainLyricsText.Text = "Текст для этого трека не найден.";
            PlainLyricsText.Visibility = Visibility.Visible;
            SyncedLyricsItems.Visibility = Visibility.Collapsed;
            return;
        }

        if (lyrics.Lines.Count > 0)
        {
            PlainLyricsText.Visibility = Visibility.Collapsed;
            SyncedLyricsItems.Visibility = Visibility.Visible;
            foreach (var l in lyrics.Lines)
                _lines.Add(new SyncedLineVm(l.Begin, l.End, l.Text));
        }
        else
        {
            PlainLyricsText.Text = lyrics.PlainText;
            PlainLyricsText.Visibility = Visibility.Visible;
            SyncedLyricsItems.Visibility = Visibility.Collapsed;
        }
    }

    public void UpdateProgress(TimeSpan pos, TimeSpan dur)
    {
        TimeText.Text = $"{pos:m\\:ss} / {dur:m\\:ss}";
        if (_lines.Count == 0) return;

        int activeIdx = -1;
        for (int i = 0; i < _lines.Count; i++)
        {
            bool active = pos >= _lines[i].Begin && (i + 1 == _lines.Count || pos < _lines[i + 1].Begin);
            _lines[i].IsActive = active;
            if (active) activeIdx = i;
        }

        if (activeIdx >= 0 && LyricsScroll.ExtentHeight > LyricsScroll.ViewportHeight)
        {
            double ratio = (double)activeIdx / Math.Max(1, _lines.Count - 1);
            double target = ratio * (LyricsScroll.ExtentHeight - LyricsScroll.ViewportHeight);
            LyricsScroll.ScrollToVerticalOffset(target);
        }
    }

    public void UpdateSpectrum(float[] bands)
    {
        for (int i = 0; i < 16 && i < bands.Length; i++)
        {
            _bars[i].Height = 4 + bands[i] * 28;
        }
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        WindowState = _isFullscreen ? WindowState.Maximized : WindowState.Normal;
    }

    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void Close_Click(object sender, RoutedEventArgs e) => Hide();
    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void Prev_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
            ToggleFullscreen();
        else if (e.ButtonState == MouseButtonState.Pressed && !_isFullscreen)
            DragMove();
    }
}
