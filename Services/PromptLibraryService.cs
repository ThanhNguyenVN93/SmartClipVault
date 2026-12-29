using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SmartClipVault.Models;

namespace SmartClipVault.Services;

public static class PromptLibraryService
{
    private const int MaxImportBytes = 2 * 1024 * 1024; // 2 MB safety cap

    private sealed record PromptDto(string Title, string Content, string? Trigger, string? Tags, bool? IsPinned);

    public static string ExportToJson(IReadOnlyList<SavedPrompt> prompts)
    {
        var dtos = prompts
            .Where(p => !string.IsNullOrWhiteSpace(p.Title) && !string.IsNullOrWhiteSpace(p.Content))
            .Select(p => new PromptDto(
                p.Title.Trim(),
                p.Content,
                string.IsNullOrWhiteSpace(p.Trigger) ? null : p.Trigger.Trim(),
                string.IsNullOrWhiteSpace(p.Tags) ? null : p.Tags.Trim(),
                p.IsPinned ? true : null))
            .ToArray();

        return JsonSerializer.Serialize(dtos, new JsonSerializerOptions { WriteIndented = true });
    }

    public static void ExportToFile(string filePath, IReadOnlyList<SavedPrompt> prompts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var json = ExportToJson(prompts);
        var tmp = filePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, filePath, overwrite: true);
    }

    public static IReadOnlyList<SavedPrompt> ImportFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<SavedPrompt>();

        var dtos = JsonSerializer.Deserialize<List<PromptDto>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (dtos is null)
            return Array.Empty<SavedPrompt>();

        var result = new List<SavedPrompt>();
        foreach (var dto in dtos)
        {
            if (string.IsNullOrWhiteSpace(dto.Title) || string.IsNullOrWhiteSpace(dto.Content))
                continue;

            result.Add(new SavedPrompt
            {
                Title = dto.Title.Trim(),
                Content = dto.Content,
                Trigger = dto.Trigger?.Trim() ?? string.Empty,
                Tags = dto.Tags?.Trim() ?? string.Empty,
                IsPinned = dto.IsPinned ?? false
            });
        }
        return result;
    }

    public static IReadOnlyList<SavedPrompt> ImportFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("Prompt library file not found.", filePath);
        if (info.Length > MaxImportBytes)
            throw new InvalidDataException("Prompt library file exceeds 2 MB limit.");

        var json = File.ReadAllText(filePath);
        return ImportFromJson(json);
    }

    public static string ExportToMarkdown(IReadOnlyList<SavedPrompt> prompts)
    {
        var blocks = new List<string>();
        foreach (var p in prompts.Where(p => !string.IsNullOrWhiteSpace(p.Title) && !string.IsNullOrWhiteSpace(p.Content)))
        {
            var lines = new List<string>
            {
                "---",
                $"title: {p.Title.Trim()}"
            };
            if (!string.IsNullOrWhiteSpace(p.Trigger))
                lines.Add($"trigger: {p.Trigger.Trim()}");
            if (!string.IsNullOrWhiteSpace(p.Tags))
                lines.Add($"tags: {p.Tags.Trim()}");
            if (p.IsPinned)
                lines.Add("pinned: true");
            lines.Add("---");
            lines.Add(p.Content.TrimEnd());
            blocks.Add(string.Join(Environment.NewLine, lines));
        }
        return string.Join($"{Environment.NewLine}{Environment.NewLine}<!-- prompt -->{Environment.NewLine}{Environment.NewLine}", blocks);
    }

    public static void ExportToMarkdownFile(string filePath, IReadOnlyList<SavedPrompt> prompts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var md = ExportToMarkdown(prompts);
        var tmp = filePath + ".tmp";
        File.WriteAllText(tmp, md);
        File.Move(tmp, filePath, overwrite: true);
    }

    public static IReadOnlyList<SavedPrompt> ImportFromMarkdown(string markdown, string? fallbackTitle = null)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return Array.Empty<SavedPrompt>();

        var sections = markdown.Split("<!-- prompt -->", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<SavedPrompt>();

        for (int sIdx = 0; sIdx < sections.Length; sIdx++)
        {
            var section = sections[sIdx].Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
            if (string.IsNullOrWhiteSpace(section))
                continue;

            string title = string.Empty;
            string trigger = string.Empty;
            string tags = string.Empty;
            bool isPinned = false;
            string content = section;

            if (section.StartsWith("---\n", StringComparison.Ordinal))
            {
                var endFm = section.IndexOf("\n---", 4, StringComparison.Ordinal);
                if (endFm > 0)
                {
                    var fmBlock = section[4..endFm];
                    content = section[(endFm + 4)..].TrimStart('\n');

                    foreach (var line in fmBlock.Split('\n'))
                    {
                        var colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        var key = line[..colon].Trim().ToLowerInvariant();
                        var val = line[(colon + 1)..].Trim().Trim('"', '\'');
                        switch (key)
                        {
                            case "title": title = val; break;
                            case "trigger": trigger = val; break;
                            case "tags": tags = val; break;
                            case "pinned": isPinned = val.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                var baseName = string.IsNullOrWhiteSpace(fallbackTitle) ? "Imported Prompt" : fallbackTitle.Trim();
                title = sections.Length > 1 ? $"{baseName} {sIdx + 1}" : baseName;
            }

            if (!string.IsNullOrWhiteSpace(content))
            {
                result.Add(new SavedPrompt
                {
                    Title = title,
                    Content = content.Replace("\n", Environment.NewLine, StringComparison.Ordinal),
                    Trigger = trigger,
                    Tags = tags,
                    IsPinned = isPinned
                });
            }
        }

        return result;
    }

    public static IReadOnlyList<SavedPrompt> ImportFromMarkdownFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("Prompt markdown file not found.", filePath);
        if (info.Length > MaxImportBytes)
            throw new InvalidDataException("Prompt markdown file exceeds 2 MB limit.");

        var md = File.ReadAllText(filePath);
        return ImportFromMarkdown(md, Path.GetFileNameWithoutExtension(filePath));
    }
}
