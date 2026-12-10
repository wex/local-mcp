using System.Globalization;
using System.Text.Json;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// Reads a JSON or NDJSON file once with <see cref="Utf8JsonReader"/> before DuckDB's
/// <c>read_json</c> does (WP 8D), because <c>read_json</c> has no depth limit and its
/// <c>maximum_object_size</c> is only a buffer size: the file must be valid JSON within
/// <see cref="JsonFileLimits"/>, and of the shape its format promises. Streams with a small
/// buffer; nothing of the file is kept. Every refusal is <see cref="ErrorCode.Usage"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>JSON: one top-level array (its elements are the rows; objects become columns, other
/// values a single <c>json</c> column, as <c>read_json</c> does), or one or more top-level
/// objects (each a row).</item>
/// <item>NDJSON: top-level objects only, one per line (DuckDB checks the lines).</item>
/// </list>
/// A leading UTF-8 byte order mark is skipped; comments and trailing commas are refused.
/// </remarks>
internal static class JsonFileCheck
{
    private const int InitialBuffer = 64 * 1024;

    /// <summary>The <c>read_json</c> <c>format</c> to read the checked file with.</summary>
    public static string Check(Stream stream, FileFormat format, JsonFileLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(limits);
        if (stream.Length > limits.MaxFileBytes)
        {
            throw Refused($"The file is larger than a JSON import may be ({WorkspaceSettingsRules.FormatBytes(limits.MaxFileBytes)}).");
        }

        var options = new JsonReaderOptions
        {
            // One more than the cap, so the check below (with its own message) sees the token first.
            MaxDepth = limits.MaxDepth + 1,
            AllowMultipleValues = true,
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        };

        var state = new JsonReaderState(options);
        var buffer = new byte[InitialBuffer];
        var maxBuffer = (long)limits.MaxObjectBytes + InitialBuffer;
        var filled = 0;
        long offset = 0;
        var final = false;
        var first = true;
        var byteOrderMark = false;
        var shape = new Shape(format, limits);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!final)
                {
                    var read = stream.Read(buffer, filled, buffer.Length - filled);
                    filled += read;
                    final = read == 0;
                }

                var start = 0;
                if (first && filled >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                {
                    start = 3;
                    byteOrderMark = true;
                    offset = 3;
                }

                if (first && (filled >= 3 || final))
                {
                    first = false;
                }
                else if (first)
                {
                    continue;
                }

                var reader = new Utf8JsonReader(buffer.AsSpan(start, filled - start), final, state);
                while (reader.Read())
                {
                    shape.Token(ref reader, offset);
                }

                var consumed = start + (int)reader.BytesConsumed;
                state = reader.CurrentState;
                if (final)
                {
                    break;
                }

                // Keep the unread part (a token that did not fit) and read more after it.
                var left = filled - consumed;
                Buffer.BlockCopy(buffer, consumed, buffer, 0, left);
                filled = left;
                offset += reader.BytesConsumed;
                shape.CheckOpenRow(offset + left);
                if (filled == buffer.Length)
                {
                    if (buffer.Length >= maxBuffer)
                    {
                        throw shape.TooLarge();
                    }

                    Array.Resize(ref buffer, (int)Math.Min(maxBuffer, (long)buffer.Length * 2));
                }
            }
        }
        catch (JsonException ex)
        {
            throw Refused($"The file is not valid {Name(format)}: {ex.Message}", ex);
        }

        return shape.Finish(byteOrderMark);
    }

    private static string Name(FileFormat format) => format == FileFormat.Ndjson ? "NDJSON" : "JSON";

    private static LocalMcpException Refused(string message, Exception? inner = null) => new(ErrorCode.Usage, message, inner);

    /// <summary>Tracks the top-level shape, the depth and the size of the row being read.</summary>
    private sealed class Shape(FileFormat format, JsonFileLimits limits)
    {
        private int _topLevelValues;
        private bool _array;
        private long _rowStart = -1;
        private int _rowDepth = -1;

        public void Token(ref Utf8JsonReader reader, long offset)
        {
            var depth = reader.CurrentDepth;
            var position = offset + reader.TokenStartIndex;
            var type = reader.TokenType;
            if (type is JsonTokenType.StartObject or JsonTokenType.StartArray && depth + 1 > limits.MaxDepth)
            {
                throw TooDeep();
            }

            if (depth == 0 && type is not (JsonTokenType.EndObject or JsonTokenType.EndArray))
            {
                TopLevel(type);
            }

            // A row: an element of the top-level array, or a top-level value.
            var rowLevel = _array ? 1 : 0;
            if (depth == rowLevel && _rowStart < 0 && type is not (JsonTokenType.EndArray or JsonTokenType.EndObject))
            {
                _rowStart = position;
                _rowDepth = depth;
            }

            if (_rowStart >= 0)
            {
                var end = position + (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) + 1;
                if (end - _rowStart > limits.MaxObjectBytes)
                {
                    throw TooLarge();
                }

                var closesRow = depth == _rowDepth && type switch
                {
                    JsonTokenType.StartObject or JsonTokenType.StartArray or JsonTokenType.PropertyName => false,
                    _ => true,
                };
                if (closesRow)
                {
                    _rowStart = -1;
                    _rowDepth = -1;
                }
            }
        }

        /// <summary>A row still open at <paramref name="position"/> may not have grown past the cap.</summary>
        public void CheckOpenRow(long position)
        {
            if (_rowStart >= 0 && position - _rowStart > limits.MaxObjectBytes)
            {
                throw TooLarge();
            }
        }

        /// <remarks>
        /// <c>read_json</c> refuses a byte order mark in <c>newline_delimited</c> mode but not in
        /// <c>unstructured</c>, which reads the same objects without relying on the lines.
        /// </remarks>
        public string Finish(bool byteOrderMark)
        {
            if (_topLevelValues == 0)
            {
                throw Refused($"The file holds no {Name(format)} values.");
            }

            return format == FileFormat.Ndjson && !byteOrderMark ? "newline_delimited" : _array ? "array" : "unstructured";
        }

        public LocalMcpException TooLarge() => Refused(string.Create(
            CultureInfo.InvariantCulture,
            $"The file has a row (a top-level object, or an element of the top-level array) larger than an import accepts ({WorkspaceSettingsRules.FormatBytes(limits.MaxObjectBytes)})."));

        public LocalMcpException TooDeep() => Refused(
            string.Create(CultureInfo.InvariantCulture, $"The file nests objects and arrays deeper than an import accepts ({limits.MaxDepth} levels)."));

        private void TopLevel(JsonTokenType type)
        {
            _topLevelValues++;
            if (format == FileFormat.Ndjson)
            {
                if (type != JsonTokenType.StartObject)
                {
                    throw Refused("Every line of an NDJSON file must be a JSON object.");
                }

                return;
            }

            if (_topLevelValues == 1)
            {
                if (type == JsonTokenType.StartArray)
                {
                    _array = true;
                    return;
                }

                if (type != JsonTokenType.StartObject)
                {
                    throw Refused("A JSON file to import must hold an array of objects, or objects.");
                }

                return;
            }

            if (_array)
            {
                throw Refused("A JSON file to import must hold one array; this one has more after the array.");
            }

            if (type != JsonTokenType.StartObject)
            {
                throw Refused("A JSON file to import must hold an array of objects, or objects.");
            }
        }
    }
}
