using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VkMusic.Core.Models;

namespace VkMusic.Core.Services;

public sealed partial class AudioCacheService
{
    private readonly string _cacheDir;
    private readonly SettingsService _settings;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    [GeneratedRegex("""METHOD=([^,\s]+)(?:,URI="([^"]+)")?(?:,IV=0x([0-9a-fA-F]+))?""")]
    private static partial Regex HlsKeyRegex();

    public AudioCacheService(SettingsService settings)
    {
        _settings = settings;
        _cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VkMusic", "cache");
        Directory.CreateDirectory(_cacheDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("VKAndroidApp/8.154-99999 (Android 13; SDK 33; arm64-v8a; Pixel 7; ru)");
    }

    public string CacheDirectory => _cacheDir;

    public string? TryGetCachedPath(string fullId)
    {
        foreach (var ext in new[] { ".mp3", ".ts" })
        {
            var path = Path.Combine(_cacheDir, $"{fullId}{ext}");
            if (!File.Exists(path))
                continue;

            var info = new FileInfo(path);
            if (info.Length < 4096)
                continue;

            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
            return path;
        }
        return null;
    }

    public long GetCacheSizeBytes()
    {
        try
        {
            return Directory.EnumerateFiles(_cacheDir)
                .Where(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                .Sum(f => new FileInfo(f).Length);
        }
        catch
        {
            return 0;
        }
    }

    public void ClearCache()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_cacheDir))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    public async Task<string?> EnsureCachedAsync(Track track, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(track.Url))
            return null;

        var existing = TryGetCachedPath(track.FullId);
        if (existing is not null)
            return existing;

        var isHls = track.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
        if (!_settings.Current.CacheEnabled && !isHls)
            return null;

        var sem = _locks.GetOrAdd(track.FullId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        try
        {
            existing = TryGetCachedPath(track.FullId);
            if (existing is not null)
                return existing;

            if (isHls)
                return await DownloadHlsToCacheAsync(track, ct);

            var target = Path.Combine(_cacheDir, $"{track.FullId}.mp3");
            var temp = target + ".tmp";

            using var resp = await _http.GetAsync(track.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await resp.Content.CopyToAsync(fs, ct);
            }

            File.Move(temp, target, overwrite: true);
            EnforceCacheLimit();
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            sem.Release();
        }
    }

    private async Task<string?> DownloadHlsToCacheAsync(Track track, CancellationToken ct)
    {
        var plan = await PrepareHlsPlanAsync(track, ct);
        if (plan is null) return null;

        var target = Path.Combine(_cacheDir, $"{track.FullId}.ts");
        var temp = target + ".tmp";

        var results = new byte[plan.Segments.Count][];
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = plan.Segments.Select(async (seg, index) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                results[index] = await FetchAndDecryptSegmentAsync(seg, ct);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);

        await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            foreach (var chunk in results)
                await fs.WriteAsync(chunk, ct);
        }

