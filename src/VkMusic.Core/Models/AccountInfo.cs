namespace VkMusic.Core.Models;

public sealed class AccountInfo
{
    public long UserId { get; init; }
    public string FullName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string EncryptedToken { get; set; } = string.Empty;
    public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
}
