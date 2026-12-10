using System.Text.Json;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>Dynamic client registration (RFC 7591).</summary>
internal sealed partial class OAuthAuthorizationServer
{
    /// <summary>
    /// <c>POST /oauth/register</c> (JSON), only while the pairing window is open and at most
    /// <see cref="OAuthServerOptions.RegistrationsPerMinute"/> a minute. Public clients
    /// (<c>none</c>) and confidential ones (<c>client_secret_post</c>, <c>client_secret_basic</c>,
    /// the RFC 7591 default) are accepted; every redirect URI must be on an allowed host.
    /// Fields other than those below are ignored and not echoed.
    /// </summary>
    private async Task RegisterAsync(HttpContext context)
    {
        if (PublicBaseUrl() is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!_pairing!.IsOpen)
        {
            await RegisterErrorAsync(context, StatusCodes.Status403Forbidden, "access_denied", "local-mcp registers clients only while its pairing window is open.", "pairing window closed").ConfigureAwait(false);
            return;
        }

        if (!_registrations.TryAcquire())
        {
            context.Response.Headers.RetryAfter = "60";
            await RegisterErrorAsync(context, StatusCodes.Status429TooManyRequests, "temporarily_unavailable", "Too many registrations. Try again in a minute.", "rate limited").ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(context, "application/json").ConfigureAwait(false);
        if (body is null)
        {
            await RegisterErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_client_metadata", "Send a JSON body of at most 16 KiB.", "bad body").ConfigureAwait(false);
            return;
        }

        var request = ParseRegistration(body, ExtraRedirectHosts());
        if (request.Error is { } error)
        {
            await RegisterErrorAsync(context, StatusCodes.Status400BadRequest, error.Code, error.Description, error.Description).ConfigureAwait(false);
            return;
        }

        NewOAuthRegistration created;
        try
        {
            created = await _store!.RegisterAsync(request.ClientName, request.RedirectUris!, request.Method, context.RequestAborted).ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.LimitExceeded)
        {
            await RegisterErrorAsync(context, StatusCodes.Status429TooManyRequests, "temporarily_unavailable", ex.Message, "too many pending registrations").ConfigureAwait(false);
            return;
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
        {
            await RegisterErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_redirect_uri", ex.Message, "redirect URI refused").ConfigureAwait(false);
            return;
        }
        catch (LocalMcpException ex)
        {
            LogStoreFailed(_logger, ex.Message);
            await RegisterErrorAsync(context, StatusCodes.Status500InternalServerError, "server_error", "local-mcp could not store the registration.", "store failed").ConfigureAwait(false);
            return;
        }

        var registration = created.Registration;
        var methodName = MethodName(registration.AuthMethod);
        LogRegistered(_logger, registration.ClientId, methodName);
        await WriteJsonAsync(context, StatusCodes.Status201Created, writer =>
        {
            writer.WriteString("client_id", registration.ClientId);
            writer.WriteNumber("client_id_issued_at", registration.RegisteredAt.ToUnixTimeSeconds());
            if (created.ClientSecret is { } secret)
            {
                writer.WriteString("client_secret", secret);
                writer.WriteNumber("client_secret_expires_at", 0);
            }

            if (!string.IsNullOrEmpty(registration.ClientName))
            {
                writer.WriteString("client_name", registration.ClientName);
            }

            WriteArray(writer, "redirect_uris", [.. registration.RedirectUris]);
            writer.WriteString("token_endpoint_auth_method", MethodName(registration.AuthMethod));
            WriteArray(writer, "grant_types", "authorization_code", "refresh_token");
            WriteArray(writer, "response_types", "code");
        }).ConfigureAwait(false);
    }

    /// <summary>Parses a registration request; every redirect URI must be on a built-in host or one of <paramref name="extraHosts"/>.</summary>
    internal static RegistrationRequest ParseRegistration(byte[] body, IReadOnlyList<string> extraHosts)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return RegistrationRequest.Fail("invalid_client_metadata", "The body is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return RegistrationRequest.Fail("invalid_client_metadata", "The body is not a JSON object.");
            }

            if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array)
            {
                return RegistrationRequest.Fail("invalid_redirect_uri", "redirect_uris is required.");
            }

            var redirectUris = new List<string>();
            foreach (var uri in uris.EnumerateArray())
            {
                if (uri.ValueKind != JsonValueKind.String || uri.GetString() is not { Length: > 0 } value)
                {
                    return RegistrationRequest.Fail("invalid_redirect_uri", "Every redirect URI must be a string.");
                }

                if (!OAuthRedirectHosts.IsAllowed(value, extraHosts))
                {
                    return RegistrationRequest.Fail(
                        "invalid_redirect_uri",
                        $"A redirect URI is not on a host local-mcp sends codes to ({OAuthRedirectHosts.Describe(extraHosts)}).");
                }

                redirectUris.Add(value);
            }

            if (redirectUris.Count is 0 or > OAuthGrantStore.MaxRedirectUris)
            {
                return RegistrationRequest.Fail("invalid_redirect_uri", $"Register between 1 and {OAuthGrantStore.MaxRedirectUris} redirect URIs.");
            }

            var method = OAuthClientAuthMethod.ClientSecretBasic; // RFC 7591, 2: the default.
            if (root.TryGetProperty("token_endpoint_auth_method", out var methodElement))
            {
                OAuthClientAuthMethod? parsed = methodElement.ValueKind != JsonValueKind.String ? null : methodElement.GetString() switch
                {
                    "none" => OAuthClientAuthMethod.None,
                    "client_secret_post" => OAuthClientAuthMethod.ClientSecretPost,
                    "client_secret_basic" => OAuthClientAuthMethod.ClientSecretBasic,
                    _ => null,
                };
                if (parsed is null)
                {
                    return RegistrationRequest.Fail("invalid_client_metadata", "token_endpoint_auth_method must be none, client_secret_post or client_secret_basic.");
                }

                method = parsed.Value;
            }

            if (root.TryGetProperty("grant_types", out var grants))
            {
                if (grants.ValueKind != JsonValueKind.Array
                    || grants.EnumerateArray().Any(g => g.ValueKind != JsonValueKind.String || g.GetString() is not ("authorization_code" or "refresh_token"))
                    || !grants.EnumerateArray().Any(g => g.GetString() == "authorization_code"))
                {
                    return RegistrationRequest.Fail("invalid_client_metadata", "grant_types may hold only authorization_code and refresh_token, and must hold authorization_code.");
                }
            }

            if (root.TryGetProperty("response_types", out var responses)
                && (responses.ValueKind != JsonValueKind.Array || responses.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String || r.GetString() != "code")))
            {
                return RegistrationRequest.Fail("invalid_client_metadata", "response_types may hold only code.");
            }

