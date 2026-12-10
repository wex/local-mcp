using System.Security.Cryptography;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>Random values for codes, request ids and cookies, and base64url (RFC 4648 section 5, no padding).</summary>
internal static class OAuthRandom
{
    /// <summary><paramref name="bytes"/> random bytes in base64url.</summary>
    public static string Token(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A short code for the user to match the browser page with the desktop dialog, e.g. <c>K7Q-4MZ</c>.</summary>
    public static string ShortCode()
    {
        // No 0/O, 1/I/L: easy to read and compare.
        const string alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[7];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = i == 3 ? '-' : alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(chars);
    }
}

/// <summary>A fixed one-minute window counter: at most <c>limit</c> acquisitions per minute.</summary>
internal sealed class MinuteLimiter(TimeProvider time, int limit)
{
    private readonly Lock _gate = new();
    private DateTimeOffset _windowStart = DateTimeOffset.MinValue;
    private int _count;

    public bool TryAcquire()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (now - _windowStart >= TimeSpan.FromMinutes(1))
            {
                _windowStart = now;
                _count = 0;
            }

            if (_count >= limit)
            {
                return false;
            }

            _count++;
            return true;
        }
    }
}
