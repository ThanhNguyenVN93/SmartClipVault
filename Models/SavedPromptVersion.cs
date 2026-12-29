using System;

namespace SmartClipVault.Models;

public sealed class SavedPromptVersion
{
    public long Id { get; set; }
    public long PromptId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string Trigger { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; } = DateTime.UtcNow;
}
