using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalMcp.Core.Apis;

/// <summary>
/// Replaces secret values with <c>[redacted]</c> in what an API sends back (PLAN 7g, "Secrets
/// never leave"): the secret itself, its URL- and form-encoded forms, the <c>Basic</c>
/// credentials built from it, and the current access token. One instance per call; not
/// thread-safe.
/// </summary>
/// <remarks>Values shorter than <see cref="MinLength"/> characters are not redacted: replacing
/// every occurrence of a two-letter string would wreck the response and protect nothing.</remarks>
internal sealed class ApiRedactor
{
    public const int MinLength = 4;

    private readonly List<string> _values = [];

    public bool IsEmpty => _values.Count == 0;

    /// <summary>Adds a secret and its encoded forms.</summary>
    public ApiRedactor Add(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinLength)
        {
            return this;
        }

        AddValue(secret);
        AddValue(Uri.EscapeDataString(secret));
        AddValue(WebUtility.UrlEncode(secret));
        AddValue(JsonEncodedText.Encode(secret).Value);
        return this;
    }

    /// <summary>Adds the <c>Basic</c> credentials of <paramref name="user"/> and <paramref name="password"/>.</summary>
    public ApiRedactor AddBasic(string? user, string? password)
    {
        if (!string.IsNullOrEmpty(password))
        {
            AddValue(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        }

        return this;
    }

    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var value in _values)
        {
            if (text.Contains(value, StringComparison.Ordinal))
            {
                text = text.Replace(value, ApiUrls.Redacted, StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>
    /// <see cref="Redact(string)"/> for the start of a longer text: also cuts a tail that could be
    /// the beginning of a secret cut off at the end.
    /// </summary>
    public string RedactPrefix(string text)
    {
        text = Redact(text);
        foreach (var value in _values)
        {
            for (var length = Math.Min(value.Length - 1, text.Length); length >= MinLength; length--)
            {
                if (text.AsSpan(text.Length - length).SequenceEqual(value.AsSpan(0, length)))
                {
                    text = text[..^length] + ApiUrls.Redacted;
                    break;
                }
            }
        }

        return text;
    }

    /// <summary>
    /// Redacts secrets in property names, strings and numbers of <paramref name="node"/>, in place
    /// (the caller owns the tree); returns the node to use, which is a new one when the root itself
    /// was replaced.
    /// </summary>
    public JsonNode? Redact(JsonNode? node)
    {
        if (node is null || IsEmpty)
        {
            return node;
        }

        return Walk(node);
    }

    private JsonNode? Walk(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                {
                    List<(string Name, JsonNode? Value)>? replaced = null;
                    List<(string Old, string New)>? renamed = null;
                    foreach (var (name, value) in obj)
                    {
                        var walked = Walk(value);
                        if (!ReferenceEquals(walked, value))
                        {
                            (replaced ??= []).Add((name, walked));
                        }

                        var key = Redact(name);
                        if (!string.Equals(key, name, StringComparison.Ordinal))
                        {
                            (renamed ??= []).Add((name, key));
                        }
                    }

                    foreach (var (name, value) in replaced ?? [])
                    {
                        obj[name] = value;
                    }

                    foreach (var (old, key) in renamed ?? [])
                    {
                        var value = obj[old];
                        obj.Remove(old);
                        if (!obj.ContainsKey(key))
                        {
                            obj[key] = value;
                        }
                    }

                    return obj;
                }

            case JsonArray array:
                {
                    for (var i = 0; i < array.Count; i++)
                    {
                        var item = array[i];
                        var walked = Walk(item);
                        if (!ReferenceEquals(walked, item))
                        {
                            array[i] = walked;
                        }
                    }

                    return array;
                }

            default:
                {
                    if (node.GetValueKind() == JsonValueKind.String)
                    {
                        var text = node.GetValue<string>();
                        var redacted = Redact(text);
                        return string.Equals(redacted, text, StringComparison.Ordinal) ? node : JsonValue.Create(redacted);
                    }

                    var json = node.ToJsonString();
                    return string.Equals(Redact(json), json, StringComparison.Ordinal) ? node : JsonValue.Create(ApiUrls.Redacted);
                }
        }
    }

    private void AddValue(string value)
    {
        if (value.Length >= MinLength && !_values.Contains(value, StringComparer.Ordinal))
        {
            _values.Add(value);
            _values.Sort((a, b) => b.Length.CompareTo(a.Length));
        }
    }
}
