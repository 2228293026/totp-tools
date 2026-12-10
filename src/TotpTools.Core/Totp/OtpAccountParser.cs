using System.Globalization;
using System.Text;
using System.Web;

namespace TotpTools.Totp;

/// <summary>One authenticator entry: what a QR code or an exported line describes.</summary>
public sealed record OtpAccount(
    string Title,
    string Secret,
    string Issuer = "",
    string Account = "",
    int Digits = TotpGenerator.DefaultDigits,
    int Period = TotpGenerator.DefaultPeriod,
    string Algorithm = TotpGenerator.DefaultAlgorithm)
{
    public string Group =>
        !string.IsNullOrWhiteSpace(Issuer) ? Issuer
        : !string.IsNullOrWhiteSpace(Account) ? Account
        : Title;
}

/// <summary>
/// Parses authenticator links, bare secrets, and exported account lines:
///   otpauth://totp/Issuer:me@example.com?secret=JBSWY3DPEHPK3PXP&amp;digits=6&amp;period=30
///   UID|password|JBSWY3DPEHPK3PXP|me@example.com|mailpassword
///   email----password----TOTP secret (also accepts a single hyphen)
/// Pipe-separated exports can also identify the secret by a column label.
/// </summary>
public static class OtpAccountParser
{
    private static readonly string[] SecretColumns = ["2FA", "TOTP", "SECRET"];

    public static List<OtpAccount> Parse(string? text)
    {
        var results = new List<OtpAccount>();
        if (string.IsNullOrWhiteSpace(text)) return results;

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var account = line.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)
                ? ParseUri(line)
                : ParseExportLine(line);

            if (account is not null) results.Add(account);
        }

        return results;
    }

    public static OtpAccount? ParseUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        if (!parsed.Scheme.Equals("otpauth", StringComparison.OrdinalIgnoreCase)) return null;
        if (!parsed.Host.Equals("totp", StringComparison.OrdinalIgnoreCase)) return null;

        var query = HttpUtility.ParseQueryString(parsed.Query);
        var secret = query["secret"];
        if (!Base32.TryDecode(secret, out _)) return null;

        var label = Uri.UnescapeDataString(parsed.AbsolutePath.TrimStart('/'));
        var issuer = query["issuer"] ?? string.Empty;
        var account = label;

        // "Issuer:account" is the convention; the prefix is the issuer when the
        // issuer parameter is absent.
        var colon = label.IndexOf(':');
        if (colon > 0)
        {
            var prefix = label[..colon].Trim();
            if (string.IsNullOrWhiteSpace(issuer)) issuer = prefix;
            account = label[(colon + 1)..].Trim();
        }

        return new OtpAccount(
            Title: string.IsNullOrWhiteSpace(issuer) ? account : $"{issuer}: {account}",
            Secret: NormalizeSecret(secret!),
            Issuer: issuer,
            Account: account,
            Digits: ParseInt(query["digits"], TotpGenerator.DefaultDigits, 6, 10),
            Period: ParseInt(query["period"], TotpGenerator.DefaultPeriod, 1, 3600),
            Algorithm: NormalizeAlgorithm(query["algorithm"]));
    }

    private static OtpAccount? ParseExportLine(string line)
    {
        const string separator = "----";
        var first = line.IndexOf(separator, StringComparison.Ordinal);
        if (first > 0 && IsDashAccount(line[..first].Trim()))
            return ParseDashLine(line, first, separator);

        // Start after the @ so hyphens in the email's local part are preserved.
        var at = line.IndexOf('@');
        if (at >= 0)
        {
            for (var index = line.IndexOf('-', at + 1); index >= 0; index = line.IndexOf('-', index + 1))
            {
                if (IsDashAccount(line[..index].Trim()))
                    return ParseDashLine(line, index, "-") ?? ParsePipeLine(line);
            }
        }

        return ParsePipeLine(line);
    }

    private static bool IsDashAccount(string account)
        => !account.Contains('|') && IsEmail(account);

    private static OtpAccount? ParseDashLine(string line, int first, string separator)
    {
        var last = line.LastIndexOf(separator, StringComparison.Ordinal);
        var passwordStart = first + separator.Length;
        if (last <= passwordStart || line.AsSpan(passwordStart, last - passwordStart).Trim().IsEmpty)
            return null;

        var secret = NormalizeSecret(line[(last + separator.Length)..]);
        if (secret.TrimEnd('=').Length < 8 || !Base32.TryDecode(secret, out _))
            return null;

        var email = line[..first].Trim();
        return new OtpAccount(Title: email, Secret: secret, Account: email);
    }

    public static OtpAccount? ParsePipeLine(string line)
    {
        var fields = line.Split('|', StringSplitOptions.TrimEntries);
        if (fields.Length == 1)
        {
            // A bare secret on its own line is still worth showing a code for.
            return Base32.TryDecode(fields[0], out _)
                ? new OtpAccount(Title: "Secret", Secret: NormalizeSecret(fields[0]))
                : null;
        }

        string? secret = null;
        var secretIndex = -1;

        // Prefer a column that is explicitly labelled, then fall back to the
        // first field that decodes as base32.
        for (var i = 0; i < fields.Length && secret is null; i++)
        {
            if (SecretColumns.Contains(fields[i], StringComparer.OrdinalIgnoreCase) && i + 1 < fields.Length
                && Base32.TryDecode(fields[i + 1], out _))
            {
                secret = fields[i + 1];
                secretIndex = i + 1;
            }
        }

        for (var i = 0; i < fields.Length && secret is null; i++)
        {
            if (Base32.TryDecode(fields[i], out var bytes) && bytes.Length >= 10)
            {
                secret = fields[i];
                secretIndex = i;
            }
        }

        if (secret is null) return null;

        var email = fields.FirstOrDefault(IsEmail);
        var title = email ?? fields.FirstOrDefault(f => f.Length > 0 && f != secret) ?? "Account";

        return new OtpAccount(
            Title: title,
            Secret: NormalizeSecret(secret),
            Account: email ?? string.Empty);
    }

    private static bool IsEmail(string value)
    {
        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1) return false;
        if (value.Any(char.IsWhiteSpace)) return false;
        var domain = value[(at + 1)..];
        return domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.');
    }

    private static string NormalizeSecret(string secret)
        => new(secret.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());

    private static int ParseInt(string? value, int fallback, int min, int max)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : fallback;

    private static string NormalizeAlgorithm(string? value)
    {
        var upper = (value ?? string.Empty).ToUpperInvariant();
        return upper is "SHA1" or "SHA256" or "SHA512" ? upper : TotpGenerator.DefaultAlgorithm;
    }
}
