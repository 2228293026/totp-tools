using System.Security.Cryptography;

namespace TotpTools.Totp;

/// <summary>
/// RFC 6238 time-based one-time passwords, the algorithm every authenticator
/// app implements. Nothing here talks to a network: a TOTP code is not looked
/// up anywhere, it is computed from the shared secret and the clock.
/// </summary>
public static class TotpGenerator
{
    public const int DefaultPeriod = 30;
    public const int DefaultDigits = 6;
    public const string DefaultAlgorithm = "SHA1";

    /// <summary>
    /// Computes the code for a given Unix time. Steps, in order:
    ///   1. Base32 secret -> raw key bytes
    ///   2. counter = floor(unixSeconds / period), written big-endian in 8 bytes
    ///   3. HMAC-SHA1(key, counter)
    ///   4. dynamic truncation: offset = last byte &amp; 0x0F
    ///      code = (h[offset] &amp; 0x7F) &lt;&lt; 24 | h[offset+1] &lt;&lt; 16
    ///           | h[offset+2] &lt;&lt; 8 | h[offset+3]
    ///   5. code mod 10^digits, zero-padded
    /// </summary>
    public static string Generate(
        ReadOnlySpan<byte> key,
        long unixSeconds,
        int period = DefaultPeriod,
        int digits = DefaultDigits,
        string algorithm = DefaultAlgorithm)
    {
        if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));
        if (digits is < 6 or > 10) throw new ArgumentOutOfRangeException(nameof(digits));

        var counter = unixSeconds / period;

        Span<byte> counterBytes = stackalloc byte[8];
        for (var i = 7; i >= 0; i--)
        {
            counterBytes[i] = (byte)(counter & 0xFF);
            counter >>= 8;
        }

        Span<byte> hash = stackalloc byte[64];
        var written = algorithm.ToUpperInvariant() switch
        {
            "SHA1" => HMACSHA1.HashData(key, counterBytes, hash),
            "SHA256" => HMACSHA256.HashData(key, counterBytes, hash),
            "SHA512" => HMACSHA512.HashData(key, counterBytes, hash),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Use SHA1, SHA256 or SHA512."),
        };

        var h = hash[..written];
        var offset = h[^1] & 0x0F;
        var binary = ((h[offset] & 0x7F) << 24)
                   | (h[offset + 1] << 16)
                   | (h[offset + 2] << 8)
                   | h[offset + 3];

        var mod = 1;
        for (var i = 0; i < digits; i++) mod *= 10;
        return (binary % mod).ToString().PadLeft(digits, '0');
    }

    /// <summary>Seconds until the current window ends, so a UI can count down.</summary>
    public static int SecondsRemaining(long unixSeconds, int period = DefaultPeriod)
        => period - (int)(unixSeconds % period);
}
