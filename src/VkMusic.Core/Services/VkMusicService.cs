using Newtonsoft.Json.Linq;
using VkMusic.Core.Models;
using VkNet.Abstractions;
using VkNet.Abstractions.Core;
using VkNet.AudioBypassService.Abstractions;
using VkNet.AudioBypassService.Abstractions.Categories;
using VkNet.AudioBypassService.Models.Auth;
using VkNet.Enums.Filters;
using VkNet.Model;
using VkNet.Utils;
using AccountInfo = VkMusic.Core.Models.AccountInfo;
using IAuthCategory = VkNet.AudioBypassService.Abstractions.Categories.IAuthCategory;

namespace VkMusic.Core.Services;

public sealed class VkMusicService
{
    private readonly IVkApi _vkApi;
    private readonly IVkApiAuthAsync _auth;
    private readonly IVkApiCategories _categories;
    private readonly IVkApiInvoke _invoke;
    private readonly IDeviceIdStore _deviceIdStore;
    private readonly SecureTokenStore _tokenStore;
    private readonly IAuthCategory _authCategory;
    private readonly HashSet<string> _myTrackIds = new(StringComparer.Ordinal);

    public bool IsAuthenticated { get; private set; }
    public AccountInfo? CurrentAccount { get; private set; }

    public VkMusicService(
        IVkApi vkApi,
        IVkApiAuthAsync auth,
        IVkApiCategories categories,
        IVkApiInvoke invoke,
        IVkApiVersionManager versionManager,
        IDeviceIdStore deviceIdStore,
        SecureTokenStore tokenStore,
        IAuthCategory authCategory)
    {
        _vkApi = vkApi;
        _auth = auth;
        _categories = categories;
        _invoke = invoke;
        _deviceIdStore = deviceIdStore;
        _tokenStore = tokenStore;
        _authCategory = authCategory;

        versionManager.SetVersion(8, 154);
    }

    public async Task<AuthCodeResponse> StartQrAuthAsync()
    {
        return await _authCategory.GetAuthCodeAsync("VK Music Windows", forceRegenerate: true);
    }

    public async Task<AccountInfo?> PollQrAuthAsync(AuthCodeResponse qrCode, CancellationToken ct = default)
    {
        var check = await _authCategory.CheckAuthCodeAsync(qrCode.AuthHash, qrCode.Token);
        if (check.Status != Statuses.Ok)
            return null;

        string? accessToken = null;
        if (check.AdditionalData is not null &&
            check.AdditionalData.TryGetValue("access_token", out var rawAt))
        {
            accessToken = rawAt?.ToString();
        }

        if (string.IsNullOrEmpty(accessToken) && !string.IsNullOrEmpty(check.super_app_token))
        {
            var uuid = await _deviceIdStore.GetDeviceIdAsync();
            accessToken = await _authCategory.connect_code_auth(check.super_app_token, uuid);
        }

        if (string.IsNullOrEmpty(accessToken))
            throw new InvalidOperationException("QR-код подтверждён, но VK не выдал access_token.");

        return await LoginWithTokenAsync(accessToken, ct);
    }

    public async Task<AccountInfo> LoginWithPasswordAsync(
        string login,
        string password,
        Func<string, Task<string>> twoFactorCodeProvider,
        CancellationToken ct = default)
    {
        await _auth.AuthorizeAsync(new AndroidApiAuthParams());
        var validated = await _authCategory.ValidateAccountAsync(
            login.Trim(),
            forcePassword: true,
            passkeySupported: false,
            loginWays: [LoginWay.Push, LoginWay.Sms, LoginWay.CallReset, LoginWay.Codegen, LoginWay.Email]);

        await _auth.AuthorizeAsync(new AndroidApiAuthParams(
            login.Trim(),
            validated.Sid,
            (way, state) =>
            {
                string prompt = state is TwoFactorAuthState tf
                    ? $"Введите {tf.CodeLength}-значный код ({(tf.IsSms ? "SMS" : "звонок/сброс")}) для {tf.PhoneMask}:"
                    : $"Введите код подтверждения ({way}):";
                return new ValueTask<string>(twoFactorCodeProvider(prompt));
            },
            [LoginWay.Push, LoginWay.Sms, LoginWay.Email],
            password)
        {
            AndroidGrantType = AndroidGrantType.Password
        });

        var token = _tokenStore.Token;
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Не удалось получить токен после авторизации.");

        return await LoginWithTokenAsync(token, ct);
    }

