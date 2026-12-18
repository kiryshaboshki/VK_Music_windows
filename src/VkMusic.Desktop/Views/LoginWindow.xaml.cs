using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using QRCoder;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Desktop.Views;

public partial class LoginWindow : Window
{
    private readonly VkMusicService _vkService;
    private readonly SecureTokenStore _tokenStore;
    private CancellationTokenSource? _qrCts;
    private TaskCompletionSource<string>? _twoFactorTcs;

    public LoginWindow(VkMusicService vkService, SecureTokenStore tokenStore)
    {
        _vkService = vkService;
        _tokenStore = tokenStore;
        InitializeComponent();
        LoadSavedAccounts();
        Loaded += (_, _) => _ = StartQrFlowAsync();
    }

    private void LoadSavedAccounts()
    {
        var accounts = _tokenStore.LoadAccounts()
            .OrderByDescending(a => a.LastUsed)
            .ToList();

        SavedAccountsList.ItemsSource = accounts;
        SavedSection.Visibility = accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AuthTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        QrPanel.Visibility = TabQr.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = TabPass.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TokenPanel.Visibility = TabToken.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = string.Empty;

        if (TabQr.IsChecked == true)
            _ = StartQrFlowAsync();
        else
            StopQrFlow();
    }

    private void RefreshQr_Click(object sender, RoutedEventArgs e) => _ = StartQrFlowAsync();

    private void StopQrFlow()
    {
        _qrCts?.Cancel();
        _qrCts?.Dispose();
        _qrCts = null;
    }

    private async Task StartQrFlowAsync()
    {
        StopQrFlow();
        _qrCts = new CancellationTokenSource();
        var ct = _qrCts.Token;

        QrStatusText.Text = "Генерация QR-кода...";
        StatusText.Text = string.Empty;

        try
        {
            var qr = await _vkService.StartQrAuthAsync();
            if (ct.IsCancellationRequested) return;

            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(qr.AuthUrl, QRCodeGenerator.ECCLevel.Q);
            using var png = new PngByteQRCode(data);
            var bytes = png.GetGraphic(10);

            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();
            QrImage.Source = bmp;
            QrStatusText.Text = "Ожидание подтверждения в приложении VK...";

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                var account = await _vkService.PollQrAuthAsync(qr, ct);
                if (account is not null)
                {
                    DialogResult = true;
                    Close();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled on tab switch or close
        }
        catch (Exception ex)
        {
            QrStatusText.Text = "Не удалось загрузить QR-код.";
            StatusText.Text = $"Ошибка QR-входа: {ex.Message}";
        }
    }

    private async void SavedAccountLogin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountInfo account) return;
        StopQrFlow();
        await TryLoginAsync(() => _vkService.LoginWithAccountAsync(account));
    }

    private void SavedAccountDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountInfo account) return;
        _tokenStore.RemoveAccount(account.UserId);
        LoadSavedAccounts();
    }

    private async void PasswordLogin_Click(object sender, RoutedEventArgs e)
    {
        var login = LoginInput.Text.Trim();
        var password = PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
        {
            StatusText.Text = "Введите телефон/email и пароль.";
            return;
        }

        PasswordLoginBtn.IsEnabled = false;
        StatusText.Text = string.Empty;

        await TryLoginAsync(() => _vkService.LoginWithPasswordAsync(
            login,
            password,
            prompt =>
            {
                return Dispatcher.InvokeAsync(() =>
                {
                    TwoFactorPrompt.Text = prompt;
                    TwoFactorInput.Text = string.Empty;
                    TwoFactorPanel.Visibility = Visibility.Visible;
                    _twoFactorTcs = new TaskCompletionSource<string>();
                    return _twoFactorTcs.Task;
                }).Task.Unwrap();
            }));

        TwoFactorPanel.Visibility = Visibility.Collapsed;
        PasswordLoginBtn.IsEnabled = true;
    }

    private void SubmitTwoFactor_Click(object sender, RoutedEventArgs e)
    {
        var code = TwoFactorInput.Text.Trim();
        if (string.IsNullOrEmpty(code)) return;
        _twoFactorTcs?.TrySetResult(code);
    }

    private async void TokenLogin_Click(object sender, RoutedEventArgs e)
    {
        var token = TokenInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            StatusText.Text = "Введите токен или ссылку с access_token.";
            return;
        }
        await TryLoginAsync(() => _vkService.LoginWithTokenAsync(token));
    }

    private async Task TryLoginAsync(Func<Task<AccountInfo>> loginAction)
    {
        StatusText.Foreground = System.Windows.Media.Brushes.LightGray;
        StatusText.Text = "Выполняется вход...";

        try
        {
            await loginAction();
            StopQrFlow();
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71));
            StatusText.Text = $"Ошибка входа: {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        StopQrFlow();
        _twoFactorTcs?.TrySetCanceled();
        base.OnClosed(e);
    }
}
