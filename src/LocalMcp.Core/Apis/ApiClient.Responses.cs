using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

internal sealed partial class ApiClient
{
    private enum BodyKind
    {
        Json,
        Text,
        Other,

        /// <summary>No content type: sniffed from the bytes.</summary>
        Unknown,
    }

    /// <summary>
    /// A response as read: the selected headers (redacted), the media type, and the first bytes of
    /// the body (at most the cap plus one; null when a non-text body was not read at all).
    /// </summary>
    /// <param name="Bytes">Body bytes received, or the declared length of a body that was not read.</param>
    private sealed record RawResponse(int Status, List<KeyValuePair<string, string>> Headers, string? MediaType, string? Charset, byte[]? Body, long Bytes);

    /// <param name="readAnyBody">Read the body even when its content type is neither JSON nor text.</param>
    private static async Task<RawResponse> ReadAsync(HttpResponseMessage response, bool head, long cap, ApiRedactor redactor, CancellationToken token, bool readAnyBody = false)
    {
        var status = (int)response.StatusCode;
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (ApiHeaderRules.IsKeptResponseHeader(name))
            {
                headers.Add(new(name, redactor.Redact(string.Join(", ", values))));
            }
        }

        var contentType = response.Content.Headers.ContentType;
        var mediaType = contentType?.MediaType?.ToLowerInvariant();
        var charset = contentType?.CharSet;
        var declared = response.Content.Headers.ContentLength;
        if (head || status is 204 or 304 || declared == 0)
        {
            return new RawResponse(status, headers, mediaType, charset, [], 0);
        }

        if (!readAnyBody && KindOf(mediaType) == BodyKind.Other && declared is { } length)
        {
            return new RawResponse(status, headers, mediaType, charset, null, length);
        }

        var limit = (int)Math.Min(cap + 1, int.MaxValue);
        var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[(int)Math.Min(limit, declared is > 0 ? declared.Value : 64 * 1024)];
            var total = 0;
            while (total < limit)
            {
                if (total == buffer.Length)
                {
                    Array.Resize(ref buffer, (int)Math.Min(limit, (long)buffer.Length * 2));
                }

                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total != buffer.Length)
            {
                Array.Resize(ref buffer, total);
            }

            return new RawResponse(status, headers, mediaType, charset, buffer, total);
        }
    }

    private ApiResponse ToApiResponse(RawResponse raw, long cap, ApiRedactor redactor, long started)
    {
        var truncated = raw.Bytes > cap;
        JsonNode? json = null;
        string? text = null;
        var body = raw.Body;
        if (body is null)
        {
            text = OtherBody(raw.MediaType, raw.Bytes, cap);
        }
        else if (body.Length > 0)
        {
            var kept = body.AsSpan(0, (int)Math.Min(body.Length, cap));
            var kind = KindOf(raw.MediaType);
            if (kind == BodyKind.Unknown)
            {
                kind = Sniff(kept);
            }

            switch (kind)
            {
                case BodyKind.Json when !truncated:
                    json = ParseJson(kept, redactor);
                    if (json is null)
                    {
                        text = redactor.Redact(Decode(kept, raw.Charset, truncated: false));
                    }

                    break;
                case BodyKind.Json:
                case BodyKind.Text:
                    var decoded = Decode(kept, raw.Charset, truncated);
                    text = truncated ? redactor.RedactPrefix(decoded) : redactor.Redact(decoded);
                    break;
                default:
                    text = OtherBody(raw.MediaType, raw.Bytes, cap);
                    break;
            }
        }

        // A body that was not read reports its declared size in the text; Bytes stays within the cap plus one, as for the rest.
        return new ApiResponse(raw.Status, raw.Headers, raw.MediaType, json, text, truncated, Math.Min(raw.Bytes, cap + 1), (long)_time.GetElapsedTime(started).TotalMilliseconds);
    }

    private static string OtherBody(string? mediaType, long bytes, long cap) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"The response body ({mediaType ?? "no content type"}, {(bytes > cap ? $"more than {cap}" : bytes.ToString(CultureInfo.InvariantCulture))} bytes) is not JSON or text, so it was not returned.");

    private static BodyKind KindOf(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType))
        {
            return BodyKind.Unknown;
        }

        if (mediaType is "application/json" or "text/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
        {
            return BodyKind.Json;
        }

        if (mediaType.StartsWith("text/", StringComparison.Ordinal)
            || mediaType.EndsWith("+xml", StringComparison.Ordinal)
            || mediaType is "application/xml" or "application/yaml" or "application/x-yaml" or "application/javascript"
                or "application/ecmascript" or "application/x-www-form-urlencoded" or "application/graphql" or "application/x-ndjson"
                or "application/jsonl" or "application/json-seq" or "application/csv" or "application/sql")
        {
            return BodyKind.Text;
        }

        return BodyKind.Other;
    }

    /// <summary>A body without a content type: JSON when it starts like JSON, text when it is valid UTF-8 without NULs, else other.</summary>
    private static BodyKind Sniff(ReadOnlySpan<byte> body)
    {
        var start = body.TrimStart(" \t\r\n"u8);
        if (start.Length > 0 && start[0] is (byte)'{' or (byte)'[')
        {
            return BodyKind.Json;
        }

        var sample = body[..Math.Min(body.Length, 4096)];
        if (sample.Contains((byte)0))
        {
            return BodyKind.Other;
        }

        try
        {
            _ = new UTF8Encoding(false, true).GetString(sample.Length < body.Length ? TrimIncomplete(sample) : sample);
            return BodyKind.Text;
        }
        catch (DecoderFallbackException)
        {
            return BodyKind.Other;
        }
    }

    /// <summary>The span without a UTF-8 sequence cut at its end.</summary>
    private static ReadOnlySpan<byte> TrimIncomplete(ReadOnlySpan<byte> bytes)
    {
        for (var back = 1; back <= Math.Min(3, bytes.Length); back++)
        {
            var b = bytes[^back];
            if ((b & 0xC0) != 0x80)
            {
                // A lead byte: keep it only when its sequence is complete.
                var needed = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
                return needed > back ? bytes[..^back] : bytes;
            }
        }

        return bytes;
    }

    private static JsonNode? ParseJson(ReadOnlySpan<byte> body, ApiRedactor redactor)
    {
        try
        {
            var node = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 256 });
            return redactor.Redact(node);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Decode(ReadOnlySpan<byte> body, string? charset, bool truncated)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"'));
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        if (truncated && encoding is UTF8Encoding)
        {
            body = TrimIncomplete(body);
        }

        var text = encoding.GetString(body);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }
}