    public async Task<AccountInfo> LoginWithTokenAsync(string rawToken, CancellationToken ct = default)
    {
        var token = ExtractTokenIfUrl(rawToken.Trim());
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Токен не может быть пустым.", nameof(rawToken));

        await _tokenStore.SetAsync(token);
        await _auth.AuthorizeAsync(new ApiAuthParams { AccessToken = token });

        var users = await _categories.Users.GetAsync(Array.Empty<long>(), ProfileFields.Photo200);
        var user = users.FirstOrDefault() ?? throw new InvalidOperationException("Не удалось получить профиль пользователя VK.");

        _vkApi.UserId = user.Id;
        IsAuthenticated = true;

        var account = new AccountInfo
        {
            UserId = user.Id,
            FullName = $"{user.FirstName} {user.LastName}".Trim(),
            AvatarUrl = user.Photo200?.ToString(),
            EncryptedToken = SecureTokenStore.ProtectToken(token),
            LastUsed = DateTimeOffset.UtcNow
        };

        CurrentAccount = account;
        _tokenStore.SaveAccount(account);
        return account;
    }

    public async Task<AccountInfo> LoginWithAccountAsync(AccountInfo account, CancellationToken ct = default)
    {
        var token = SecureTokenStore.UnprotectToken(account.EncryptedToken);
        return await LoginWithTokenAsync(token, ct);
    }

    public void Logout()
    {
        IsAuthenticated = false;
        CurrentAccount = null;
        _ = _tokenStore.SetAsync(null);
    }