            string? name = null;
            if (root.TryGetProperty("client_name", out var clientName) && clientName.ValueKind == JsonValueKind.String)
            {
                name = OAuthText.CleanName(clientName.GetString());
            }

            return new RegistrationRequest(name, redirectUris, method, null);
        }
    }

    private static string MethodName(OAuthClientAuthMethod method) => method switch
    {
        OAuthClientAuthMethod.None => "none",
        OAuthClientAuthMethod.ClientSecretPost => "client_secret_post",
        _ => "client_secret_basic",
    };

    private Task RegisterErrorAsync(HttpContext context, int status, string error, string description, string reason)
    {
        LogRegisterRefused(_logger, reason);
        return WriteErrorAsync(context, status, error, description);
    }

    [LoggerMessage(EventId = 5330, Level = LogLevel.Information, Message = "OAuth: registration refused ({Reason}).")]
    private static partial void LogRegisterRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 5331, Level = LogLevel.Information, Message = "OAuth: client {ClientId} registered ({Method}).")]
    private static partial void LogRegistered(ILogger logger, string clientId, string method);

    internal sealed record RegistrationError(string Code, string Description);

    internal sealed record RegistrationRequest(string? ClientName, IReadOnlyList<string>? RedirectUris, OAuthClientAuthMethod Method, RegistrationError? Error)
    {
        public static RegistrationRequest Fail(string code, string description) => new(null, null, OAuthClientAuthMethod.None, new RegistrationError(code, description));
    }
}
