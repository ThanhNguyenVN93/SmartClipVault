using System.Text.RegularExpressions;

namespace SmartClipVault.Services;

public static partial class SecretDetector
{
    private const RegexOptions SafeOptions = RegexOptions.NonBacktracking;
    private const RegexOptions SafeIgnoreCaseOptions = RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static volatile string[] _customRedactTerms = [];

    public static void ConfigureCustomTerms(IEnumerable<string>? terms)
    {
        if (terms is null)
        {
            _customRedactTerms = [];
            return;
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in terms)
        {
            var trimmed = t?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                list.Add(trimmed);
        }
        _customRedactTerms = list.ToArray();
    }

    [GeneratedRegex(@"\bsk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9\-_]{20,}", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{20,})", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GithubTokenRegex();

    [GeneratedRegex(@"\bAIza[A-Za-z0-9\-_]{35}", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_]+\.eyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"\b(server|data\s*source|initial\s*catalog|user\s*id|password|pwd)\s*=\s*[^;\s][^;]{2,}", SafeIgnoreCaseOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ConnectionStringRegex();

    [GeneratedRegex(@"[""']?\b(password|passwd|pwd|secret|token|api[-_]?key)\b[""']?\s*[=:]\s*(?:""[^""\r\n]{4,}""|'[^'\r\n]{4,}'|\S{4,})", SafeIgnoreCaseOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 _-]{0,40}PRIVATE KEY(?: BLOCK)?-----", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b", SafeOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"[""']?\bAuthorization\b[""']?\s*:\s*[""']?Bearer\s+[^\s""']{4,}", SafeIgnoreCaseOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BearerAuthRegex();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^\s/:@#?]*:[^\s/@#?]+@[^\s/@#?]+", SafeIgnoreCaseOptions, matchTimeoutMilliseconds: 1000)]
    private static partial Regex UrlCredentialsRegex();

    public static bool IsSensitive(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        try
        {
            if (OpenAiKeyRegex().IsMatch(text)
                || GithubTokenRegex().IsMatch(text)
                || GoogleApiKeyRegex().IsMatch(text)
                || JwtRegex().IsMatch(text)
                || ConnectionStringRegex().IsMatch(text)
                || KeyValueSecretRegex().IsMatch(text)
                || PemPrivateKeyRegex().IsMatch(text)
                || AwsAccessKeyRegex().IsMatch(text)
                || BearerAuthRegex().IsMatch(text)
                || UrlCredentialsRegex().IsMatch(text))
            {
                return true;
            }

            var customTerms = _customRedactTerms;
            foreach (var term in customTerms)
            {
                if (!string.IsNullOrWhiteSpace(term) &&
                    text.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    public static string Mask(string? text) => "***";

    public static string Redact(string? text) => Redact(text, out _);

    public static string Redact(string? text, out int redactedCount)
    {
        redactedCount = 0;
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;

        var count = 0;
        var current = text;

        try
        {
            current = ReplaceAndCount(PemPrivateKeyRegex(), current, "[REDACTED_PRIVATE_KEY]", ref count);
            current = ReplaceAndCount(OpenAiKeyRegex(), current, "[REDACTED_API_KEY]", ref count);
            current = ReplaceAndCount(GithubTokenRegex(), current, "[REDACTED_TOKEN]", ref count);
            current = ReplaceAndCount(GoogleApiKeyRegex(), current, "[REDACTED_API_KEY]", ref count);
            current = ReplaceAndCount(AwsAccessKeyRegex(), current, "[REDACTED_AWS_KEY]", ref count);
            current = ReplaceAndCount(JwtRegex(), current, "[REDACTED_JWT]", ref count);
            current = ReplaceAndCount(BearerAuthRegex(), current, "Authorization: Bearer [REDACTED_TOKEN]", ref count);
            current = ReplaceAndCount(UrlCredentialsRegex(), current, "[REDACTED_URL_CREDENTIALS]", ref count);
            current = ReplaceAndCount(ConnectionStringRegex(), current, "$1=[REDACTED]", ref count);
            current = ReplaceAndCount(KeyValueSecretRegex(), current, "$1=[REDACTED]", ref count);

            var customTerms = _customRedactTerms;
            foreach (var term in customTerms)
            {
                if (string.IsNullOrWhiteSpace(term))
                    continue;
                var rx = new Regex(Regex.Escape(term), SafeIgnoreCaseOptions, TimeSpan.FromMilliseconds(250));
                current = ReplaceAndCount(rx, current, "[REDACTED_CUSTOM]", ref count);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            redactedCount = count + 1;
            return "[REDACTED_SENSITIVE_TEXT]";
        }

        redactedCount = count;
        return current;
    }

    [GeneratedRegex(@"\[REDACTED(?:_[A-Z0-9]+)*\]", SafeOptions, matchTimeoutMilliseconds: 500)]
    private static partial Regex RedactedTokenRegex();

    private static string ReplaceAndCount(Regex regex, string input, string replacement, ref int count)
    {
        var protectedRanges = new List<(int Start, int End)>();
        foreach (Match rm in RedactedTokenRegex().Matches(input))
            protectedRanges.Add((rm.Index, rm.Index + rm.Length));

        var localCount = 0;
        var output = regex.Replace(input, match =>
        {
            if (match.Value.Contains("[REDACTED", StringComparison.Ordinal))
                return match.Value;

            var mStart = match.Index;
            var mEnd = mStart + match.Length;
            foreach (var (rStart, rEnd) in protectedRanges)
            {
                if (mStart < rEnd && mEnd > rStart)
                    return match.Value;
            }

            localCount++;
            return replacement.Contains("$1", StringComparison.Ordinal)
                ? match.Result(replacement)
                : replacement;
        });
        count += localCount;
        return output;
    }
}
