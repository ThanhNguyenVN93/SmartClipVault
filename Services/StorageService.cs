using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using SmartClipVault.Data;
using SmartClipVault.Models;

namespace SmartClipVault.Services;

public sealed record StorageStats(
    int TotalClips,
    int ImageFileCount,
    long ImageBytes,
    int OrphanFileCount);

public static class StorageService
{
    public static StorageStats GetStorageStats(DatabaseService db, string? imageDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var dir = string.IsNullOrWhiteSpace(imageDirectory)
            ? ClipboardMonitorService.ImageDirectory
            : imageDirectory;

        var totalClips = db.GetTotalClipCount();
        var referenced = db.GetReferencedImagePaths()
            .Select(NormalizePathSafe)
            .Where(p => p is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        int fileCount = 0;
        long totalBytes = 0;
        int orphanCount = 0;

        if (Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.png", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        continue;

                    fileCount++;
                    totalBytes += info.Length;
                    var norm = NormalizePathSafe(file);
                    if (norm is not null && !referenced.Contains(norm))
                        orphanCount++;
                }
                catch
                {
                }
            }
        }

        return new StorageStats(totalClips, fileCount, totalBytes, orphanCount);
    }

    public static int DeleteOrphanImages(DatabaseService db, string? imageDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var dir = string.IsNullOrWhiteSpace(imageDirectory)
            ? ClipboardMonitorService.ImageDirectory
            : imageDirectory;

        if (!Directory.Exists(dir) || (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
            return 0;

        var referenced = db.GetReferencedImagePaths()
            .Select(NormalizePathSafe)
            .Where(p => p is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        int deleted = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.png", SearchOption.TopDirectoryOnly))
        {
            var norm = NormalizePathSafe(file);
            if (norm is not null && !referenced.Contains(norm))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        continue;

                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                }
            }
        }

        return deleted;
    }

    private static string? NormalizePathSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    public static string BuildImagesMarkdown(IReadOnlyList<ClipItem> imageClips)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# SmartClipVault — Exported Images & OCR");
        sb.AppendLine();

        foreach (var clip in imageClips.Where(c => !c.IsSensitive && c.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(c.ImagePath)))
        {
            var uriPath = clip.ImagePath!.Replace('\\', '/');
            sb.AppendLine($"## Clip #{clip.Id} ({clip.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm})");
            sb.AppendLine();
            sb.AppendLine($"![Clip {clip.Id}]({uriPath})");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(clip.OcrText))
            {
                var fence = GetSafeCodeFence(clip.OcrText);
                sb.AppendLine("**OCR Text:**");
                sb.AppendLine($"{fence}text");
                sb.AppendLine(clip.OcrText.TrimEnd());
                sb.AppendLine(fence);
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    public static void ExportImagesToMarkdownFile(IReadOnlyList<ClipItem> imageClips, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        WriteAtomicTextFile(outputPath, BuildImagesMarkdown(imageClips));
    }

    public static string BuildImagesHtml(IReadOnlyList<ClipItem> imageClips, string? allowedImageDirectory = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<title>SmartClipVault — Exported Images &amp; OCR</title>");
        sb.AppendLine("<style>body{font-family:Segoe UI,sans-serif;background:#1e1e1e;color:#d4d4d4;max-width:960px;margin:24px auto;padding:0 16px;} .card{background:#252526;border:1px solid #3a3a3a;border-radius:6px;padding:16px;margin-bottom:20px;} img{max-width:100%;border-radius:4px;border:1px solid #3a3a3a;} pre{background:#1e1e1e;padding:12px;border-radius:4px;overflow-x:auto;white-space:pre-wrap;border:1px solid #333;}</style>");
        sb.AppendLine("</head><body><h1>SmartClipVault — Exported Images &amp; OCR</h1>");

        foreach (var clip in imageClips.Where(c => !c.IsSensitive && c.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(c.ImagePath)))
        {
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<h3>Clip #{clip.Id} &middot; {WebUtility.HtmlEncode(clip.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}</h3>");

            var baseDir = !string.IsNullOrWhiteSpace(allowedImageDirectory)
                ? allowedImageDirectory
                : Path.GetPathRoot(clip.ImagePath);

            if (!string.IsNullOrEmpty(baseDir) &&
                PasteHelper.TryValidateImagePath(clip.ImagePath, out var validatedPath, baseDir))
            {
                try
                {
                    using var stream = PasteHelper.OpenValidatedImageStream(validatedPath);
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    var b64 = Convert.ToBase64String(ms.ToArray());
                    sb.AppendLine($"<img src=\"data:image/png;base64,{b64}\" alt=\"Clip {clip.Id}\"/>");
                }
                catch
                {
                    sb.AppendLine("<p><em>[Image could not be embedded]</em></p>");
                }
            }
            else
            {
                sb.AppendLine("<p><em>[Image could not be embedded]</em></p>");
            }

            if (!string.IsNullOrWhiteSpace(clip.OcrText))
            {
                sb.AppendLine("<h4>OCR Text</h4>");
                sb.AppendLine($"<pre>{WebUtility.HtmlEncode(clip.OcrText)}</pre>");
            }

            sb.AppendLine("</div>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    public static void ExportImagesToHtmlFile(IReadOnlyList<ClipItem> imageClips, string outputPath, string? allowedImageDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        WriteAtomicTextFile(outputPath, BuildImagesHtml(imageClips, allowedImageDirectory));
    }

    public static string BuildBoardMarkdown(string boardName, IReadOnlyList<ClipItem> boardClips)
    {
        var safeBoardName = (boardName ?? string.Empty).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        var sb = new StringBuilder();
        sb.AppendLine($"# Board: {safeBoardName}");
        sb.AppendLine();

        foreach (var clip in boardClips.Where(c => !c.IsSensitive))
        {
            sb.AppendLine($"### Clip #{clip.Id} · {clip.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            sb.AppendLine();
            if (clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(clip.ImagePath))
            {
                sb.AppendLine($"![Clip {clip.Id}]({clip.ImagePath.Replace('\\', '/')})");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(clip.OcrText))
                {
                    var fence = GetSafeCodeFence(clip.OcrText);
                    sb.AppendLine($"{fence}text");
                    sb.AppendLine(clip.OcrText.TrimEnd());
                    sb.AppendLine(fence);
                    sb.AppendLine();
                }
            }
            else if (!string.IsNullOrWhiteSpace(clip.TextContent))
            {
                sb.AppendLine(clip.TextContent.TrimEnd());
                sb.AppendLine();
            }
            sb.AppendLine("---");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static void ExportBoardToMarkdownFile(string boardName, IReadOnlyList<ClipItem> boardClips, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        WriteAtomicTextFile(outputPath, BuildBoardMarkdown(boardName, boardClips));
    }

    private static string GetSafeCodeFence(string text)
    {
        int maxRun = 2;
        int currentRun = 0;
        foreach (char ch in text)
        {
            if (ch == '`')
            {
                currentRun++;
                if (currentRun > maxRun)
                    maxRun = currentRun;
            }
            else
            {
                currentRun = 0;
            }
        }
        return new string('`', maxRun + 1);
    }

    private static void WriteAtomicTextFile(string outputPath, string content)
    {
        var tmp = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
            }
            File.Move(tmp, outputPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
