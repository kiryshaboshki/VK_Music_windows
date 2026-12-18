using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;

namespace VkMusic.Desktop.Services;

public sealed class ImageCacheService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ConcurrentDictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _map = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _lru = new();
    private readonly object _lock = new();
    private const int MaxEntries = 72;

    public async Task<BitmapImage?> GetImageAsync(string? url, int decodeWidth = 96)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var cacheKey = $"{decodeWidth}:{url}";
        lock (_lock)
        {
            if (_map.TryGetValue(cacheKey, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Image;
            }
        }

        try
        {
            var bytes = await _http.GetByteArrayAsync(url);
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = decodeWidth;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();

            lock (_lock)
            {
                if (_map.TryGetValue(cacheKey, out var existing))
                    return existing.Value.Image;

                var node = new LinkedListNode<(string, BitmapImage)>((cacheKey, bmp));
                _lru.AddFirst(node);
                _map[cacheKey] = node;

                while (_lru.Count > MaxEntries)
                {
                    var last = _lru.Last;
                    if (last is null) break;
                    _lru.RemoveLast();
                    _map.TryRemove(last.Value.Key, out _);
                }
            }

            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static Color ExtractDominantColor(BitmapSource? bitmap)
    {
        if (bitmap is null)
            return Color.FromRgb(0x3B, 0x82, 0xF6);

        try
        {
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(
                8.0 / Math.Max(1, bitmap.PixelWidth),
                8.0 / Math.Max(1, bitmap.PixelHeight)));

            var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);

            long r = 0, g = 0, b = 0, count = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte pb = pixels[i];
                byte pg = pixels[i + 1];
                byte pr = pixels[i + 2];
                // Skip near-black and near-white pixels for vibrant accent
                int max = Math.Max(pr, Math.Max(pg, pb));
                int min = Math.Min(pr, Math.Min(pg, pb));
                if (max < 35 || min > 220) continue;
                r += pr; g += pg; b += pb; count++;
            }

            if (count == 0)
                return Color.FromRgb(0x3B, 0x82, 0xF6);

            return Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
        }
        catch
        {
            return Color.FromRgb(0x3B, 0x82, 0xF6);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _lru.Clear();
            _map.Clear();
        }
    }
}
