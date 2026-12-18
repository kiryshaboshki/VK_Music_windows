using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using VkMusic.Core.Models;
using VkMusic.Core.Services;

namespace VkMusic.Desktop.Views;

public partial class LoginWindow : Window
{
    private const string VkOAuthUrl =
        "https://oauth.vk.com/authorize?client_id=6287487&scope=audio,offline,status&redirect_uri=https://oauth.vk.com/blank.html&display=page&response_type=token&revoke=1";

    private readonly VkMusicService _vkService;
    private readonly SecureTokenStore _tokenStore;
    private readonly DispatcherTimer _clipboardTimer;
    private WebView2? _embeddedWebView;
    private TaskCompletionSource<string>? _twoFactorTcs;
    private bool _loginInProgress;
    private string _lastCheckedClipboard = string.Empty;

    public LoginWindow(VkMusicService vkService, SecureTokenStore tokenStore)
    {
        _vkService = vkService;
        _tokenStore = tokenStore;
        InitializeComponent();
        LoadSavedAccounts();

        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clipboardTimer.Tick += (_, _) => CheckClipboardForToken();
        Activated += (_, _) => CheckClipboardForToken();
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
        BrowserPanel.Visibility = TabBrowser.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = TabPass.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TokenPanel.Visibility = TabToken.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = string.Empty;

        if (TabBrowser.IsChecked != true)
        {
            _clipboardTimer.Stop();
            DisposeEmbeddedWebView();
        }
    }

    private void OpenSystemBrowser_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = string.Empty;
        try
        {
            _lastCheckedClipboard = SafeGetClipboardText();
            Process.Start(new ProcessStartInfo(VkOAuthUrl) { UseShellExecute = true });
            ClipboardWaitText.Visibility = Visibility.Visible;
            _clipboardTimer.Start();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Не удалось открыть браузер: {ex.Message}";
        }
    }

    private async void CheckClipboardForToken()
    {
        if (_loginInProgress || !_clipboardTimer.IsEnabled)
            return;

        var text = SafeGetClipboardText();
        if (string.IsNullOrWhiteSpace(text) || text == _lastCheckedClipboard)
            return;

        _lastCheckedClipboard = text;
        if (text.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
        {
            _loginInProgress = true;
            _clipboardTimer.Stop();
            await TryLoginAsync(() => _vkService.LoginWithTokenAsync(text));
        }
    }

    private static string SafeGetClipboardText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText()
                ? System.Windows.Clipboard.GetText().Trim()
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private async void OpenEmbeddedBrowser_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = string.Empty;
        _clipboardTimer.Stop();
        SystemBrowserPanel.Visibility = Visibility.Collapsed;
        EmbeddedBrowserPanel.Visibility = Visibility.Visible;

        try
        {
            _embeddedWebView = new WebView2();
            EmbeddedWebViewHost.Content = _embeddedWebView;

            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VkMusic", "WebViewAuth");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _embeddedWebView.EnsureCoreWebView2Async(env);

            _embeddedWebView.CoreWebView2.NavigationStarting += Embedded_NavigationStarting;
            _embeddedWebView.Source = new Uri(VkOAuthUrl);
        }
        catch (Exception ex)
        {
            BackFromEmbedded_Click(sender, e);
            StatusText.Text = $"Не удалось запустить встроенный браузер: {ex.Message}";
        }
    }

    private async void Embedded_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_loginInProgress) return;
        if (e.Uri.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            _loginInProgress = true;
            var uri = e.Uri;
            await Dispatcher.InvokeAsync(async () =>
            {
                DisposeEmbeddedWebView();
                await TryLoginAsync(() => _vkService.LoginWithTokenAsync(uri));
            });
        }
    }

    private void BackFromEmbedded_Click(object sender, RoutedEventArgs e)
    {
        DisposeEmbeddedWebView();
        EmbeddedBrowserPanel.Visibility = Visibility.Collapsed;
        SystemBrowserPanel.Visibility = Visibility.Visible;
    }

    private void DisposeEmbeddedWebView()
    {
        if (_embeddedWebView is null) return;
        try
        {
            if (_embeddedWebView.CoreWebView2 is not null)
                _embeddedWebView.CoreWebView2.NavigationStarting -= Embedded_NavigationStarting;
            EmbeddedWebViewHost.Content = null;
            _embeddedWebView.Dispose();
        }
        catch { }
        _embeddedWebView = null;
    }

    private async void SavedAccountLogin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountInfo account) return;
        _clipboardTimer.Stop();
        DisposeEmbeddedWebView();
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
            _clipboardTimer.Stop();
            DisposeEmbeddedWebView();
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
        _clipboardTimer.Stop();
        DisposeEmbeddedWebView();
        _twoFactorTcs?.TrySetCanceled();
        base.OnClosed(e);
    }
}
