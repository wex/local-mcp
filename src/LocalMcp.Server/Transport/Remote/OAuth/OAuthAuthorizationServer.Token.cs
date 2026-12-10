using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>The token endpoint.</summary>
internal sealed partial class OAuthAuthorizationServer
{
    /// <summary>
    /// <c>POST /oauth/token</c> (form-encoded): <c>authorization_code</c> with PKCE S256 and
    /// <c>refresh_token</c> with rotation. Public clients send their <c>client_id</c>;
    /// registered confidential clients authenticate with <c>client_secret_basic</c> or
    /// <c>client_secret_post</c>.
    /// </summary>
    private async Task TokenAsync(HttpContext context)
    {
        if (PublicBaseUrl() is not { } baseUrl)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var body = await ReadBodyAsync(context, "application/x-www-form-urlencoded").ConfigureAwait(false);
        if (body is null)
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "Send a form-encoded body of at most 16 KiB.", "bad body").ConfigureAwait(false);
            return;
        }

        Dictionary<string, StringValues> form;
        try
        {
            using var reader = new FormReader(Encoding.UTF8.GetString(body)) { ValueCountLimit = 32, KeyLengthLimit = 64, ValueLengthLimit = 4096 };
            form = reader.ReadForm();
        }
        catch (InvalidDataException)
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "The form could not be read.", "bad form").ConfigureAwait(false);
            return;
        }

        if (form.Values.Any(v => v.Count > 1))
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "A parameter appears more than once.", "repeated parameter").ConfigureAwait(false);
            return;
        }

        string? Field(string name) => form.TryGetValue(name, out var value) ? value.ToString() : null;

        var client = await AuthenticateClientAsync(context, Field("client_id"), Field("client_secret")).ConfigureAwait(false);
        if (client.Error is { } failure)
        {
            await TokenErrorAsync(context, failure.Status, failure.Error, failure.Description, failure.Reason).ConfigureAwait(false);
            return;
        }

        var clientId = client.ClientId!;
        var expected = ExpectedResource(baseUrl);
        var resource = Field("resource");
        string? canonical = null;
        if (resource is not null && ((canonical = OAuthResource.Canonical(resource)) is null || !string.Equals(canonical, expected, StringComparison.Ordinal)))
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_target", "The resource is not this server's MCP endpoint.", "wrong resource").ConfigureAwait(false);
            return;
        }

        try
        {
            switch (Field("grant_type"))
            {
                case "authorization_code":
                    await ExchangeCodeAsync(context, clientId, Field("code"), Field("code_verifier"), Field("redirect_uri"), canonical).ConfigureAwait(false);
                    break;
                case "refresh_token":
                    await RefreshAsync(context, clientId, Field("refresh_token"), canonical).ConfigureAwait(false);
                    break;
                case null:
                    await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "grant_type is missing.", "no grant type").ConfigureAwait(false);
                    break;
                default:
                    await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "unsupported_grant_type", "Only authorization_code and refresh_token are supported.", "unsupported grant type").ConfigureAwait(false);
                    break;
            }
        }
        catch (LocalMcpException ex)
        {
            LogStoreFailed(_logger, ex.Message);
            await TokenErrorAsync(context, StatusCodes.Status500InternalServerError, "server_error", "local-mcp could not store the grant.", "store failed").ConfigureAwait(false);
        }
    }

    private async Task ExchangeCodeAsync(HttpContext context, string clientId, string? code, string? verifier, string? redirectUri, string? resource)
    {
        var (result, grant) = _codes.Redeem(code);
        if (result == CodeRedemption.Replayed)
        {
            // OAuth 2.1, 4.1.3: a code used twice revokes what it was exchanged for.
            if (grant?.FamilyId is { } family)
            {
                await _store!.RevokeFamilyAsync(family, context.RequestAborted).ConfigureAwait(false);
            }

            LogCodeReplayed(_logger);
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The authorization code is invalid.", "code replayed").ConfigureAwait(false);
            return;
        }

        if (result != CodeRedemption.Redeemed || grant is null)
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The authorization code is invalid.", "unknown or expired code").ConfigureAwait(false);
            return;
        }

        if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal)
            || (redirectUri is not null && !string.Equals(grant.RedirectUri, redirectUri, StringComparison.Ordinal))
            || (resource is not null && !string.Equals(grant.Resource, resource, StringComparison.Ordinal)))
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The authorization code is invalid.", "code bound to another client, redirect URI or resource").ConfigureAwait(false);
            return;
        }

        if (verifier is null || !IsCodeVerifier(verifier) || !VerifierMatches(verifier, grant.CodeChallenge))
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The code verifier does not match.", "PKCE verification failed").ConfigureAwait(false);
            return;
        }

        var tokens = await _store!.IssueAsync(grant.PrincipalId, clientId, grant.Resource, context.RequestAborted).ConfigureAwait(false);
        if (tokens is null)
        {
            await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The client has been revoked.", "client revoked").ConfigureAwait(false);
            return;
        }

        grant.FamilyId = tokens.FamilyId;
        LogTokensIssued(_logger, tokens.Client.Label, "authorization_code");
        await WriteTokensAsync(context, tokens).ConfigureAwait(false);
    }

    private async Task RefreshAsync(HttpContext context, string clientId, string? refreshToken, string? resource)
    {
        var result = await _store!.RefreshAsync(refreshToken, clientId, resource, context.RequestAborted).ConfigureAwait(false);
        switch (result.Status)
        {
            case OAuthRefreshStatus.Issued:
                if (result.Retried)
                {
                    LogRefreshRetried(_logger, result.Tokens!.Client.Label);
                }

                LogTokensIssued(_logger, result.Tokens!.Client.Label, "refresh_token");
                await WriteTokensAsync(context, result.Tokens).ConfigureAwait(false);
                break;
            case OAuthRefreshStatus.Reused:
                LogRefreshReused(_logger);
                await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The refresh token is invalid.", "rotated refresh token reused; grant revoked").ConfigureAwait(false);
                break;
            default:
                await TokenErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The refresh token is invalid.", "invalid refresh token").ConfigureAwait(false);
                break;
        }
    }

    private static Task WriteTokensAsync(HttpContext context, OAuthTokens tokens) =>
        WriteJsonAsync(context, StatusCodes.Status200OK, writer =>
        {
            writer.WriteString("access_token", tokens.AccessToken);
            writer.WriteString("token_type", "Bearer");
            writer.WriteNumber("expires_in", (long)tokens.AccessTokenLifetime.TotalSeconds);
            writer.WriteString("refresh_token", tokens.RefreshToken);
        });

    /// <summary>
    /// Who is calling: a metadata-document client (public, no secret), or a registered client
    /// (public: no secret; confidential: its secret, by Basic header or form, not both).
    /// </summary>
    private async Task<(string? ClientId, TokenFailure? Error)> AuthenticateClientAsync(HttpContext context, string? formClientId, string? formSecret)
    {
        string? clientId = formClientId;
        string? secret = formSecret;
        var header = (string?)context.Request.Headers.Authorization;
        if (!string.IsNullOrEmpty(header))
        {
            if (!TryReadBasic(header, out var basicId, out var basicSecret))
            {
                return (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "unreadable Authorization header"));
            }

            if (formSecret is not null || (formClientId is not null && !string.Equals(formClientId, basicId, StringComparison.Ordinal)))
            {
                return (null, new TokenFailure(StatusCodes.Status400BadRequest, "invalid_request", "Use one client authentication method.", "two client authentication methods"));
            }

            clientId = basicId;
            secret = basicSecret;
        }

        if (string.IsNullOrEmpty(clientId))
        {
            return (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "no client id"));
        }

        if (clientId.StartsWith("https://", StringComparison.Ordinal))
        {
            // A metadata-document client is public: it has no secret to present.
            return secret is null
                ? (clientId, null)
                : (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "secret from a public client"));
        }

        var registration = clientId.Length > 128 ? null : await _store!.FindRegistrationAsync(clientId, context.RequestAborted).ConfigureAwait(false);
        if (registration is null)
        {
            return (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "unknown client"));
        }

        if (!registration.IsConfidential)
        {
            return secret is null
                ? (clientId, null)
                : (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "secret from a public client"));
        }

        return await _store!.VerifyClientSecretAsync(clientId, secret, context.RequestAborted).ConfigureAwait(false)
            ? (clientId, null)
            : (null, new TokenFailure(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.", "wrong or missing client secret"));
    }

    /// <summary>Reads <c>Basic base64(urlencode(id):urlencode(secret))</c> (RFC 6749, 2.3.1).</summary>
    internal static bool TryReadBasic(string header, out string clientId, out string secret)
    {
        clientId = secret = string.Empty;
        if (!AuthenticationHeaderValue.TryParse(header, out var value)
            || !string.Equals(value.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || value.Parameter is not { Length: > 0 and <= 1024 } parameter)
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
        }
        catch (FormatException)
        {
            return false;
        }

        var colon = decoded.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return false;
        }

        clientId = Uri.UnescapeDataString(decoded[..colon].Replace('+', ' '));
        secret = Uri.UnescapeDataString(decoded[(colon + 1)..].Replace('+', ' '));
        return clientId.Length > 0;
    }

    /// <summary>A PKCE code verifier: 43 to 128 unreserved characters (RFC 7636, 4.1).</summary>
    internal static bool IsCodeVerifier(string verifier) => CodeVerifier().IsMatch(verifier);

    internal static bool VerifierMatches(string verifier, string challenge)
    {
        var computed = OAuthRandom.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    private Task TokenErrorAsync(HttpContext context, int status, string error, string description, string reason)
    {
        LogTokenRefused(_logger, reason);
        return WriteErrorAsync(context, status, error, description);
    }

    [GeneratedRegex("^[A-Za-z0-9._~-]{43,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeVerifier();

    [LoggerMessage(EventId = 5320, Level = LogLevel.Information, Message = "OAuth: token request refused ({Reason}).")]
    private static partial void LogTokenRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 5321, Level = LogLevel.Information, Message = "OAuth: tokens issued to '{Label}' ({GrantType}).")]
    private static partial void LogTokensIssued(ILogger logger, string label, string grantType);

    [LoggerMessage(EventId = 5322, Level = LogLevel.Warning, Message = "OAuth: an authorization code was used twice; the grant issued for it is revoked.")]
    private static partial void LogCodeReplayed(ILogger logger);

    [LoggerMessage(EventId = 5323, Level = LogLevel.Warning, Message = "OAuth: a rotated refresh token was presented again; its grant is revoked.")]
    private static partial void LogRefreshReused(ILogger logger);

    [LoggerMessage(EventId = 5324, Level = LogLevel.Information, Message = "OAuth: '{Label}' retried a refresh with its previous refresh token within the grace period; the unused newer one is revoked.")]
    private static partial void LogRefreshRetried(ILogger logger, string label);

        private sealed record TokenFailure(int Status, string Error, string Description, string Reason);
}
