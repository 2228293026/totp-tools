using System.Text;

namespace TotpTools.Totp;

/// <summary>
/// RFC 4648 base32 — the alphabet authenticator apps use to hand out TOTP secrets.
/// Decoding is deliberately lenient about separators (spaces, dashes, padding)
/// because exported secrets come in all of those shapes, but strict about the
/// alphabet so a UID or an email can never be mistaken for a secret.
/// </summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static bool TryDecode(string? input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(input)) return false;

        var clean = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is ' ' or '-' or '=' or '\t' or '\r' or '\n') continue;
            var upper = char.ToUpperInvariant(ch);
            if (Alphabet.IndexOf(upper) < 0) return false;
            clean.Append(upper);
        }
        if (clean.Length == 0) return false;

        var buffer = 0;
        var bitsLeft = 0;
        var output = new List<byte>(clean.Length * 5 / 8);
        foreach (var ch in clean.ToString())
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(ch);
            bitsLeft += 5;
            if (bitsLeft < 8) continue;
            bitsLeft -= 8;
            output.Add((byte)(buffer >> bitsLeft));
            buffer &= (1 << bitsLeft) - 1;
        }

        if (output.Count == 0) return false;
        bytes = [.. output];
        return true;
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;

        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(Alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }
        if (bitsLeft > 0) sb.Append(Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        return sb.ToString();
    }
}
