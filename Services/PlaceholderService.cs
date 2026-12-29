using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmartClipVault.Services;

public enum PromptVariableKind
{
    Text,
    Multiline,
    Select
}

public sealed record PromptVariable(
    string Key,
    string Label,
    PromptVariableKind Kind,
    string DefaultValue,
    IReadOnlyList<string> Options,
    bool IsRequired = false);

public static class PlaceholderService
{
    private const int MaxIncludeExpansions = 50;
    private const int MaxExpandedChars = 1_000_000;

    private static readonly Regex TokenRegex = new(
        @"\{\{(?<inner>[^{}]+?)\}\}",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex IfBlockRegex = new(
        @"\{\{#if\s+(?<cond>[^{}]+?)\}\}(?<body>.*?)\{\{/if\}\}",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static volatile string _lastOutput = string.Empty;

    public static string LastOutput => _lastOutput;

    public static void SetLastOutput(string? output)
        => _lastOutput = output ?? string.Empty;

    public static bool HasPlaceholders(string? text)
        => !string.IsNullOrEmpty(text) && TokenRegex.IsMatch(text);

    public static bool RequiresClip(string? text, Func<string, string?>? includeResolver = null)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var resolved = includeResolver is null
            ? text
            : ResolveIncludes(text, includeResolver, new HashSet<string>(StringComparer.OrdinalIgnoreCase), depth: 0);

        foreach (Match match in TokenRegex.Matches(resolved))
        {
            var inner = match.Groups["inner"].Value.Trim();
            if (IsClipToken(inner))
                return true;

            if (inner.StartsWith("#if ", StringComparison.OrdinalIgnoreCase))
            {
                var cond = inner[4..].Trim();
                if (cond.Equals("clip", StringComparison.OrdinalIgnoreCase) ||
                    cond.Equals("clipboard", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static IReadOnlyList<PromptVariable> ParseVariables(
        string? text,
        Func<string, string?>? includeResolver = null)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<PromptVariable>();

        var resolvedText = includeResolver is null
            ? text
            : ResolveIncludes(text, includeResolver, new HashSet<string>(StringComparer.OrdinalIgnoreCase), depth: 0);

        var ordered = new List<PromptVariable>();
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in TokenRegex.Matches(resolvedText))
        {
            var parsed = TryParseVariable(match.Groups["inner"].Value);
            if (parsed is null)
                continue;

            if (byKey.TryGetValue(parsed.Key, out var existingIdx))
            {
                var existing = ordered[existingIdx];
                var mergedDefault = string.IsNullOrEmpty(existing.DefaultValue) && !string.IsNullOrEmpty(parsed.DefaultValue)
                    ? parsed.DefaultValue
                    : existing.DefaultValue;
                var mergedRequired = existing.IsRequired || parsed.IsRequired;
                if (mergedDefault != existing.DefaultValue || mergedRequired != existing.IsRequired)
                {
                    ordered[existingIdx] = existing with
                    {
                        DefaultValue = mergedDefault,
                        IsRequired = mergedRequired
                    };
                }
                continue;
            }

            byKey[parsed.Key] = ordered.Count;
            ordered.Add(parsed);
        }

        return ordered;
    }

    public static bool HasInteractiveVariables(string? text, Func<string, string?>? includeResolver = null)
        => ParseVariables(text, includeResolver).Count > 0;

    public static IReadOnlyList<string> ValidateTemplate(
        string? text,
        Func<string, string?>? includeResolver = null,
        Func<string, string?>? boardResolver = null)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(text))
            return warnings;

        int ifOpenCount = 0;
        int ifCloseCount = 0;

        foreach (Match match in TokenRegex.Matches(text))
        {
            var inner = match.Groups["inner"].Value.Trim();
            if (inner.StartsWith("#if ", StringComparison.OrdinalIgnoreCase))
            {
                ifOpenCount++;
                continue;
            }
            if (inner.Equals("/if", StringComparison.OrdinalIgnoreCase))
            {
                ifCloseCount++;
                if (ifCloseCount > ifOpenCount)
                    warnings.Add("Unexpected {{/if}} without matching {{#if ...}}.");
                continue;
            }

            if (includeResolver is not null && inner.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
            {
                var name = inner["include:".Length..].Trim();
                if (string.IsNullOrEmpty(name) || includeResolver(name) is null)
                    warnings.Add($"Included prompt not found: '{name}'.");
            }

            if (boardResolver is not null && inner.StartsWith("board:", StringComparison.OrdinalIgnoreCase))
            {
                var board = inner["board:".Length..].Trim();
                if (string.IsNullOrEmpty(board) || string.IsNullOrEmpty(boardResolver(board)))
                    warnings.Add($"Board not found or has no text clips: '{board}'.");
            }
        }

        if (ifOpenCount > ifCloseCount)
            warnings.Add($"Unclosed {{#if ...}} block ({ifOpenCount - ifCloseCount} missing {{/if}}).");

        return warnings;
    }

    public static string Expand(
        string? text,
        string? currentClipboard = null,
        IReadOnlyDictionary<string, string>? variableValues = null,
        Func<string, string?>? includeResolver = null,
        Func<string, string?>? boardResolver = null,
        Func<int, string?>? indexedClipResolver = null,
        Func<string?>? starredResolver = null)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (!text.Contains("{{", StringComparison.Ordinal))
            return text;

        var withIncludes = includeResolver is null
            ? text
            : ResolveIncludes(text, includeResolver, new HashSet<string>(StringComparer.OrdinalIgnoreCase), depth: 0);

        var defaultsByKey = ParseVariables(withIncludes)
            .ToDictionary(v => v.Key, v => v.DefaultValue, StringComparer.OrdinalIgnoreCase);

        var processed = EvaluateConditionals(withIncludes, currentClipboard, variableValues, defaultsByKey);

        var now = DateTime.Now;
        var guid = Guid.NewGuid().ToString();

        return TokenRegex.Replace(processed, match =>
        {
            var inner = match.Groups["inner"].Value.Trim();

            if (inner.Equals("date", StringComparison.OrdinalIgnoreCase))
                return now.ToString("yyyy-MM-dd");
            if (inner.Equals("time", StringComparison.OrdinalIgnoreCase))
                return now.ToString("HH:mm");
            if (inner.Equals("datetime", StringComparison.OrdinalIgnoreCase))
                return now.ToString("yyyy-MM-dd HH:mm");
            if (inner.Equals("uuid", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("guid", StringComparison.OrdinalIgnoreCase))
                return guid;
            if (inner.Equals("last_output", StringComparison.OrdinalIgnoreCase))
                return _lastOutput;

            if (boardResolver is not null && inner.StartsWith("board:", StringComparison.OrdinalIgnoreCase))
            {
                var boardName = inner["board:".Length..].Trim();
                if (!string.IsNullOrEmpty(boardName))
                    return boardResolver(boardName) ?? string.Empty;
            }

            if (TryEvaluateClipToken(inner, currentClipboard, indexedClipResolver, starredResolver, out var clipResult))
                return clipResult;

            var variable = TryParseVariable(inner);
            if (variable is not null)
            {
                if (variableValues is not null &&
                    (variableValues.TryGetValue(variable.Key, out var val) ||
                     variableValues.TryGetValue(variable.Label, out val)))
                {
                    return val ?? string.Empty;
                }
                return defaultsByKey.TryGetValue(variable.Key, out var resolvedDefault)
                    ? resolvedDefault
                    : variable.DefaultValue;
            }

            return match.Value;
        });
    }

    private static string ResolveIncludes(
        string text,
        Func<string, string?> includeResolver,
        HashSet<string> visited,
        int depth)
    {
        int remainingBudget = MaxIncludeExpansions;
        return ResolveIncludesCore(text, includeResolver, visited, depth, ref remainingBudget);
    }

    private static string ResolveIncludesCore(
        string text,
        Func<string, string?> includeResolver,
        HashSet<string> visited,
        int depth,
        ref int remainingBudget)
    {
        if (depth >= 5 || remainingBudget <= 0 || text.Length >= MaxExpandedChars || !text.Contains("{{", StringComparison.Ordinal))
            return text;

        var budget = remainingBudget;
        var result = TokenRegex.Replace(text, match =>
        {
            if (budget <= 0)
                return string.Empty;

            var inner = match.Groups["inner"].Value.Trim();
            if (!inner.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
                return match.Value;

            var targetName = inner["include:".Length..].Trim();
            if (string.IsNullOrEmpty(targetName) || !visited.Add(targetName))
                return string.Empty;

            budget--;
            try
            {
                var included = includeResolver(targetName);
                if (string.IsNullOrEmpty(included))
                    return string.Empty;

                return ResolveIncludesCore(included, includeResolver, visited, depth + 1, ref budget);
            }
            finally
            {
                visited.Remove(targetName);
            }
        });
        remainingBudget = budget;
        return result.Length > MaxExpandedChars ? result[..MaxExpandedChars] : result;
    }

    private static string EvaluateConditionals(
        string text,
        string? currentClipboard,
        IReadOnlyDictionary<string, string>? variableValues,
        Dictionary<string, string> defaultsByKey)
    {
        // Evaluate innermost {{#if ...}}...{{/if}} blocks iteratively (up to 5 passes for simple nesting).
        var current = text;
        for (var pass = 0; pass < 5; pass++)
        {
            try
            {
                var next = IfBlockRegex.Replace(current, match =>
                {
                    var cond = match.Groups["cond"].Value.Trim();
                    var body = match.Groups["body"].Value;
                    var isTruthy = IsConditionTruthy(cond, currentClipboard, variableValues, defaultsByKey);
                    return isTruthy ? body : string.Empty;
                });

                if (string.Equals(next, current, StringComparison.Ordinal))
                    break;
                current = next;
            }
            catch (RegexMatchTimeoutException)
            {
                break;
            }
        }
        return current;
    }

    private static bool IsConditionTruthy(
        string cond,
        string? currentClipboard,
        IReadOnlyDictionary<string, string>? variableValues,
        Dictionary<string, string> defaultsByKey)
    {
        if (cond.Equals("clip", StringComparison.OrdinalIgnoreCase) ||
            cond.Equals("clipboard", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(currentClipboard);
        }

        if (variableValues is not null)
        {
            if (variableValues.TryGetValue(cond, out var direct))
                return !string.IsNullOrWhiteSpace(direct);

            foreach (var prefix in new[] { "input:", "multiline:", "select:" })
            {
                if (variableValues.TryGetValue(prefix + cond, out var prefixed))
                    return !string.IsNullOrWhiteSpace(prefixed);
            }
        }

        foreach (var prefix in new[] { "input:", "multiline:", "select:" })
        {
            if (defaultsByKey.TryGetValue(prefix + cond, out var def))
                return !string.IsNullOrWhiteSpace(def);
        }

        return false;
    }

    private static bool IsClipToken(string inner)
    {
        var pipeIdx = inner.IndexOf('|');
        var baseName = (pipeIdx >= 0 ? inner[..pipeIdx] : inner).Trim();
        return baseName.Equals("clip", StringComparison.OrdinalIgnoreCase) ||
               baseName.Equals("clipboard", StringComparison.OrdinalIgnoreCase) ||
               baseName.Equals("starred", StringComparison.OrdinalIgnoreCase) ||
               baseName.StartsWith("clip:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryEvaluateClipToken(
        string inner,
        string? currentClipboard,
        Func<int, string?>? indexedClipResolver,
        Func<string?>? starredResolver,
        out string result)
    {
        var pipeIdx = inner.IndexOf('|');
        var baseName = (pipeIdx >= 0 ? inner[..pipeIdx] : inner).Trim();
        string? rawValue = null;

        if (baseName.Equals("clip", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("clipboard", StringComparison.OrdinalIgnoreCase))
        {
            rawValue = currentClipboard ?? string.Empty;
        }
        else if (baseName.Equals("starred", StringComparison.OrdinalIgnoreCase))
        {
            rawValue = starredResolver?.Invoke() ?? string.Empty;
        }
        else if (baseName.StartsWith("clip:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(baseName["clip:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var clipIdx) &&
                 clipIdx >= 1)
        {
            rawValue = clipIdx == 1 && indexedClipResolver is null
                ? (currentClipboard ?? string.Empty)
                : (indexedClipResolver?.Invoke(clipIdx) ?? string.Empty);
        }
        else
        {
            result = string.Empty;
            return false;
        }

        var value = rawValue ?? string.Empty;
        if (pipeIdx >= 0)
        {
            var filters = inner[(pipeIdx + 1)..]
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var filter in filters)
                value = ApplyFilter(value, filter);
        }

        result = value;
        return true;
    }

    private static string ApplyFilter(string value, string filter)
    {
        if (filter.Equals("trim", StringComparison.OrdinalIgnoreCase))
            return value.Trim();

        if (filter.Equals("upper", StringComparison.OrdinalIgnoreCase))
            return value.ToUpperInvariant();

        if (filter.Equals("lower", StringComparison.OrdinalIgnoreCase))
            return value.ToLowerInvariant();

        if (filter.Equals("redact", StringComparison.OrdinalIgnoreCase))
            return SecretDetector.Redact(value);

        if (filter.Equals("singleline", StringComparison.OrdinalIgnoreCase))
            return Regex.Replace(value.Trim(), @"\s+", " ");

        if (filter.Equals("quote", StringComparison.OrdinalIgnoreCase))
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return string.Join(Environment.NewLine, lines.Select(l => $"> {l}"));
        }

        if (filter.Equals("line_numbers", StringComparison.OrdinalIgnoreCase))
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return string.Join(Environment.NewLine, lines.Select((l, i) => $"{i + 1}: {l}"));
        }

        if (filter.Equals("codeblock", StringComparison.OrdinalIgnoreCase))
            return $"```{Environment.NewLine}{value}{Environment.NewLine}```";

        if (filter.StartsWith("codeblock:", StringComparison.OrdinalIgnoreCase))
        {
            var lang = filter["codeblock:".Length..].Trim();
            return $"```{lang}{Environment.NewLine}{value}{Environment.NewLine}```";
        }

        if (filter.Equals("json_pretty", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(value);
                return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            }
            catch
            {
                return value;
            }
        }

        if (filter.StartsWith("lines:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(filter["lines:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLines) &&
            maxLines > 0)
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return lines.Length <= maxLines ? value : string.Join(Environment.NewLine, lines.Take(maxLines));
        }

        return value;
    }

    private static PromptVariable? TryParseVariable(string rawInner)
    {
        var inner = rawInner.Trim();
        if (inner.StartsWith("#if ", StringComparison.OrdinalIgnoreCase) ||
            inner.Equals("/if", StringComparison.OrdinalIgnoreCase))
            return null;

        var colonIdx = inner.IndexOf(':');
        if (colonIdx <= 0)
            return null;

        var prefix = inner[..colonIdx].Trim();
        var body = inner[(colonIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(body))
            return null;

        var isRequired = prefix.EndsWith('!');
        if (isRequired)
            prefix = prefix[..^1].Trim();

        if (prefix.Equals("input", StringComparison.OrdinalIgnoreCase))
        {
            var (label, defaultVal) = SplitLabelAndSpec(body, defaultLabel: "Input");
            return new PromptVariable(
                Key: $"input:{label}",
                Label: label,
                Kind: PromptVariableKind.Text,
                DefaultValue: defaultVal,
                Options: Array.Empty<string>(),
                IsRequired: isRequired);
        }

        if (prefix.Equals("multiline", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("textarea", StringComparison.OrdinalIgnoreCase))
        {
            var (label, defaultVal) = SplitLabelAndSpec(body, defaultLabel: "Details");
            return new PromptVariable(
                Key: $"multiline:{label}",
                Label: label,
                Kind: PromptVariableKind.Multiline,
                DefaultValue: defaultVal,
                Options: Array.Empty<string>(),
                IsRequired: isRequired);
        }

        if (prefix.Equals("select", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("choice", StringComparison.OrdinalIgnoreCase))
        {
            string label;
            string optionsSpec;

            var eqIdx = body.IndexOf('=');
            if (eqIdx > 0)
            {
                label = body[..eqIdx].Trim();
                optionsSpec = body[(eqIdx + 1)..].Trim();
            }
            else
            {
                label = "Option";
                optionsSpec = body;
            }

            var options = optionsSpec
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (options.Length == 0)
                return null;

            return new PromptVariable(
                Key: $"select:{label}",
                Label: label,
                Kind: PromptVariableKind.Select,
                DefaultValue: options[0],
                Options: options);
        }

        return null;
    }

    private static (string Label, string Spec) SplitLabelAndSpec(string body, string defaultLabel)
    {
        var eqIdx = body.IndexOf('=');
        if (eqIdx > 0)
        {
            var label = body[..eqIdx].Trim();
            var spec = body[(eqIdx + 1)..].Trim();
            return (string.IsNullOrEmpty(label) ? defaultLabel : label, spec);
        }

        return (body, string.Empty);
    }
}
