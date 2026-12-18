using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using VkMusic.Core.Models;

namespace VkMusic.Desktop.Views;

public partial class MiniOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(IntPtr hwnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action? OverlayClosed;

    public MiniOverlayWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 18;
        Top = workArea.Top + 18;
    }

    public void SetClickThrough(bool enabled)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = GetWindowLong(hwnd, GwlExStyle);
        if (enabled)
            SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent);
        else
            SetWindowLong(hwnd, GwlExStyle, style & ~WsExTransparent);
    }

    public void UpdateTrack(Track? track, BitmapImage? cover)
    {
        TitleText.Text = track?.Title ?? "Нет трека";
        ArtistText.Text = track?.Artist ?? "VK Music";
        CoverImg.Source = cover;
    }

    public void UpdateState(bool isPlaying)
    {
        PlayPauseBtn.Content = isPlaying ? "⏸" : "▶";
    }

    public void UpdateProgress(TimeSpan pos, TimeSpan dur)
    {
        if (dur.TotalSeconds > 0)
            Progress.Value = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds * 100.0, 0, 100);
        else
            Progress.Value = 0;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void Prev_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        OverlayClosed?.Invoke();
    }
}
