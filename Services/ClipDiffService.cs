using System;
using System.Collections.Generic;
using System.Linq;
using SmartClipVault.Models;

namespace SmartClipVault.Services;

public enum DiffLineKind
{
    Unchanged,
    Added,
    Removed
}

public sealed record DiffLine(DiffLineKind Kind, string Text);

public sealed record SimilarClipPair(ClipItem Newer, ClipItem Older, double Similarity);

public static class ClipDiffService
{
    public static bool AreEquivalent(string? a, string? b, bool ignoreWhitespace = false, bool ignoreCase = false)
    {
        var left = a ?? string.Empty;
        var right = b ?? string.Empty;

        if (ignoreWhitespace)
        {
            left = NormalizeWhitespace(left);
            right = NormalizeWhitespace(right);
        }

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    public static IReadOnlyList<DiffLine> ComputeLineDiff(
        string? leftText,
        string? rightText,
        bool ignoreWhitespace = false,
        bool ignoreCase = false)
    {
        var leftLines = SplitLines(leftText);
        var rightLines = SplitLines(rightText);

        // Guard against pathological O(N*M) memory on huge clips; fall back to simple line comparison.
        if ((long)leftLines.Length * rightLines.Length > 250_000L)
            return ComputeFallbackDiff(leftLines, rightLines, ignoreWhitespace, ignoreCase);

        int n = leftLines.Length;
        int m = rightLines.Length;
        var lcs = new int[n + 1, m + 1];

        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                if (AreEquivalent(leftLines[i], rightLines[j], ignoreWhitespace, ignoreCase))
                    lcs[i, j] = lcs[i + 1, j + 1] + 1;
                else
                    lcs[i, j] = Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var result = new List<DiffLine>(n + m);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (AreEquivalent(leftLines[x], rightLines[y], ignoreWhitespace, ignoreCase))
            {
                result.Add(new DiffLine(DiffLineKind.Unchanged, leftLines[x]));
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                result.Add(new DiffLine(DiffLineKind.Removed, leftLines[x]));
                x++;
            }
            else
            {
                result.Add(new DiffLine(DiffLineKind.Added, rightLines[y]));
                y++;
            }
        }

        while (x < n)
            result.Add(new DiffLine(DiffLineKind.Removed, leftLines[x++]));

        while (y < m)
            result.Add(new DiffLine(DiffLineKind.Added, rightLines[y++]));

        return result;
    }

    public static string Merge(IEnumerable<string?> clips, string separator = "\n---\n")
        => string.Join(separator, clips.Where(c => !string.IsNullOrEmpty(c)));

    public static IReadOnlyList<long> FindDuplicateClipIds(IEnumerable<ClipItem> clips)
    {
        // Assumes clips are ordered newest-first, or sorts newest-first before deduplicating.
        var ordered = clips
            .Where(c => c.ContentType == ClipContentType.Text &&
                        !c.IsSensitive &&
                        !string.IsNullOrEmpty(c.TextContent))
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .ToList();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicatesToDelete = new List<long>();

        // First mark all pinned/starred texts as kept so we never delete a pinned/starred item as a duplicate.
        foreach (var clip in ordered.Where(c => c.PinBoardId.HasValue || c.IsStarred))
            seen.Add(clip.TextContent!);

        foreach (var clip in ordered)
        {
            if (clip.PinBoardId.HasValue || clip.IsStarred)
                continue;

            if (!seen.Add(clip.TextContent!))
                duplicatesToDelete.Add(clip.Id);
        }

        return duplicatesToDelete;
    }

    public static double ComputeSimilarity(string? a, string? b)
    {
        var left = a ?? string.Empty;
        var right = b ?? string.Empty;

        if (left.Length == 0 && right.Length == 0)
            return 1.0;
        if (left.Length == 0 || right.Length == 0)
            return 0.0;
        if (string.Equals(left, right, StringComparison.Ordinal))
            return 1.0;

        if (left.Length == 1 || right.Length == 1)
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0;

        // Sørensen–Dice coefficient over character bigrams (O(N+M), fast for large clips).
        var leftBigrams = BuildBigramCounts(left);
        var rightBigrams = BuildBigramCounts(right);

        int intersection = 0;
        int totalLeft = left.Length - 1;
        int totalRight = right.Length - 1;

        foreach (var kv in leftBigrams)
        {
            if (rightBigrams.TryGetValue(kv.Key, out var rCount))
                intersection += Math.Min(kv.Value, rCount);
        }

        return (2.0 * intersection) / (totalLeft + totalRight);
    }

    public static IReadOnlyList<SimilarClipPair> FindSimilarClipPairs(
        IEnumerable<ClipItem> clips,
        double minSimilarity = 0.85,
        int maxPairs = 25)
    {
        var ordered = clips
            .Where(c => c.ContentType == ClipContentType.Text &&
                        !c.IsSensitive &&
                        !string.IsNullOrWhiteSpace(c.TextContent))
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Take(150)
            .ToList();

        var pairs = new List<SimilarClipPair>();
        var matchedOlderIds = new HashSet<long>();

        for (int i = 0; i < ordered.Count && pairs.Count < maxPairs; i++)
        {
            var newer = ordered[i];
            if (matchedOlderIds.Contains(newer.Id))
                continue;

            for (int j = i + 1; j < ordered.Count && pairs.Count < maxPairs; j++)
            {
                var older = ordered[j];
                if (older.PinBoardId.HasValue || older.IsStarred || matchedOlderIds.Contains(older.Id))
                    continue;

                var sim = ComputeSimilarity(newer.TextContent, older.TextContent);
                if (sim >= minSimilarity)
                {
                    pairs.Add(new SimilarClipPair(newer, older, sim));
                    matchedOlderIds.Add(older.Id);
                }
            }
        }

        return pairs;
    }

    private static Dictionary<int, int> BuildBigramCounts(string s)
    {
        var counts = new Dictionary<int, int>(s.Length);
        for (int i = 0; i < s.Length - 1; i++)
        {
            int key = (s[i] << 16) | s[i + 1];
            counts.TryGetValue(key, out var c);
            counts[key] = c + 1;
        }
        return counts;
    }

    private static IReadOnlyList<DiffLine> ComputeFallbackDiff(
        string[] leftLines,
        string[] rightLines,
        bool ignoreWhitespace,
        bool ignoreCase)
    {
        var result = new List<DiffLine>();
        var max = Math.Max(leftLines.Length, rightLines.Length);
        for (int i = 0; i < max; i++)
        {
            var hasL = i < leftLines.Length;
            var hasR = i < rightLines.Length;
            if (hasL && hasR && AreEquivalent(leftLines[i], rightLines[i], ignoreWhitespace, ignoreCase))
            {
                result.Add(new DiffLine(DiffLineKind.Unchanged, leftLines[i]));
            }
            else
            {
                if (hasL) result.Add(new DiffLine(DiffLineKind.Removed, leftLines[i]));
                if (hasR) result.Add(new DiffLine(DiffLineKind.Added, rightLines[i]));
            }
        }
        return result;
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }

    private static string NormalizeWhitespace(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
