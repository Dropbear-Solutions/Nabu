using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// SEC-03 (ADR 0036): time-based one-time passwords as authenticator apps make them (RFC 6238 with HMAC-SHA1,
/// 30-second steps and 6 digits, the defaults every app supports), and the base32 keys they are set up with.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;

    public const int Digits = 6;

    /// <summary>Steps either side of now that are still accepted, for clocks that are a little out.</summary>
    public const int Window = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>The step (RFC 6238 "T") that <paramref name="time"/> falls in.</summary>
    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code for <paramref name="step"/>, as the app shows it (with leading zeros).</summary>
    public static string Code(byte[] key, long step, int digits = Digits)
    {
        ArgumentNullException.ThrowIfNull(key);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // RFC 6238 and every authenticator app use HMAC-SHA1; its use in HMAC is not weakened by SHA-1 collisions.
        HMACSHA1.HashData(key, counter, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var modulo = (int)Math.Pow(10, digits);
        return (binary % modulo).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// The step whose code is <paramref name="code"/> within <see cref="Window"/> steps of <paramref name="now"/>, and
    /// later than <paramref name="lastUsedStep"/> (a code is accepted once only), or null.
    /// </summary>
    public static long? Match(byte[] key, string? code, DateTimeOffset now, long? lastUsedStep)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Normalize(code) is not { } digits)
        {
            return null;
        }

        var current = StepAt(now);
        for (var step = current - Window; step <= current + Window; step++)
        {
            if (step > (lastUsedStep ?? long.MinValue)
                && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Code(key, step)), System.Text.Encoding.ASCII.GetBytes(digits)))
            {
                return step;
            }
        }

        return null;
    }

    /// <summary>The code's digits, with the spaces and hyphens people type removed, or null if it is not 6 digits.</summary>
    public static string? Normalize(string? code)
    {
        var digits = new string([.. (code ?? string.Empty).Where(c => c is not (' ' or '-'))]);
        return digits.Length == Digits && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    /// <summary>Decodes an RFC 4648 base32 key (case-insensitive, spaces and padding ignored), or null if it is not one.</summary>
    public static byte[]? FromBase32(string? text)
    {
        var clean = (text ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).TrimEnd('=').ToUpperInvariant();
        if (clean.Length == 0)
        {
            return null;
        }

        var bytes = new byte[clean.Length * 5 / 8];
        var buffer = 0;
        var bits = 0;
        var index = 0;
        foreach (var c in clean)
        {
            var value = Base32Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                return null;
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes[index++] = (byte)(buffer >> bits);
                buffer &= (1 << bits) - 1;
            }
        }

        return bytes;
    }

    /// <summary>A new random key of <paramref name="bytes"/> bytes (160 bits by default, as RFC 4226 recommends), in base32.</summary>
    public static string NewKey(int bytes = 20)
    {
        var key = RandomNumberGenerator.GetBytes(bytes);
        var text = new System.Text.StringBuilder();
        var buffer = 0;
        var bits = 0;
        foreach (var b in key)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Base32Alphabet[(buffer >> bits) & 31]);
            }
        }

        if (bits > 0)
        {
            text.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }
}
