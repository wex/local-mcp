using System.Globalization;
using System.Text;

namespace LocalMcp.Scripting.Python;

/// <summary>
/// The console of a Python run (stdout and stderr together), kept within a byte cap: the start,
/// and when the output is longer than the cap, a marker and the end too, because a traceback
/// is at the end. UTF-8 is never split mid-character.
/// </summary>
internal sealed class ConsoleCapture
{
    private const int MarkerReserve = 64;

    private readonly int _maxBytes;
    private readonly byte[] _head;
    private readonly byte[] _tail;
    private int _headLength;
    private int _tailStart;
    private int _tailLength;
    private long _total;

    public ConsoleCapture(int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 256);
        _maxBytes = maxBytes;
        _head = new byte[maxBytes];
        _tail = new byte[Math.Min(4096, maxBytes / 4)];
    }

    /// <summary>Bytes seen so far, kept or not.</summary>
    public long TotalBytes => _total;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        _total += bytes.Length;
        var room = _head.Length - _headLength;
        if (room > 0)
        {
            var take = Math.Min(room, bytes.Length);
            bytes[..take].CopyTo(_head.AsSpan(_headLength));
            _headLength += take;
        }

        // The ring always holds the last bytes, so the end is known whatever the length.
        if (bytes.Length >= _tail.Length)
        {
            bytes[^_tail.Length..].CopyTo(_tail);
            _tailStart = 0;
            _tailLength = _tail.Length;
            return;
        }

        foreach (var b in bytes)
        {
            var at = (_tailStart + _tailLength) % _tail.Length;
            _tail[at] = b;
            if (_tailLength < _tail.Length)
            {
                _tailLength++;
            }
            else
            {
                _tailStart = (_tailStart + 1) % _tail.Length;
            }
        }
    }

    /// <summary>The console within the cap, and whether anything was cut.</summary>
    public (string Text, bool Truncated) Result()
    {
        if (_total <= _maxBytes)
        {
            return (Decode(_head.AsSpan(0, _headLength)), false);
        }

        var tail = Tail();
        var keep = _maxBytes - tail.Length - MarkerReserve;
        var head = _head.AsSpan(0, Math.Max(0, keep));
        var cut = _total - head.Length - tail.Length;
        var text = Decode(CompletePrefix(head))
            + string.Create(CultureInfo.InvariantCulture, $"\n[... {cut} bytes cut ...]\n")
            + Decode(CompleteSuffix(tail));
        return (text, true);
    }

    /// <summary>The last characters of the console, at most <paramref name="maxBytes"/> of UTF-8 (for error messages).</summary>
    public string End(int maxBytes)
    {
        ReadOnlySpan<byte> bytes = _total <= _maxBytes ? _head.AsSpan(0, _headLength) : Tail();
        if (bytes.Length > maxBytes)
        {
            bytes = CompleteSuffix(bytes[^maxBytes..]);
        }

        return Decode(bytes);
    }

    private byte[] Tail()
    {
        var bytes = new byte[_tailLength];
        for (var i = 0; i < _tailLength; i++)
        {
            bytes[i] = _tail[(_tailStart + i) % _tail.Length];
        }

        return bytes;
    }

    private static string Decode(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary><paramref name="bytes"/> without a character cut at its end.</summary>
    private static ReadOnlySpan<byte> CompletePrefix(ReadOnlySpan<byte> bytes)
    {
        // Walk back over at most three continuation bytes to the lead byte of the last character.
        var i = bytes.Length - 1;
        var continuation = 0;
        while (i >= 0 && continuation < 3 && (bytes[i] & 0xC0) == 0x80)
        {
            i--;
            continuation++;
        }

        if (i < 0)
        {
            return bytes;
        }

        var lead = bytes[i];
        var needed = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
        return needed > continuation + 1 ? bytes[..i] : bytes;
    }

    /// <summary><paramref name="bytes"/> without a character cut at its start.</summary>
    private static ReadOnlySpan<byte> CompleteSuffix(ReadOnlySpan<byte> bytes)
    {
        var i = 0;
        while (i < bytes.Length && i < 3 && (bytes[i] & 0xC0) == 0x80)
        {
            i++;
        }

        return bytes[i..];
    }
}
