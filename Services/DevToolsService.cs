using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmartClipVault.Services;

public static partial class DevToolsService
{
    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content",
        "utm_id", "fbclid", "gclid", "gbraid", "wbraid", "msclkid",
        "mc_cid", "mc_eid", "igshid", "ref_src", "_hsenc", "_hsmi", "yclid"
    };

    [GeneratedRegex(@"^#(?:([0-9A-Fa-f]{3})|([0-9A-Fa-f]{6})|([0-9A-Fa-f]{8}))$", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RgbColorRegex();

    public static bool TryParseUnixTimestamp(string? text, out DateTimeOffset localTime, out string iso8601Utc)
    {
        localTime = default;
        iso8601Utc = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.Length is not (10 or 13) || !long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
            return false;

        try
        {
            var utc = trimmed.Length == 13
                ? DateTimeOffset.FromUnixTimeMilliseconds(val)
                : DateTimeOffset.FromUnixTimeSeconds(val);

            // Sanity range: 1990-01-01 to 2100-01-01
            if (utc.Year < 1990 || utc.Year > 2100)
                return false;

            localTime = utc.ToLocalTime();
            iso8601Utc = utc.ToString("O", CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDecodeJwt(string? text, out string formattedOutput, out string expirySummary)
    {
        formattedOutput = string.Empty;
        expirySummary = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..].Trim();

        var parts = trimmed.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
            return false;

        try
        {
            var headerJson = DecodeBase64Url(parts[0]);
            var payloadJson = DecodeBase64Url(parts[1]);

            using var hDoc = JsonDocument.Parse(headerJson);
            using var pDoc = JsonDocument.Parse(payloadJson);

            if (pDoc.RootElement.TryGetProperty("exp", out var expProp) &&
                expProp.TryGetInt64(out var expSeconds))
            {
                var expTime = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
                expirySummary = expTime < DateTimeOffset.UtcNow
                    ? $"Expired ({expTime.ToLocalTime():yyyy-MM-dd HH:mm}; sig unverified)"
                    : $"Unexpired until {expTime.ToLocalTime():yyyy-MM-dd HH:mm} (sig unverified)";
            }

            var opts = new JsonSerializerOptions { WriteIndented = true };
            var prettyHeader = JsonSerializer.Serialize(hDoc.RootElement, opts);
            var prettyPayload = JsonSerializer.Serialize(pDoc.RootElement, opts);

            formattedOutput = string.IsNullOrEmpty(expirySummary)
                ? $"// Header\n{prettyHeader}\n\n// Payload\n{prettyPayload}"
                : $"// {expirySummary}\n// Header\n{prettyHeader}\n\n// Payload\n{prettyPayload}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryCleanTrackingUrl(string? text, out string cleanedUrl)
    {
        cleanedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        if (string.IsNullOrEmpty(uri.Query))
            return false;

        var rawParams = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        bool removedAny = false;

        foreach (var param in rawParams)
        {
            var eqIdx = param.IndexOf('=');
            var key = eqIdx >= 0 ? Uri.UnescapeDataString(param[..eqIdx]) : Uri.UnescapeDataString(param);
            if (TrackingParams.Contains(key))
            {
                removedAny = true;
                continue;
            }
            kept.Add(param);
        }

        if (!removedAny)
            return false;

        var builder = new UriBuilder(uri)
        {
            Query = kept.Count > 0 ? string.Join("&", kept) : string.Empty
        };
        cleanedUrl = builder.Uri.AbsoluteUri;
        return true;
    }

    public static bool IsLocalWindowsPath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim().Trim('"');
        if (trimmed.Length < 3 || trimmed.IndexOfAny(['\r', '\n']) >= 0)
            return false;

        char driveLetter = trimmed[0];
        bool isAsciiLetter = (driveLetter >= 'A' && driveLetter <= 'Z') || (driveLetter >= 'a' && driveLetter <= 'z');
        if (!isAsciiLetter || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/'))
            return false;

        try
        {
            var driveType = new DriveInfo(trimmed[..2]).DriveType;
            if (driveType is not (DriveType.Fixed or DriveType.Removable))
                return false;

            return File.Exists(trimmed) || Directory.Exists(trimmed);
        }
        catch
        {
            return false;
        }
    }

    public static string ToWslPath(string windowsPath)
    {
        var trimmed = windowsPath.Trim().Trim('"');
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            var drive = char.ToLowerInvariant(trimmed[0]);
            var rest = trimmed[2..].Replace('\\', '/');
            return $"/mnt/{drive}{rest}";
        }
        return trimmed.Replace('\\', '/');
    }

    public static bool TryConvertColor(string? text, out string hex, out string rgb, out string hsl)
    {
        hex = rgb = hsl = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        byte r, g, b;

        var hexMatch = HexColorRegex().Match(trimmed);
        if (hexMatch.Success)
        {
            var raw = trimmed[1..];
            if (raw.Length == 3)
            {
                r = Convert.ToByte(new string(raw[0], 2), 16);
                g = Convert.ToByte(new string(raw[1], 2), 16);
                b = Convert.ToByte(new string(raw[2], 2), 16);
            }
            else if (raw.Length == 6)
            {
                r = Convert.ToByte(raw[0..2], 16);
                g = Convert.ToByte(raw[2..4], 16);
                b = Convert.ToByte(raw[4..6], 16);
            }
            else
            {
                r = Convert.ToByte(raw[2..4], 16);
                g = Convert.ToByte(raw[4..6], 16);
                b = Convert.ToByte(raw[6..8], 16);
            }
        }
        else
        {
            var rgbMatch = RgbColorRegex().Match(trimmed);
            if (!rgbMatch.Success)
                return false;

            if (!byte.TryParse(rgbMatch.Groups[1].Value, out r) ||
                !byte.TryParse(rgbMatch.Groups[2].Value, out g) ||
                !byte.TryParse(rgbMatch.Groups[3].Value, out b))
            {
                return false;
            }
        }

        hex = $"#{r:X2}{g:X2}{b:X2}";
        rgb = $"rgb({r}, {g}, {b})";
        var (h, s, l) = RgbToHsl(r, g, b);
        hsl = $"hsl({h}, {s}%, {l}%)";
        return true;
    }

    public static string ComputeSha256(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexStringLower(bytes);
    }

    public static string ComputeMd5(string text)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexStringLower(bytes);
    }

    public static bool TryInspectCidr(string? text, out string summary)
    {
        summary = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx <= 0)
            return false;

        var ipPart = trimmed[..slashIdx];
        var prefixPart = trimmed[(slashIdx + 1)..];
        if (!IPAddress.TryParse(ipPart, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            !int.TryParse(prefixPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefix) ||
            prefix < 0 || prefix > 32)
        {
            return false;
        }

        var addrBytes = ip.GetAddressBytes();
        uint ipInt = ((uint)addrBytes[0] << 24) | ((uint)addrBytes[1] << 16) | ((uint)addrBytes[2] << 8) | addrBytes[3];
        uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        uint network = ipInt & mask;
        uint broadcast = network | ~mask;

        ulong totalAddresses = 1UL << (32 - prefix);
        ulong usableHosts = prefix >= 31 ? totalAddresses : totalAddresses - 2;
        uint firstUsable = prefix >= 31 ? network : network + 1;
        uint lastUsable = prefix >= 31 ? broadcast : broadcast - 1;

        summary = $"Network: {UintToIp(network)}/{prefix}\nRange: {UintToIp(firstUsable)} – {UintToIp(lastUsable)}\nBroadcast: {UintToIp(broadcast)} ({usableHosts:N0} usable)";
        return true;
    }

    private static string UintToIp(uint ip)
        => $"{(ip >> 24) & 0xFF}.{(ip >> 16) & 0xFF}.{(ip >> 8) & 0xFF}.{ip & 0xFF}";

    public static bool TryExplainCron(string? text, out string explanation)
    {
        explanation = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
            return false;

        var min = parts[0];
        var hour = parts[1];
        var dom = parts[2];
        var mon = parts[3];
        var dow = parts[4];

        if (!IsValidCronField(min, 0, 59) ||
            !IsValidCronField(hour, 0, 23) ||
            !IsValidCronField(dom, 1, 31) ||
            !IsValidCronField(mon, 1, 12) ||
            !IsValidCronField(dow, 0, 7))
        {
            return false;
        }

        var sb = new StringBuilder();
        if (min == "*" && hour == "*")
            sb.Append("Every minute");
        else if (min.StartsWith("*/", StringComparison.Ordinal) && hour == "*")
            sb.Append($"Every {min[2..]} minute(s)");
        else if (int.TryParse(min, out var m) && hour.StartsWith("*/", StringComparison.Ordinal))
            sb.Append($"At :{m:D2} past every {hour[2..]} hour(s)");
        else if (int.TryParse(min, out var m2) && int.TryParse(hour, out var h2))
            sb.Append($"At {h2:D2}:{m2:D2}");
        else
            sb.Append($"Min [{min}], Hour [{hour}]");

        if (dom != "*")
            sb.Append($", Day {dom}");
        if (mon != "*")
            sb.Append($", Month {mon}");
        if (dow != "*")
            sb.Append($", Weekday {dow}");

        explanation = sb.ToString();
        return true;
    }

    private static bool IsValidCronField(string field, int min, int max)
    {
        if (field == "*")
            return true;

        foreach (var segment in field.Split(','))
        {
            if (string.IsNullOrEmpty(segment))
                return false;

            var slashParts = segment.Split('/');
            if (slashParts.Length > 2)
                return false;

            if (slashParts.Length == 2 && (!int.TryParse(slashParts[1], out var step) || step <= 0))
                return false;

            var rangePart = slashParts[0];
            if (rangePart == "*")
                continue;

            var dashParts = rangePart.Split('-');
            if (dashParts.Length > 2)
                return false;

            foreach (var numStr in dashParts)
            {
                if (!int.TryParse(numStr, out var num) || num < min || num > max)
                    return false;
            }
        }
        return true;
    }

    public static bool IsCurlCommand(string? text)
        => !string.IsNullOrWhiteSpace(text) &&
           text.TrimStart().StartsWith("curl ", StringComparison.OrdinalIgnoreCase);

    public static bool TryConvertCurlToFetch(string? text, out string jsFetch)
    {
        jsFetch = string.Empty;
        if (!TryParseCurl(text, out var method, out var url, out var headers, out var body))
            return false;

        var sb = new StringBuilder();
        sb.AppendLine($"fetch({JsonSerializer.Serialize(url)}, {{");
        sb.AppendLine($"  method: {JsonSerializer.Serialize(method)},");
        if (headers.Count > 0)
        {
            sb.AppendLine("  headers: {");
            for (int i = 0; i < headers.Count; i++)
            {
                var comma = i < headers.Count - 1 ? "," : "";
                sb.AppendLine($"    {JsonSerializer.Serialize(headers[i].Key)}: {JsonSerializer.Serialize(headers[i].Value)}{comma}");
            }
            sb.AppendLine(body is null ? "  }" : "  },");
        }
        if (body is not null)
            sb.AppendLine($"  body: {JsonSerializer.Serialize(body)}");
        sb.Append("});");
        jsFetch = sb.ToString();
        return true;
    }

    public static bool TryConvertCurlToCSharp(string? text, out string csharpCode)
    {
        csharpCode = string.Empty;
        if (!TryParseCurl(text, out var method, out var url, out var headers, out var body))
            return false;

        var sb = new StringBuilder();
        sb.AppendLine("using var client = new HttpClient();");
        sb.AppendLine($"using var req = new HttpRequestMessage(new HttpMethod({JsonSerializer.Serialize(method)}), {JsonSerializer.Serialize(url)});");
        foreach (var (k, v) in headers)
        {
            if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            sb.AppendLine($"req.Headers.TryAddWithoutValidation({JsonSerializer.Serialize(k)}, {JsonSerializer.Serialize(v)});");
        }
        if (body is not null)
        {
            var ct = headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value ?? "application/json";
            sb.AppendLine($"req.Content = new StringContent({JsonSerializer.Serialize(body)}, Encoding.UTF8, {JsonSerializer.Serialize(ct)});");
        }
        sb.Append("using var res = await client.SendAsync(req);");
        csharpCode = sb.ToString();
        return true;
    }

    private static bool TryParseCurl(
        string? text,
        out string method,
        out string url,
        out List<(string Key, string Value)> headers,
        out string? body)
    {
        method = "GET";
        url = string.Empty;
        headers = [];
        body = null;

        if (!IsCurlCommand(text))
            return false;

        var tokens = TokenizeShellArgs(text!.Replace("\\\r\n", " ", StringComparison.Ordinal).Replace("\\\n", " ", StringComparison.Ordinal));
        if (tokens.Count < 2)
            return false;

        bool explicitMethod = false;
        for (int i = 1; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if ((tok == "-X" || tok == "--request") && i + 1 < tokens.Count)
            {
                method = tokens[++i].ToUpperInvariant();
                explicitMethod = true;
            }
            else if ((tok == "-H" || tok == "--header") && i + 1 < tokens.Count)
            {
                var h = tokens[++i];
                var colon = h.IndexOf(':');
                if (colon > 0)
                    headers.Add((h[..colon].Trim(), h[(colon + 1)..].Trim()));
            }
            else if ((tok == "-d" || tok == "--data" || tok == "--data-raw" || tok == "--data-binary") && i + 1 < tokens.Count)
            {
                body = tokens[++i];
                if (!explicitMethod)
                    method = "POST";
            }
            else if (!tok.StartsWith('-') && string.IsNullOrEmpty(url) &&
                     (tok.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      tok.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                url = tok;
            }
        }

        return !string.IsNullOrEmpty(url);
    }

    private static List<string> TokenizeShellArgs(string input)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"' && i + 1 < input.Length)
                {
                    current.Append(input[++i]);
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '\'' || c == '"')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            args.Add(current.ToString());

        return args;
    }

    private static (int H, int S, int L) RgbToHsl(byte rByte, byte gByte, byte bByte)
    {
        double r = rByte / 255.0, g = gByte / 255.0, b = bByte / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) / 2.0;

        if (Math.Abs(max - min) < 1e-6)
        {
            h = s = 0;
        }
        else
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - r) < 1e-6)
                h = (g - b) / d + (g < b ? 6 : 0);
            else if (Math.Abs(max - g) < 1e-6)
                h = (b - r) / d + 2;
            else
                h = (r - g) / d + 4;
            h /= 6.0;
        }

        return ((int)Math.Round(h * 360), (int)Math.Round(s * 100), (int)Math.Round(l * 100));
    }

    private static string DecodeBase64Url(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }
}
