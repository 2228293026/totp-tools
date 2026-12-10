using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TotpTools;

public sealed class CookieFormatException(string message) : Exception(message);

/// <summary>
/// Converts browser cookie dumps between the shapes in circulation:
///   netscape — the cookies.txt format curl and yt-dlp read
///   json     — the array of {name, value, domain, ...} extensions export
///   header   — a ready-to-send "Cookie:" header line
/// Both directions are pure string work, so nothing is sent anywhere.
/// </summary>
public static class CookieConverter
{
    public static string Convert(string input, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new CookieFormatException("输入为空。");

        from = (from ?? "auto").ToLowerInvariant();
        to = (to ?? "json").ToLowerInvariant();
        if (from == "auto") from = LooksLikeJson(input) ? "json" : "netscape";

        if (from == to) throw new CookieFormatException("源格式和目标格式相同。");

        return (from, to) switch
        {
            ("netscape", "json") => NetscapeToJson(input),
            ("json", "netscape") => JsonToNetscape(input),
            ("netscape", "header") => NetscapeToHeader(input),
            ("json", "header") => NetscapeToHeader(JsonToNetscape(input)),
            _ => throw new CookieFormatException($"不支持从 {from} 转换到 {to}。"),
        };
    }

    private static bool LooksLikeJson(string input)
    {
        var t = input.TrimStart();
        return t.StartsWith('[') || t.StartsWith('{');
    }

    /// <summary>One row of a cookies.txt file.</summary>
    private readonly record struct NetscapeRow(
        string Domain, bool IncludeSubdomains, string Path, bool Secure,
        long Expiry, string Name, string Value, bool HttpOnly);

    private static IEnumerable<NetscapeRow> ReadNetscape(string input)
    {
        foreach (var line in input.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            // curl marks HttpOnly cookies by prefixing the whole line.
            var httpOnly = false;
            if (trimmed.StartsWith("#HttpOnly_", StringComparison.Ordinal))
            {
                httpOnly = true;
                trimmed = trimmed["#HttpOnly_".Length..];
            }
            else if (trimmed.StartsWith('#'))
            {
                continue;
            }

            // domain, includeSubdomains, path, secure, expiry, name, value
            var parts = trimmed.Split('\t');
            if (parts.Length < 7) continue;

            yield return new NetscapeRow(
                Domain: parts[0],
                IncludeSubdomains: parts[1].Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                Path: parts[2],
                Secure: parts[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                Expiry: long.TryParse(parts[4], out var exp) ? exp : 0,
                Name: parts[5],
                Value: parts[6],
                HttpOnly: httpOnly);
        }
    }

    private static string NetscapeToJson(string input)
    {
        var rows = new List<object>();
        foreach (var row in ReadNetscape(input))
        {
            rows.Add(new
            {
                domain = row.Domain,
                expirationDate = row.Expiry,
                hostOnly = !row.IncludeSubdomains,
                httpOnly = row.HttpOnly,
                name = row.Name,
                path = row.Path,
                sameSite = (string?)null,
                secure = row.Secure,
                session = row.Expiry == 0,
                storeId = (string?)null,
                value = row.Value,
                id = rows.Count + 1,
            });
        }

        if (rows.Count == 0) throw new CookieFormatException("没有解析出任何 Netscape 格式的 Cookie 行。");
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string JsonToNetscape(string input)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(input);
        }
        catch (JsonException ex)
        {
            throw new CookieFormatException("JSON 解析失败：" + ex.Message);
        }

        var array = node as JsonArray
            ?? node?["cookies"] as JsonArray
            ?? throw new CookieFormatException("JSON 里没有 Cookie 数组。");

        var sb = new StringBuilder();
        sb.AppendLine("# Netscape HTTP Cookie File");
        sb.AppendLine("# Converted locally by TotpTools");

        foreach (var item in array)
        {
            if (item is not JsonObject cookie) continue;

            var domain = Str(cookie, "domain") ?? Str(cookie, "host") ?? string.Empty;
            if (domain.Length == 0) continue;

            var name = Str(cookie, "name") ?? string.Empty;
            var value = Str(cookie, "value") ?? string.Empty;
            if (name.Length == 0) continue;

            var path = Str(cookie, "path") ?? "/";
            var secure = Bool(cookie, "secure");
            var expiry = Long(cookie, "expirationDate") ?? Long(cookie, "expires") ?? 0;
            var includeSub = domain.StartsWith('.');
            var httpOnly = Bool(cookie, "httpOnly");

            var line = $"{domain}\t{F(includeSub)}\t{path}\t{F(secure)}\t{expiry}\t{name}\t{value}";
            sb.AppendLine(httpOnly ? "#HttpOnly_" + line : line);
        }

        return sb.ToString();

        static string F(bool b) => b ? "TRUE" : "FALSE";
    }

    private static string NetscapeToHeader(string input)
    {
        var pairs = new List<string>();
        foreach (var row in ReadNetscape(input)) pairs.Add($"{row.Name}={row.Value}");

        if (pairs.Count == 0) throw new CookieFormatException("没有解析出任何 Cookie。");
        return "Cookie: " + string.Join("; ", pairs);
    }

    private static string? Str(JsonObject o, string key)
    {
        var v = o[key];
        if (v is null) return null;
        try { return v.GetValue<string>(); }
        catch (Exception) { return v.ToString(); }
    }

    private static bool Bool(JsonObject o, string key)
    {
        var v = o[key];
        if (v is null) return false;
        try { return v.GetValue<bool>(); }
        catch (Exception) { return bool.TryParse(v.ToString(), out var b) && b; }
    }

    private static long? Long(JsonObject o, string key)
    {
        var v = o[key];
        if (v is null) return null;
        try { return v.GetValue<long>(); }
        catch (Exception)
        {
            if (v is JsonValue jv && jv.TryGetValue<double>(out var d)) return (long)d;
            return long.TryParse(v.ToString(), out var n) ? n : null;
        }
    }
}