        File.Move(temp, target, overwrite: true);
        EnforceCacheLimit();
        return target;
    }

    public sealed record HlsSegment(Uri Url, byte[]? Key, byte[]? Iv, long Seq);
    public sealed record HlsPlan(Track Track, IReadOnlyList<HlsSegment> Segments);

    public async Task<HlsPlan?> PrepareHlsPlanAsync(Track track, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(track.Url)) return null;

        var playlistUrl = new Uri(track.Url);
        var m3u8Text = await _http.GetStringAsync(playlistUrl, ct);

        var lines = m3u8Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)))
        {
            var variantLine = lines.FirstOrDefault(l => !l.StartsWith('#'));
            if (string.IsNullOrWhiteSpace(variantLine))
                return null;
            playlistUrl = new Uri(playlistUrl, variantLine.Trim());
            m3u8Text = await _http.GetStringAsync(playlistUrl, ct);
            lines = m3u8Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        }

        byte[]? aesKey = null;
        byte[]? explicitIv = null;
        long mediaSequence = 0;
        var segments = new List<HlsSegment>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSequence);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var match = HlsKeyRegex().Match(line);
                if (match.Success)
                {
                    var method = match.Groups[1].Value;
                    if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                    {
                        aesKey = null;
                        explicitIv = null;
                    }
                    else if (method.Equals("AES-128", StringComparison.OrdinalIgnoreCase) && match.Groups[2].Success)
                    {
                        var keyUri = new Uri(playlistUrl, match.Groups[2].Value);
                        aesKey = await _http.GetByteArrayAsync(keyUri, ct);
                        explicitIv = match.Groups[3].Success ? ParseHexIv(match.Groups[3].Value) : null;
                    }
                }
            }
            else if (!line.StartsWith('#'))
            {
                segments.Add(new HlsSegment(new Uri(playlistUrl, line), aesKey, explicitIv, mediaSequence++));
            }
        }

        return segments.Count > 0 ? new HlsPlan(track, segments) : null;
    }

    public async Task<byte[]> FetchAndDecryptSegmentAsync(HlsSegment seg, CancellationToken ct = default)
    {
        var data = await _http.GetByteArrayAsync(seg.Url, ct);
        if (seg.Key is not null)
        {
            var iv = seg.Iv ?? BuildSequenceIv(seg.Seq);
            data = DecryptAes128Cbc(data, seg.Key, iv);
        }
        return data;
    }

    public void CommitCachedTs(string fullId, string tempPath)
    {
        try
        {
            if (!_settings.Current.CacheEnabled)
            {
                File.Delete(tempPath);
                return;
            }
            var target = Path.Combine(_cacheDir, $"{fullId}.ts");
            File.Move(tempPath, target, overwrite: true);
            EnforceCacheLimit();
        }
        catch { }
    }

    private static byte[] DecryptAes128Cbc(byte[] cipher, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
    }

    private static byte[] BuildSequenceIv(long seq)
    {
        var iv = new byte[16];
        var bytes = BitConverter.GetBytes(seq);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(bytes);
        Array.Copy(bytes, 0, iv, 8, 8);
        return iv;
    }

    private static byte[] ParseHexIv(string hex)
    {
        var padded = hex.PadLeft(32, '0');
        return Convert.FromHexString(padded[^32..]);
    }

    public static string GetTrackBaseFileName(Track track) =>
        SanitizeFileName($"{track.Artist} - {track.Title}");

    public HashSet<string> BuildDownloadedIndex(string baseFolder)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(baseFolder))
                return set;

            foreach (var file in Directory.EnumerateFiles(baseFolder, "*.*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                {
                    set.Add(Path.GetFileNameWithoutExtension(file));
                }
            }
        }
        catch { }
        return set;
    }

    public string? FindExistingDownloadedFile(Track track, string folder)
    {
        var safeName = GetTrackBaseFileName(track);
        foreach (var ext in new[] { ".mp3", ".ts", ".m4a" })
        {
            var candidate = Path.Combine(folder, $"{safeName}{ext}");
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 4096)
                return candidate;
        }
        return null;
    }

    public async Task<string> DownloadToFolderAsync(Track track, string folder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var existingFile = FindExistingDownloadedFile(track, folder);
        if (existingFile is not null)
            return existingFile;

        if (string.IsNullOrEmpty(track.Url))
            throw new InvalidOperationException("Track URL is empty.");

        var safeName = GetTrackBaseFileName(track);

        var cached = await EnsureCachedAsync(track, ct);
        if (cached is null)
            throw new InvalidOperationException("Не удалось загрузить аудиофайл.");

        var ext = Path.GetExtension(cached);
        var outputPath = Path.Combine(folder, $"{safeName}{ext}");
        File.Copy(cached, outputPath, overwrite: true);

        if (_settings.Current.EmbedTagsOnDownload && ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            await WriteId3TagsAsync(outputPath, track, ct);

        return outputPath;
    }

    public async Task<int> DownloadPlaylistAsync(
        string playlistTitle,
        IReadOnlyList<Track> tracks,
        string baseFolder,
        Func<Track, Task<string?>> refreshUrl,
        Action<int, int, string>? onProgress = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        CancellationToken ct = default)
    {
        var targetDir = Path.Combine(baseFolder, SanitizeFileName(playlistTitle));
        Directory.CreateDirectory(targetDir);

        var snapshot = tracks.ToList();
        int done = 0;
        foreach (var track in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            if (waitIfPausedAsync is not null)
                await waitIfPausedAsync(ct);

            onProgress?.Invoke(done, snapshot.Count, $"{track.Artist} — {track.Title}");
            try
            {
                if (string.IsNullOrEmpty(track.Url))
                    track.Url = await refreshUrl(track);
                if (!string.IsNullOrEmpty(track.Url))
                    await DownloadToFolderAsync(track, targetDir, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }

            done++;
            onProgress?.Invoke(done, snapshot.Count, $"{track.Artist} — {track.Title}");
        }
        return done;
    }

    public List<Playlist> ScanDownloadedPlaylists(string baseFolder)
    {
        var result = new List<Playlist>();
        if (!Directory.Exists(baseFolder))
            return result;

        // Root folder tracks -> "Отдельные треки"
        var rootTracks = ScanFolderTracks(baseFolder);
        if (rootTracks.Count > 0)
        {
            result.Add(new Playlist
            {
                Id = -1,
                OwnerId = -1,
                Title = "Отдельные треки",
                Count = rootTracks.Count,
                Tracks = rootTracks
            });
        }

        // Subfolders -> downloaded playlists
        foreach (var dir in Directory.EnumerateDirectories(baseFolder))
        {
            var tracks = ScanFolderTracks(dir);
            if (tracks.Count == 0) continue;
            result.Add(new Playlist
            {
                Id = -2,
                OwnerId = -1,
                Title = Path.GetFileName(dir),
                Count = tracks.Count,
                Tracks = tracks
            });
        }

        return result;
    }

    private static List<Track> ScanFolderTracks(string folder)
    {
        var tracks = new List<Track>();
        long syntheticId = 1;
        foreach (var file in Directory.EnumerateFiles(folder)
            .Where(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)))
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            string title = fileName;
            string artist = "Локальный файл";
            int durationSec = 0;

            var dashIdx = fileName.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0)
            {
                artist = fileName[..dashIdx].Trim();
                title = fileName[(dashIdx + 3)..].Trim();
            }

            try
            {
                using var tagFile = TagLib.File.Create(file);
                if (!string.IsNullOrWhiteSpace(tagFile.Tag.Title))
                    title = tagFile.Tag.Title;
                if (tagFile.Tag.Performers.Length > 0 && !string.IsNullOrWhiteSpace(tagFile.Tag.Performers[0]))
                    artist = tagFile.Tag.Performers[0];
                durationSec = (int)tagFile.Properties.Duration.TotalSeconds;
            }
            catch { }

            tracks.Add(new Track
            {
                Id = syntheticId++,
                OwnerId = -1,
                Title = title,
                Artist = artist,
                DurationSeconds = durationSec,
                Url = file,
                IsAdded = true
            });
        }
        return tracks;
    }

    private async Task WriteId3TagsAsync(string filePath, Track track, CancellationToken ct)
    {
        try
        {
            using var tagFile = TagLib.File.Create(filePath);
            tagFile.Tag.Title = track.Title;
            tagFile.Tag.Performers = [track.Artist];

            if (!string.IsNullOrEmpty(track.CoverUrl))
            {
                var imgBytes = await _http.GetByteArrayAsync(track.CoverUrl, ct);
                tagFile.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(imgBytes))
                {
                    Type = TagLib.PictureType.FrontCover,
                    MimeType = "image/jpeg"
                }];
            }

            tagFile.Save();
        }
        catch { }
    }

    private void EnforceCacheLimit()
    {
        try
        {
            var maxBytes = Math.Max(64, _settings.Current.MaxCacheSizeMb) * 1024L * 1024L;
            var files = Directory.EnumerateFiles(_cacheDir)
                .Where(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.LastAccessTimeUtc)
                .ToList();

            var total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= maxBytes)
                    break;
                try
                {
                    total -= file.Length;
                    file.Delete();
                }
                catch { }
            }
        }
        catch { }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "track" : cleaned;
    }
}
