namespace VkMusic.Core.Models;

public sealed class Track
{
    public long Id { get; init; }
    public long OwnerId { get; init; }
    public string? AccessKey { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public int DurationSeconds { get; init; }
    public string? Url { get; set; }
    public string? CoverUrl { get; init; }
    public string? CoverThumbUrl { get; init; }
    public long? AlbumId { get; init; }
    public long? LyricsId { get; init; }
    public bool IsExplicit { get; init; }
    public bool IsAdded { get; set; }

    public string FullId => $"{OwnerId}_{Id}";

    public string DurationFormatted
    {
        get
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, DurationSeconds));
            return ts.TotalHours >= 1
                ? ts.ToString(@"h\:mm\:ss")
                : ts.ToString(@"m\:ss");
        }
    }
}
