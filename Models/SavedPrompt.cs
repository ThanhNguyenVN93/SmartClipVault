using System;

namespace SmartClipVault.Models;

public sealed class SavedPrompt
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Trigger { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public long UseCount { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
