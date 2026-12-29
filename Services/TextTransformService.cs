using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SmartClipVault.Services;

public static partial class TextTransformService
{
    [GeneratedRegex(@"[^a-zA-Z0-9]+|(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordSplitterRegex();

    public static string ToUpperCase(string text) => text.ToUpperInvariant();

    public static string ToLowerCase(string text) => text.ToLowerInvariant();

    public static string ToCamelCase(string text)
    {
        var words = SplitWords(text);
        if (words.Count == 0)
            return text;

        var sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (string.IsNullOrEmpty(word))
                continue;
            if (i == 0)
                sb.Append(word.ToLowerInvariant());
            else
                sb.Append(char.ToUpperInvariant(word[0])).Append(word[1..].ToLowerInvariant());
        }
        return sb.ToString();
    }

    public static string ToSnakeCase(string text)
    {
        var words = SplitWords(text);
        return string.Join("_", words.Select(w => w.ToLowerInvariant()));
    }

    public static string JsonPretty(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return text;
        }
    }

    public static string JsonMinify(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    public static string Base64Encode(string text)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string Base64Decode(string text)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(text.Trim()));
        }
        catch (FormatException)
        {
            return text;
        }
    }

    public static string UrlEncode(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;
        try
        {
            return Uri.EscapeDataString(text);
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    public static string UrlDecode(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text);
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    public static string TrimAndRemoveDuplicateLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = text.Split(["\r\n", "\r", "\n"], StringSplitOptions.None);
        var result = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        while (result.Count > 0 && string.IsNullOrWhiteSpace(result[^1]))
            result.RemoveAt(result.Count - 1);

        return string.Join(Environment.NewLine, result);
    }

    private static List<string> SplitWords(string text)
        => WordSplitterRegex().Split(text).Where(p => !string.IsNullOrEmpty(p)).ToList();

    public static string TsvToMarkdownTable(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        var lines = text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return text;

        var rows = lines.Select(l => l.Split('\t').Select(c => c.Trim().Replace("|", "\\|", StringComparison.Ordinal)).ToArray()).ToList();
        var colCount = rows.Max(r => r.Length);
        if (colCount <= 1)
            return text;

        var sb = new StringBuilder();
        for (int r = 0; r < rows.Count; r++)
        {
            var cells = new string[colCount];
            for (int c = 0; c < colCount; c++)
                cells[c] = c < rows[r].Length ? rows[r][c] : string.Empty;

            sb.Append("| ").Append(string.Join(" | ", cells)).AppendLine(" |");
            if (r == 0)
            {
                sb.Append("| ").Append(string.Join(" | ", Enumerable.Repeat("---", colCount))).AppendLine(" |");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static string LinesToJsonArray(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "[]";

        var items = text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToArray();

        return JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string LinesToSqlIn(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "IN ()";

        var items = text.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Select(l => $"'{l.Replace("'", "''", StringComparison.Ordinal)}'");

        return $"IN ({string.Join(", ", items)})";
    }

    public static string XmlPretty(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var sr = new System.IO.StringReader(text);
            using var reader = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(reader);
            return doc.ToString(SaveOptions.None);
        }
        catch
        {
            return text;
        }
    }

    public static string ExtractJsonKeys(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var keys = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            CollectJsonKeys(doc.RootElement, string.Empty, keys, seen);
            return keys.Count == 0 ? text : string.Join(Environment.NewLine, keys);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static void CollectJsonKeys(JsonElement el, string prefix, List<string> keys, HashSet<string> seen)
    {
        if (keys.Count >= 200)
            return;

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                if (seen.Add(path))
                    keys.Add(path);
                CollectJsonKeys(prop.Value, path, keys, seen);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
        {
            CollectJsonKeys(el[0], prefix, keys, seen);
        }
    }
}
