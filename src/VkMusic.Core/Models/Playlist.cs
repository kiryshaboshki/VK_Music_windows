namespace VkMusic.Core.Models;

public sealed class Playlist
{
    public long Id { get; init; }
    public long OwnerId { get; init; }
    public string? AccessKey { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? CoverUrl { get; init; }
    public int Count { get; init; }
    public long Followers { get; init; }
    public bool IsFollowing { get; set; }
    public List<Track> Tracks { get; init; } = [];

    public string FullId => $"{OwnerId}_{Id}";
}