    public async Task<List<Track>> GetMyAudioAsync(int count = 100, int offset = 0, CancellationToken ct = default)
    {
        var parameters = new VkParameters
        {
            { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
            { "count", count },
            { "offset", offset }
        };

        if (CurrentAccount is not null)
            parameters.Add("owner_id", CurrentAccount.UserId);

        var json = await InvokeWithRetryAsync("audio.get", parameters);
        var tracks = ParseTrackList(json, defaultIsAdded: true);
        foreach (var t in tracks)
            _myTrackIds.Add(t.FullId);
        return tracks;
    }

    private async Task<string> InvokeWithRetryAsync(string method, VkParameters parameters, int maxAttempts = 2)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await _invoke.InvokeAsync(method, parameters);
            }
            catch (Exception ex) when (ex is TimeoutException or HttpRequestException or TaskCanceledException)
            {
                last = ex;
                if (attempt < maxAttempts)
                    await Task.Delay(350);
            }
        }
        throw last!;
    }

    public async Task<List<Playlist>> GetPlaylistsAsync(int count = 50, int offset = 0, CancellationToken ct = default)
    {
        if (CurrentAccount is null)
            return [];

        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "owner_id", CurrentAccount.UserId },
                { "count", count },
                { "offset", offset }
            };

            var json = await InvokeWithRetryAsync("audio.getPlaylists", parameters);
            var root = JObject.Parse(json);
            if (root["items"] is JArray items)
                return ParsePlaylistArray(items);
        }
        catch
        {
            // Fallback for web tokens where audio.getPlaylists returns Invalid request
        }

        var catParams = new VkParameters
        {
            { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
            { "extended", 1 }
        };
        var catJson = await InvokeWithRetryAsync("catalog.getAudio", catParams);
        var catRoot = JObject.Parse(catJson);
        if (catRoot["playlists"] is JArray catPlaylists)
            return ParsePlaylistArray(catPlaylists);

        return [];
    }

    private static List<Playlist> ParsePlaylistArray(JArray items)
    {
        var result = new List<Playlist>(items.Count);
        foreach (var item in items)
        {
            var photo = item["photo"]?["photo_300"]?.ToString()
                ?? item["photo"]?["photo_270"]?.ToString()
                ?? item["thumbs"]?.FirstOrDefault()?["photo_300"]?.ToString();

            result.Add(new Playlist
            {
                Id = item["id"]?.Value<long>() ?? 0,
                OwnerId = item["owner_id"]?.Value<long>() ?? 0,
                AccessKey = item["access_key"]?.ToString(),
                Title = item["title"]?.ToString() ?? "Плейлист",
                Description = item["description"]?.ToString(),
                CoverUrl = photo,
                Count = item["count"]?.Value<int>() ?? 0,
                Followers = item["followers"]?.Value<long>() ?? 0,
                IsFollowing = item["is_following"]?.Value<bool>() ?? false
            });
        }
        return result;
    }

    public async Task<List<Track>> GetPlaylistTracksAsync(
        long ownerId,
        long playlistId,
        string? accessKey = null,
        int count = 100,
        int offset = 0)
    {
        var parameters = new VkParameters
        {
            { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
            { "owner_id", ownerId },
            { "playlist_id", playlistId },
            { "count", count },
            { "offset", offset }
        };

        if (!string.IsNullOrEmpty(accessKey))
            parameters.Add("access_key", accessKey);

        var json = await InvokeWithRetryAsync("audio.get", parameters);
        var isOwn = CurrentAccount is not null && ownerId == CurrentAccount.UserId;
        return ParseTrackList(json, defaultIsAdded: isOwn);
    }

    public async Task<List<Track>> GetAllPlaylistTracksAsync(
        long ownerId,
        long playlistId,
        string? accessKey = null,
        CancellationToken ct = default)
    {
        var all = new List<Track>();
        int offset = 0;
        const int pageSize = 100;

        while (!ct.IsCancellationRequested)
        {
            var batch = await GetPlaylistTracksAsync(ownerId, playlistId, accessKey, pageSize, offset);
            if (batch.Count == 0)
                break;

            all.AddRange(batch);
            if (batch.Count < pageSize)
                break;

            offset += batch.Count;
        }
        return all;
    }

    public async Task<List<Track>> SearchAudioAsync(string query, int count = 60, int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "q", query.Trim() },
                { "auto_complete", 1 },
                { "sort", 2 },
                { "count", count },
                { "offset", offset }
            };

            var json = await InvokeWithRetryAsync("audio.search", parameters);
            return ParseTrackList(json, defaultIsAdded: false);
        }
        catch
        {
            var catParams = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "query", query.Trim() },
                { "extended", 1 }
            };
            var catJson = await InvokeWithRetryAsync("catalog.getAudioSearch", catParams);
            return ParseTrackList(catJson, defaultIsAdded: false);
        }
    }

    public async Task<List<Track>> GetRecommendationsAsync(int count = 60, int offset = 0)
    {
        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "count", count },
                { "offset", offset },
                { "shuffle", 1 }
            };

            var json = await InvokeWithRetryAsync("audio.getRecommendations", parameters);
            return ParseTrackList(json, defaultIsAdded: false);
        }
        catch
        {
            var catParams = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "extended", 1 }
            };
            var catJson = await InvokeWithRetryAsync("catalog.getAudio", catParams);
            return ParseTrackList(catJson, defaultIsAdded: false);
        }
    }

    public async Task<List<Track>> GetPopularAsync(int count = 60, int offset = 0)
    {
        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "count", count },
                { "offset", offset }
            };

            var json = await InvokeWithRetryAsync("audio.getPopular", parameters);
            return ParseTrackList(json, defaultIsAdded: false);
        }
        catch
        {
            return await GetRecommendationsAsync(count, offset);
        }
    }

    public async Task<List<Track>> GetStreamMixAudiosAsync(string mixId = "common", int targetCount = 80)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Track>();
        var deviceId = await _deviceIdStore.GetDeviceIdAsync();

        try
        {
            for (int round = 0; round < 16 && result.Count < targetCount; round++)
            {
                var parameters = new VkParameters
                {
                    { "device_id", deviceId },
                    { "mix_id", mixId },
                    { "count", 50 },
                    { "append", round > 0 ? 1 : 0 }
                };

                var json = await _invoke.InvokeAsync("audio.getStreamMixAudios", parameters);
                var batch = ParseTrackList(json, defaultIsAdded: false);
                if (batch.Count == 0)
                    break;

                int addedThisRound = 0;
                foreach (var t in batch)
                {
                    if (seen.Add(t.FullId))
                    {
                        result.Add(t);
                        addedThisRound++;
                    }
                }
                if (addedThisRound == 0)
                    break;
            }
        }
        catch { }

        if (result.Count < 40)
        {
            try
            {
                var recs = await GetRecommendationsAsync(targetCount - result.Count);
                foreach (var t in recs)
                {
                    if (seen.Add(t.FullId))
                        result.Add(t);
                }
            }
            catch { }
        }

        return result;
    }

    public sealed record LyricsLine(TimeSpan Begin, TimeSpan End, string Text);
    public sealed record LyricsResult(string PlainText, IReadOnlyList<LyricsLine> Lines);

    public async Task<LyricsResult?> GetLyricsResultAsync(Track track)
    {
        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "audio_id", track.FullId }
            };

            var json = await _invoke.InvokeAsync("audio.getLyrics", parameters);
            var root = JObject.Parse(json);

            var lines = new List<LyricsLine>();
            if (root["lyrics"]?["timestamps"] is JArray timestamps && timestamps.Count > 0)
            {
                foreach (var t in timestamps)
                {
                    var lineText = t["line"]?.ToString();
                    if (string.IsNullOrWhiteSpace(lineText)) continue;
                    var beginMs = t["begin"]?.Value<long>() ?? 0;
                    var endMs = t["end"]?.Value<long>() ?? (beginMs + 4000);
                    lines.Add(new LyricsLine(TimeSpan.FromMilliseconds(beginMs), TimeSpan.FromMilliseconds(endMs), lineText));
                }
            }

            var text = root["lyrics"]?["text"]?.ToString();
            if (string.IsNullOrWhiteSpace(text) && lines.Count > 0)
                text = string.Join(Environment.NewLine, lines.Select(l => l.Text));

            if (string.IsNullOrWhiteSpace(text) && track.LyricsId is > 0)
            {
                var legacyParams = new VkParameters { { "lyrics_id", track.LyricsId.Value } };
                var legacyJson = await _invoke.InvokeAsync("audio.getLyrics", legacyParams);
                var legacyRoot = JObject.Parse(legacyJson);
                text = legacyRoot["text"]?.ToString();
            }

            return string.IsNullOrWhiteSpace(text) && lines.Count == 0
                ? null
                : new LyricsResult(text ?? string.Empty, lines);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> GetLyricsAsync(Track track)
    {
        var res = await GetLyricsResultAsync(track);
        return res?.PlainText;
    }

    public async Task<Playlist> CreatePlaylistAsync(string title, string? description = null)
    {
        if (CurrentAccount is null)
            throw new InvalidOperationException("Не выполнен вход в аккаунт.");

        var parameters = new VkParameters
        {
            { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
            { "owner_id", CurrentAccount.UserId },
            { "title", title.Trim() }
        };
        if (!string.IsNullOrWhiteSpace(description))
            parameters.Add("description", description.Trim());

        var json = await _invoke.InvokeAsync("audio.createPlaylist", parameters);
        var root = JObject.Parse(json);
        return new Playlist
        {
            Id = root["id"]?.Value<long>() ?? 0,
            OwnerId = root["owner_id"]?.Value<long>() ?? CurrentAccount.UserId,
            AccessKey = root["access_key"]?.ToString(),
            Title = root["title"]?.ToString() ?? title.Trim(),
            Count = 0
        };
    }

    public async Task AddToPlaylistAsync(Track track, long ownerId, long playlistId)
    {
        var parameters = new VkParameters
        {
            { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
            { "owner_id", ownerId },
            { "playlist_id", playlistId },
            { "audio_ids", track.FullId }
        };
        await _invoke.InvokeAsync("audio.addToPlaylist", parameters);
    }

    public async Task<bool> AddTrackAsync(Track track)
    {
        var parameters = new VkParameters
        {
            { "audio_id", track.Id },
            { "owner_id", track.OwnerId }
        };
        await _invoke.InvokeAsync("audio.add", parameters);
        track.IsAdded = true;
        _myTrackIds.Add(track.FullId);
        return true;
    }

    public async Task<bool> DeleteTrackAsync(Track track)
    {
        var parameters = new VkParameters
        {
            { "audio_id", track.Id },
            { "owner_id", track.OwnerId }
        };
        await _invoke.InvokeAsync("audio.delete", parameters);
        track.IsAdded = false;
        _myTrackIds.Remove(track.FullId);
        return true;
    }

    public async Task SetBroadcastAsync(Track? track)
    {
        try
        {
            var parameters = new VkParameters();
            if (track is not null)
                parameters.Add("audio", track.FullId);
            await _invoke.InvokeAsync("audio.setBroadcast", parameters);
        }
        catch
        {
            // Non-fatal
        }
    }

    public async Task<string?> RefreshTrackUrlAsync(Track track)
    {
        try
        {
            var parameters = new VkParameters
            {
                { "device_id", await _deviceIdStore.GetDeviceIdAsync() },
                { "audios", track.FullId }
            };
            var json = await _invoke.InvokeAsync("audio.getById", parameters);
            var arr = JArray.Parse(json);
            var url = arr.FirstOrDefault()?["url"]?.ToString();
            if (!string.IsNullOrEmpty(url))
                track.Url = url;
            return url;
        }
        catch
        {
            return track.Url;
        }
    }

    private static string ExtractTokenIfUrl(string input)
    {
        if (!input.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
            return input;

        var idx = input.IndexOf("access_token=", StringComparison.OrdinalIgnoreCase);
        var rest = input[(idx + "access_token=".Length)..];
        var amp = rest.IndexOf('&');
        return amp >= 0 ? rest[..amp] : rest;
    }

    private List<Track> ParseTrackList(string json, bool defaultIsAdded)
    {
        JArray? items = null;
        var trimmed = json.TrimStart();
        if (trimmed.StartsWith('['))
        {
            items = JArray.Parse(json);
        }
        else
        {
            var root = JObject.Parse(json);
            items = root["items"] as JArray ?? root["audios"] as JArray;
        }

        if (items is null)
            return [];

        var result = new List<Track>(items.Count);
        foreach (var item in items)
        {
            var thumb = item["album"]?["thumb"];
            var coverLarge = thumb?["photo_600"]?.ToString()
                ?? thumb?["photo_300"]?.ToString()
                ?? thumb?["photo_270"]?.ToString();
            var coverThumb = thumb?["photo_135"]?.ToString()
                ?? thumb?["photo_68"]?.ToString()
                ?? coverLarge;

            long id = item["id"]?.Value<long>() ?? 0;
            long ownerId = item["owner_id"]?.Value<long>() ?? 0;
            var fullId = $"{ownerId}_{id}";

            result.Add(new Track
            {
                Id = id,
                OwnerId = ownerId,
                AccessKey = item["access_key"]?.ToString(),
                Title = item["title"]?.ToString() ?? "Без названия",
                Artist = item["artist"]?.ToString() ?? "Неизвестный исполнитель",
                DurationSeconds = item["duration"]?.Value<int>() ?? 0,
                Url = item["url"]?.ToString(),
                CoverUrl = coverLarge,
                CoverThumbUrl = coverThumb,
                AlbumId = item["album"]?["id"]?.Value<long>(),
                LyricsId = item["lyrics_id"]?.Value<long>(),
                IsExplicit = item["is_explicit"]?.Value<bool>() ?? false,
                IsAdded = defaultIsAdded || _myTrackIds.Contains(fullId)
            });
        }
        return result;
    }
}
