using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Apis;

internal sealed partial class ApiClient
{
    /// <summary>The largest token endpoint answer read.</summary>
    private const int MaxTokenResponseBytes = 64 * 1024;

    /// <summary>How long before <c>expires_in</c> a cached access token is replaced.</summary>
    internal static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromSeconds(60);

    /// <summary>How long a token without <c>expires_in</c> is kept.</summary>
    internal static readonly TimeSpan TokenDefaultLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The secret of the call, read once.</summary>
    /// <param name="Overridden">The secret came from <see cref="ApiCallOptions.SecretOverride"/>: tokens obtained with it never enter the shared cache.</param>
    private sealed record AuthContext(string? Secret, bool Overridden = false);

    /// <summary>An access token in memory only, keyed by everything it was obtained with.</summary>
    private sealed record CachedToken(string Key, string Value, DateTimeOffset RefreshAt);

    /// <summary>
    /// Reads the secret the source's authentication needs and registers it (and its encoded forms)
    /// for redaction. With <paramref name="secretOverride"/> (the APIs page's Test with a secret
    /// typed but not saved) that secret is used exactly like a stored one, and the store is not
    /// read at all; an empty override is a missing secret.
    /// </summary>
    private async Task<AuthContext> AuthAsync(ApiSource source, string? secretOverride, ApiRedactor redactor, CancellationToken token)
    {
        var kind = source.Auth.Kind;
        if (kind == ApiAuthKind.None)
        {
            return new AuthContext(null);
        }

        var overridden = secretOverride is not null;
        var secret = overridden ? secretOverride : await _secrets.GetAsync(source.Id, SecretKind.Password, token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(secret))
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.NoSecret", source.Name, CoreText.Message(kind switch
            {
                ApiAuthKind.ApiKeyHeader or ApiAuthKind.ApiKeyQuery => "Api.SecretApiKey",
                ApiAuthKind.Bearer => "Api.SecretToken",
                ApiAuthKind.Basic => "Api.SecretPassword",
                _ => "Api.SecretClientSecret",
            }));
        }

        redactor.Add(secret);
        if (kind == ApiAuthKind.Basic)
        {
            redactor.AddBasic(source.Auth.UserName, secret);
        }
        else if (kind == ApiAuthKind.ClientCredentials)
        {
            redactor.AddBasic(source.Auth.UserName, secret);
            redactor.AddBasic(WebUtility.UrlEncode(source.Auth.UserName), WebUtility.UrlEncode(secret));
        }

        return new AuthContext(secret, overridden);
    }

    /// <summary>
    /// A cached access token, or a new one from the token endpoint (one request at a time per
    /// source). With an overridden secret the cache is neither read nor written: every call gets
    /// its own token, which is dropped when the call ends.
    /// </summary>
    private async Task<string> GetTokenAsync(ApiSource source, SourceState state, AuthContext auth, ApiRedactor redactor, CancellationToken token)
    {
        if (auth.Overridden)
        {
            var own = await FetchTokenAsync(source, state, auth.Secret!, key: string.Empty, remember: false, redactor, token).ConfigureAwait(false);
            return own.Value;
        }

        var key = TokenKey(source, auth.Secret!);
        if (Fresh(state.Token, key) is { } cached)
        {
            redactor.Add(cached);
            return cached;
        }

        await state.TokenGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Fresh(state.Token, key) is { } again)
            {
                redactor.Add(again);
                return again;
            }

            var fetched = await FetchTokenAsync(source, state, auth.Secret!, key, remember: true, redactor, token).ConfigureAwait(false);
            state.Token = fetched;
            return fetched.Value;
        }
        finally
        {
            state.TokenGate.Release();
        }
    }

    private string? Fresh(CachedToken? cached, string key) =>
        cached is not null && string.Equals(cached.Key, key, StringComparison.Ordinal) && _time.GetUtcNow() < cached.RefreshAt ? cached.Value : null;

    private static string TokenKey(ApiSource source, string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', source.Auth.TokenUrl, source.Auth.UserName, source.Auth.Scope, source.Auth.Audience, secret))));

    /// <summary>
    /// POSTs <c>grant_type=client_credentials</c> to the token endpoint. The client id and secret go
    /// in the form first (RFC 6749 2.3.1, accepted by most providers); when the endpoint answers 401
    /// or <c>invalid_client</c> / <c>invalid_request</c>, they are sent once more as HTTP Basic, and
    /// the client remembers which way worked for the source (not when <paramref name="remember"/>
    /// is false: a call with an overridden secret leaves the source's shared state alone).
    /// </summary>
    private async Task<CachedToken> FetchTokenAsync(ApiSource source, SourceState state, string secret, string key, bool remember, ApiRedactor redactor, CancellationToken token)
    {
        if (!ApiUrls.IsAllowedEndpoint(source.Auth.TokenUrl, allowQuery: true, out var tokenUrl))
        {
            throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.TokenUrlInvalid", source.Name);
        }

        var basicFirst = state.TokenByBasic;
        string? problem = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var basic = attempt == 0 ? basicFirst : !basicFirst;
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
            var form = new List<KeyValuePair<string, string>> { new("grant_type", "client_credentials") };
            if (!string.IsNullOrEmpty(source.Auth.Scope))
            {
                form.Add(new("scope", source.Auth.Scope));
            }

            if (!string.IsNullOrEmpty(source.Auth.Audience))
            {
                form.Add(new("audience", source.Auth.Audience));
            }

            if (basic)
            {
                var credentials = $"{WebUtility.UrlEncode(source.Auth.UserName)}:{WebUtility.UrlEncode(secret)}";
                request.Headers.TryAddWithoutValidation("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
            }
            else
            {
                form.Add(new("client_id", source.Auth.UserName!));
                form.Add(new("client_secret", secret));
            }

            request.Content = new FormUrlEncodedContent(form);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", ApiHttp.UserAgent);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (!token.IsCancellationRequested)
            {
                throw ConnectionFailed(source, tokenUrl!, e);
            }

            using (response)
            {
                var raw = await ReadAsync(response, head: false, MaxTokenResponseBytes, redactor, token).ConfigureAwait(false);
                var body = raw.Body is { } bytes && raw.Bytes <= MaxTokenResponseBytes ? Parse(bytes) : null;
                var status = raw.Status;
                if (status is >= 200 and < 300)
                {
                    return Accept(source, body, key, basic, remember ? state : null, redactor);
                }

                var error = body?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                var description = body?.RootElement is { ValueKind: JsonValueKind.Object } root2 && root2.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                body?.Dispose();
                problem = redactor.Redact(ApiUrls.Shorten(string.Join(": ", new[] { error, description }.Where(s => !string.IsNullOrEmpty(s))), 200));
                if (attempt == 0 && (status == 401 || error is "invalid_client" or "invalid_request"))
                {
                    continue;
                }

                throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.TokenFailed", source.Name, status, problem.Length == 0 ? "-" : problem);
            }
        }

        throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.TokenFailed", source.Name, 401, string.IsNullOrEmpty(problem) ? "-" : problem);
    }

    private CachedToken Accept(ApiSource source, JsonDocument? body, string key, bool basic, SourceState? state, ApiRedactor redactor)
    {
        using (body)
        {
            if (body?.RootElement is not { ValueKind: JsonValueKind.Object } root
                || !root.TryGetProperty("access_token", out var accessToken)
                || accessToken.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(accessToken.GetString()))
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.TokenInvalid", source.Name);
            }

            if (root.TryGetProperty("token_type", out var type) && type.ValueKind == JsonValueKind.String
                && !string.Equals(type.GetString(), "bearer", StringComparison.OrdinalIgnoreCase))
            {
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Api.TokenTypeUnsupported", source.Name, ApiUrls.Shorten(redactor.Redact(type.GetString() ?? string.Empty), 40));
            }

            var lifetime = TokenDefaultLifetime;
            if (root.TryGetProperty("expires_in", out var expires))
            {
                double seconds = 0;
                var ok = expires.ValueKind == JsonValueKind.Number ? expires.TryGetDouble(out seconds)
                    : expires.ValueKind == JsonValueKind.String && double.TryParse(expires.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds);
                if (ok && seconds > 0 && seconds < TimeSpan.FromDays(365).TotalSeconds)
                {
                    var total = TimeSpan.FromSeconds(seconds);
                    var early = total - TokenRefreshMargin;
                    var half = total / 2;
                    lifetime = early > half ? early : half;
                }
            }

            var value = accessToken.GetString()!;
            redactor.Add(value);
            if (state is not null)
            {
                state.TokenByBasic = basic;
            }

            return new CachedToken(key, value, _time.GetUtcNow() + lifetime);
        }
    }

    private static JsonDocument? Parse(byte[] bytes)
    {
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
