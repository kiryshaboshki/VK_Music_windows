using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using VkMusic.Audio;
using VkMusic.Core.Services;
using VkMusic.Desktop.Services;
using VkMusic.Desktop.Views;
using VkNet.AudioBypassService.Abstractions;
using VkNet.AudioBypassService.Extensions;
using VkNet.Extensions.DependencyInjection;

namespace VkMusic.Desktop;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var collection = new ServiceCollection();
        collection.AddAudioBypass();
        collection.AddVkNet();

        collection.AddSingleton<SecureTokenStore>();
        collection.AddSingleton<IVkTokenStore>(sp => sp.GetRequiredService<SecureTokenStore>());
        collection.AddSingleton<IDeviceIdStore>(sp => sp.GetRequiredService<SecureTokenStore>());
        collection.AddSingleton<IExchangeTokenStore>(sp => sp.GetRequiredService<SecureTokenStore>());

        collection.AddSingleton<SettingsService>();
        collection.AddSingleton<AudioCacheService>();
        collection.AddSingleton<LibraryCacheService>();
        collection.AddSingleton<StatsService>();
        collection.AddSingleton<VkMusicService>();
        collection.AddSingleton<AudioEngine>();
        collection.AddSingleton<ImageCacheService>();
        collection.AddSingleton<PlaybackQueueService>();
        collection.AddSingleton<GlobalHotkeyService>();
        collection.AddSingleton<DiscordRpcService>();
        collection.AddSingleton<SmtcService>();

        collection.AddTransient<LoginWindow>();
        collection.AddTransient<MainWindow>();

        _services = collection.BuildServiceProvider();
        var appSettings = _services.GetRequiredService<SettingsService>().Current;
        ThemeManager.ApplyTheme(appSettings.Theme);
        if (!appSettings.DynamicAccentFromCover)
            ThemeManager.ApplyAccent(ThemeManager.ParseHexColor(appSettings.CustomAccentHex));

        var tokenStore = _services.GetRequiredService<SecureTokenStore>();
        var vkService = _services.GetRequiredService<VkMusicService>();

        var lastAccount = tokenStore.LoadAccounts()
            .OrderByDescending(a => a.LastUsed)
            .FirstOrDefault();

        bool loggedIn = false;
        if (lastAccount is not null)
        {
            try
            {
                await vkService.LoginWithAccountAsync(lastAccount);
                loggedIn = true;
            }
            catch
            {
                loggedIn = false;
            }
        }

        if (!loggedIn)
        {
            loggedIn = ShowLoginWindow();
        }

        if (!loggedIn)
        {
            Shutdown();
            return;
        }

        ShowMainWindow();
    }

    private bool ShowLoginWindow()
    {
        if (_services is null) return false;
        var login = _services.GetRequiredService<LoginWindow>();
        return login.ShowDialog() == true;
    }

    private void ShowMainWindow()
    {
        if (_services is null) return;
        var main = _services.GetRequiredService<MainWindow>();
        MainWindow = main;
        main.SwitchAccountRequested += () =>
        {
            main.Close();
            if (ShowLoginWindow())
                ShowMainWindow();
            else
                Shutdown();
        };
        main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }
}
