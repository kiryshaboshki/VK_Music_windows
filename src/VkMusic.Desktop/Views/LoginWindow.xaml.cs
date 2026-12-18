using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Desktop.Views;

public partial class LoginWindow : Window
{
    private const string VkIdQrUrl =
        "https://id.vk.ru/qr_auth?scheme=vkcom_dark&app_id=7913379&origin=https%3A%2F%2Fvk.ru";

    private readonly VkMusicService _vkService;
    private readonly SecureTokenStore _tokenStore;
    private WebView2? _qrWebView;
    private TaskCompletionSource<string>? _twoFactorTcs;
    private bool _loginInProgress;

    public LoginWindow(VkMusicService vkService, SecureTokenStore tokenStore)
    {
        _vkService = vkService;
        _tokenStore = tokenStore;
        InitializeComponent();
        LoadSavedAccounts();
        Loaded += (_, _) => _ = StartQrWebViewAsync();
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
            _ = StartQrWebViewAsync();
        else
            DisposeQrWebView();
    }

    private async Task StartQrWebViewAsync()
    {
        DisposeQrWebView();
        QrStatusText.Text = "Загрузка официального QR-кода VK ID...";
        StatusText.Text = string.Empty;

        try
        {
            _qrWebView = new WebView2();
            QrWebViewHost.Content = _qrWebView;

            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VkMusic", "WebViewQr");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _qrWebView.EnsureCoreWebView2Async(env);

            _qrWebView.CoreWebView2.WebResourceResponseReceived += CoreWebView2_WebResourceResponseReceived;
            _qrWebView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
            _qrWebView.Source = new Uri(VkIdQrUrl);
            QrStatusText.Text = "Отсканируй QR-код в приложении VK и нажми «Подтвердить»";
        }
        catch (Exception ex)
        {
            DisposeQrWebView();
            QrStatusText.Text = "WebView2 недоступен.";
            StatusText.Text = $"Не удалось загрузить QR-окно: {ex.Message}";
        }
    }

    private async void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_loginInProgress) return;
        if (e.Uri.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            _loginInProgress = true;
            var uri = e.Uri;
            await Dispatcher.InvokeAsync(async () =>
            {
                DisposeQrWebView();
                await TryLoginAsync(() => _vkService.LoginWithTokenAsync(uri));
            });
        }
    }

    private async void CoreWebView2_WebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (_loginInProgress) return;
        var url = e.Request.Uri;
        if (!url.Contains("connect_code_auth", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            using var stream = await e.Response.GetContentAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var json = await reader.ReadToEndAsync();
            var jo = JObject.Parse(json);
            var accessToken = jo["data"]?["access_token"]?.ToString();
            if (!string.IsNullOrEmpty(accessToken))
            {
                _loginInProgress = true;
                await Dispatcher.InvokeAsync(async () =>
                {
                    DisposeQrWebView();
                    await TryLoginAsync(() => _vkService.LoginWithTokenAsync(accessToken));
                });
            }
        }
        catch
        {
            // Ignore non-JSON or incomplete responses
        }
    }

    private void DisposeQrWebView()
    {
        if (_qrWebView is null) return;
        try
        {
            if (_qrWebView.CoreWebView2 is not null)
            {
                _qrWebView.CoreWebView2.WebResourceResponseReceived -= CoreWebView2_WebResourceResponseReceived;
                _qrWebView.CoreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
            }
            QrWebViewHost.Content = null;
            _qrWebView.Dispose();
        }
        catch { }
        _qrWebView = null;
    }

    private async void SavedAccountLogin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountInfo account) return;
        DisposeQrWebView();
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
            DisposeQrWebView();
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _loginInProgress = false;
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71));
            StatusText.Text = $"Ошибка входа: {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeQrWebView();
        _twoFactorTcs?.TrySetCanceled();
        base.OnClosed(e);
    }
}
