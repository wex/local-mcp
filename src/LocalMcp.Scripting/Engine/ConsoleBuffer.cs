using System.Text;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Captured <c>console.log</c> text, one line per call, capped at a number of UTF-8 bytes.
/// The line that crosses the cap is cut (never inside a surrogate pair) and everything after
/// it is dropped; <see cref="Truncated"/> then says so.
/// </summary>
internal sealed class ConsoleBuffer
{
    private readonly StringBuilder _text = new();
    private readonly int _maxBytes;
    private int _bytes;

    public ConsoleBuffer(int maxBytes)
    {
        _maxBytes = maxBytes;
    }

    public bool Truncated { get; private set; }

    /// <summary>True once nothing more will be kept, so callers can skip formatting.</summary>
    public bool IsFull => Truncated;

    public void AppendLine(string line)
    {
        if (Truncated)
        {
            return;
        }

        var text = _text.Length == 0 ? line : "\n" + line;
        var size = JsValues.Utf8Length(text);
        if (_bytes + size <= _maxBytes)
        {
            _text.Append(text);
            _bytes += size;
            return;
        }

        var prefix = JsValues.Utf8Prefix(text, _maxBytes - _bytes);
        _text.Append(prefix);
        _bytes += JsValues.Utf8Length(prefix);
        Truncated = true;
    }

    public override string ToString() => _text.ToString();
}
