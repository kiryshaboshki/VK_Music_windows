using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VkMusic.Core.Models;
using VkNet.AudioBypassService.Abstractions;
using VkNet.Extensions.DependencyInjection;

namespace VkMusic.Core.Services;

public sealed class SecureTokenStore : IVkTokenStore, IDeviceIdStore, IExchangeTokenStore
{
    private readonly string _accountsPath;
    private readonly string _deviceIdPath;
    private readonly string _exchangeTokenPath;
    private string _currentToken = string.Empty;
    private string? _deviceId;
    private string? _exchangeToken;

    public SecureTokenStore()
    {
        var appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VkMusic");
        Directory.CreateDirectory(appDir);
        _accountsPath = Path.Combine(appDir, "accounts.json");
        _deviceIdPath = Path.Combine(appDir, "device.id");
        _exchangeTokenPath = Path.Combine(appDir, "exchange.dat");
    }

    public ValueTask<string> GetExchangeTokenAsync()
    {
        if (!string.IsNullOrEmpty(_exchangeToken))
            return ValueTask.FromResult(_exchangeToken);

        try
        {
            if (File.Exists(_exchangeTokenPath))
            {
                _exchangeToken = UnprotectToken(File.ReadAllText(_exchangeTokenPath).Trim());
                return ValueTask.FromResult(_exchangeToken);
            }
        }
        catch { }
        return ValueTask.FromResult(string.Empty);
    }

    public ValueTask SetExchangeTokenAsync(string token)
    {
        _exchangeToken = token;
        try
        {
            File.WriteAllText(_exchangeTokenPath, ProtectToken(token));
        }
        catch { }
        return ValueTask.CompletedTask;
    }

    public string Token => _currentToken;

    public Task SetAsync(string? token, DateTimeOffset? expiration = null)
    {
        _currentToken = token ?? string.Empty;
        return Task.CompletedTask;
    }

    public ValueTask<string> GetDeviceIdAsync()
    {
        if (!string.IsNullOrEmpty(_deviceId))
            return ValueTask.FromResult(_deviceId);

        if (File.Exists(_deviceIdPath))
        {
            _deviceId = File.ReadAllText(_deviceIdPath).Trim();
            if (!string.IsNullOrEmpty(_deviceId))
                return ValueTask.FromResult(_deviceId);
        }

        _deviceId = Guid.NewGuid().ToString("N")[..16];
        File.WriteAllText(_deviceIdPath, _deviceId);
        return ValueTask.FromResult(_deviceId);
    }

    public ValueTask SetDeviceIdAsync(string deviceId)
    {
        _deviceId = deviceId;
        File.WriteAllText(_deviceIdPath, deviceId);
        return ValueTask.CompletedTask;
    }

    public static string ProtectToken(string rawToken)
    {
        var bytes = Encoding.UTF8.GetBytes(rawToken);
        var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public static string UnprotectToken(string encryptedToken)
    {
        if (string.IsNullOrWhiteSpace(encryptedToken))
            return string.Empty;

        var protectedBytes = Convert.FromBase64String(encryptedToken);
        var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }

    public List<AccountInfo> LoadAccounts()
    {
        try
        {
            if (!File.Exists(_accountsPath))
                return [];
            var json = File.ReadAllText(_accountsPath);
            return JsonSerializer.Deserialize<List<AccountInfo>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveAccount(AccountInfo account)
    {
        var accounts = LoadAccounts();
        var idx = accounts.FindIndex(a => a.UserId == account.UserId);
        if (idx >= 0)
            accounts[idx] = account;
        else
            accounts.Add(account);

        var json = JsonSerializer.Serialize(accounts, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_accountsPath, json);
    }

    public void RemoveAccount(long userId)
    {
        var accounts = LoadAccounts();
        accounts.RemoveAll(a => a.UserId == userId);
        var json = JsonSerializer.Serialize(accounts, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_accountsPath, json);
    }
}
