using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>The authorization endpoint and the desktop consent behind it.</summary>
internal sealed partial class OAuthAuthorizationServer
{
    private const int MaxStateLength = 1024;

    private const string StartAgain = "Start connecting again from the client.";

    /// <summary>
    /// <c>GET /oauth/authorize</c>. Until the client and redirect URI are validated, every
    /// problem is a plain page and nothing is redirected (OAuth 2.1, 4.1.2.1); after that,
    /// problems go back to the client as error redirects with <c>state</c> and <c>iss</c>.
    /// </summary>
    private async Task AuthorizeAsync(HttpContext context)
    {
        if (PublicBaseUrl() is not { } baseUrl)
        {
            await RefuseAsync(context, StatusCodes.Status404NotFound, "Not available", "Remote access is not set up in local-mcp.", "not set up").ConfigureAwait(false);
            return;
        }

        if (!_pairing!.IsOpen)
        {
            await RefuseAsync(
                context,
                StatusCodes.Status403Forbidden,
                "Not accepting new connections",
                "local-mcp connects a new client only while its pairing window is open. In local-mcp, open Clients and choose to connect a client, then start connecting again.",
                "pairing window closed").ConfigureAwait(false);
            return;
        }

        if (_consent is null)
        {
            await RefuseAsync(context, StatusCodes.Status503ServiceUnavailable, "Not available", "local-mcp cannot ask for approval right now.", "no consent service").ConfigureAwait(false);
            return;
        }

        var query = context.Request.Query;
        if (query.Any(p => p.Value.Count > 1))
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Invalid request", "A parameter appears more than once. " + StartAgain, "repeated parameter").ConfigureAwait(false);
            return;
        }

        var clientId = (string?)query["client_id"];
        var redirectUri = (string?)query["redirect_uri"];
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(redirectUri))
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Invalid request", "The request names no client or no redirect URI. " + StartAgain, "client_id or redirect_uri missing").ConfigureAwait(false);
            return;
        }

        var client = await ResolveClientAsync(clientId, context.RequestAborted).ConfigureAwait(false);
        if (client.Client is not { } known)
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Unknown client", client.Problem!, "client not accepted: " + client.Problem).ConfigureAwait(false);
            return;
        }

        // The current list: a host the user took off stops its clients here, at their next authorization.
        var extraHosts = ExtraRedirectHosts();
        if (!known.RedirectUris.Contains(redirectUri, StringComparer.Ordinal) || OAuthRedirectHosts.Host(redirectUri, extraHosts) is not { } redirectHost)
        {
            await RefuseAsync(
                context,
                StatusCodes.Status400BadRequest,
                "Redirect not allowed",
                $"The redirect URI is not registered for this client, or is not on a host local-mcp sends codes to ({OAuthRedirectHosts.Describe(extraHosts)}).",
                "redirect URI not allowed").ConfigureAwait(false);
            return;
        }

        var state = (string?)query["state"];
        if (state is { Length: > MaxStateLength })
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "Invalid request", "The state parameter is too long.", "state too long").ConfigureAwait(false);
            return;
        }

        // The redirect URI is now trusted: errors go back to the client.
        var issuer = IssuerText(baseUrl);
        if (!string.Equals(query["response_type"], "code", StringComparison.Ordinal))
        {
            RedirectError(context, redirectUri, "unsupported_response_type", "Only response_type=code is supported.", state, issuer, "response type");
            return;
        }

        var challenge = (string?)query["code_challenge"];
        if (!string.Equals(query["code_challenge_method"], "S256", StringComparison.Ordinal) || challenge is null || !IsS256Challenge(challenge))
        {
            RedirectError(context, redirectUri, "invalid_request", "PKCE with code_challenge_method=S256 is required.", state, issuer, "PKCE missing or not S256");
            return;
        }

        var expected = ExpectedResource(baseUrl);
        var resource = OAuthResource.Canonical((string?)query["resource"]);
        if (resource is null || !string.Equals(resource, expected, StringComparison.Ordinal))
        {
            RedirectError(context, redirectUri, "invalid_target", "The resource parameter must name this server's MCP endpoint.", state, issuer, "resource missing or wrong");
            return;
        }

        var browser = OAuthRandom.Token(32);
        var pending = new PendingAuthorization
        {
            RequestId = OAuthRandom.Token(32),
            BrowserHash = Sha256(browser),
            ShortCode = OAuthRandom.ShortCode(),
            ClientId = known.ClientId,
            ClientName = known.Name,
            RedirectUri = redirectUri,
            RedirectHost = redirectHost,
            State = state,
            CodeChallenge = challenge,
            Resource = resource,
            Issuer = issuer,
            LastSeen = _time.GetUtcNow(),
        };

        lock (_gate)
        {
            if (_pending is { Outcome.Task.IsCompleted: false })
            {
                pending = null;
            }
            else
            {
                _pending = pending;
            }
        }

        if (pending is null)
        {
            await RefuseAsync(
                context,
                StatusCodes.Status409Conflict,
                "Another request is waiting",
                "Another client is waiting for approval in local-mcp. Answer or close that request first, then start connecting again.",
                "another consent pending").ConfigureAwait(false);
            return;
        }

        pending.AbandonTimer = _time.CreateTimer(CheckAbandoned, pending, _options.AbandonCheckInterval, _options.AbandonCheckInterval);
        _ = RunConsentAsync(pending);

        context.Response.Cookies.Append(BrowserCookie, browser, new CookieOptions
        {
            Secure = true,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            IsEssential = true,
        });
        LogConsentRequested(_logger, pending.ClientName, redirectHost);
        await OAuthPages.WriteAsync(
            context,
            StatusCodes.Status200OK,
            "Approve in local-mcp",
            [
                $"{pending.ClientName} wants to connect to local-mcp and send results to {redirectHost}.",
                "Approve it in the local-mcp window on your computer if the code there is the same as this one. This page continues by itself.",
            ],
            pending.ShortCode,
            WaitUrl(pending)).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET /oauth/authorize/wait</c>: held open until the user decides or a slice passes, then
    /// either redirects to the client (once) or shows the waiting page again.
    /// </summary>
    private async Task WaitAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var requestId = query["request"].Count == 1 ? (string?)query["request"] : null;
        PendingAuthorization? pending;
        lock (_gate)
        {
            pending = _pending;
        }

        if (pending is null || requestId is null || !FixedEquals(requestId, pending.RequestId))
        {
            await RefuseAsync(context, StatusCodes.Status404NotFound, "Request not found", "This request is no longer waiting. " + StartAgain, "wait for unknown request").ConfigureAwait(false);
            return;
        }

        if (context.Request.Cookies[BrowserCookie] is not { Length: > 0 and <= 128 } browser
            || !CryptographicOperations.FixedTimeEquals(Sha256(browser), pending.BrowserHash))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "Wrong browser", "This request was started in another browser. " + StartAgain, "wait from another browser").ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref pending.ActivePolls);
        string? location = null;
        try
        {
            location = await pending.Outcome.Task.WaitAsync(_options.WaitSlice, _time, context.RequestAborted).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Not decided yet: show the page again below.
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            pending.LastSeen = _time.GetUtcNow();
            Interlocked.Decrement(ref pending.ActivePolls);
        }

        if (location is null)
        {
            await OAuthPages.WriteAsync(
                context,
                StatusCodes.Status200OK,
                "Approve in local-mcp",
                ["Waiting for approval in the local-mcp window on your computer. This page continues by itself."],
                pending.ShortCode,
                WaitUrl(pending)).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Exchange(ref pending.Delivered, 1) != 0)
        {
            await RefuseAsync(context, StatusCodes.Status410Gone, "Already answered", "This request has already been answered.", "outcome already delivered").ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_pending, pending))
            {
                _pending = null;
            }
        }

        context.Response.Cookies.Delete(BrowserCookie, new CookieOptions { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
        OAuthPages.NoStore(context.Response);
        context.Response.StatusCode = StatusCodes.Status302Found;
        context.Response.Headers.Location = location;
    }

    /// <summary>Asks the user on the desktop and turns the answer into the redirect the browser gets.</summary>
    private async Task RunConsentAsync(PendingAuthorization pending)
    {
        string location;
        try
        {
            location = await DecideAsync(pending).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever fails, the browser gets a refusal rather than hanging.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogConsentFailed(_logger, ex.GetType().Name);
            location = ErrorLocation(pending.RedirectUri, "server_error", "local-mcp could not complete the request.", pending.State, pending.Issuer);
        }

        pending.AbandonTimer?.Dispose();
        pending.Outcome.TrySetResult(location);
    }

    private async Task<string> DecideAsync(PendingAuthorization pending)
    {
        var request = new ConsentRequest(pending.ClientName, pending.ClientId, pending.RedirectHost, pending.ShortCode);
        ConsentDecision decision;
        string? why = null;
        using (var timeout = new CancellationTokenSource(_options.ConsentTimeout, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, pending.Cancel.Token, _shutdown.Token))
        {
            try
            {
                decision = await _consent!.RequestAsync(request, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                decision = ConsentDecision.Denied;
                why = timeout.IsCancellationRequested ? "The request was not approved in time." : "The request was cancelled.";
            }
        }

        if (!decision.Approved || pending.Cancel.IsCancellationRequested || !_pairing!.IsOpen)
        {
            LogConsentDenied(_logger, pending.ClientName, why ?? (decision.Approved ? "cancelled" : "denied"));
            return ErrorLocation(pending.RedirectUri, "access_denied", why ?? "The request was not approved.", pending.State, pending.Issuer);
        }

        var label = ClientTokenLabels.Check(decision.Label) is null ? decision.Label! : DefaultLabel(pending.RedirectHost);
        var client = await _store!.ApproveAsync(
            pending.ClientId,
            pending.ClientName,
            pending.RedirectUri,
            label,
            decision.Policy ?? ClientPolicy.RemoteDefault,
            CancellationToken.None).ConfigureAwait(false);
        _pairing.Close();
        var code = _codes.Issue(new CodeGrant
        {
            PrincipalId = client.Id,
            ClientId = pending.ClientId,
            RedirectUri = pending.RedirectUri,
            CodeChallenge = pending.CodeChallenge,
            Resource = pending.Resource,
            ExpiresAt = _time.GetUtcNow() + _options.CodeLifetime,
        });
        LogConsentApproved(_logger, client.Label, pending.RedirectHost);
        return AppendQuery(pending.RedirectUri, [("code", code), ("state", pending.State), ("iss", pending.Issuer)]);
    }

    /// <summary>A label from the redirect host when the dialog gave none that is valid, e.g. <c>chatgpt.com</c>.</summary>
    private static string DefaultLabel(string redirectHost) =>
        ClientTokenLabels.Check(redirectHost) is null ? redirectHost : "oauth-client";

    /// <summary>Closes the consent dialog of a browser that stopped polling.</summary>
    private void CheckAbandoned(object? state)
    {
        var pending = (PendingAuthorization)state!;
        if (pending.Outcome.Task.IsCompleted || Volatile.Read(ref pending.ActivePolls) > 0)
        {
            return;
        }

        if (_time.GetUtcNow() - pending.LastSeen >= _options.AbandonAfter)
        {
            LogAbandoned(_logger, pending.ClientName);
            TryCancel(pending);
        }
    }

    /// <summary>The pairing window closed (by the user or its timer): a waiting consent is cancelled.</summary>
    private void OnPairingChanged(object? sender, EventArgs e)
    {
        if (_pairing!.IsOpen)
        {
            return;
        }

        PendingAuthorization? pending;
        lock (_gate)
        {
            pending = _pending;
        }

        if (pending is { Outcome.Task.IsCompleted: false })
        {
            TryCancel(pending);
        }
    }

    private static void TryCancel(PendingAuthorization pending)
    {
        try
        {
            pending.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already decided.
        }
    }

    private async Task<(ResolvedClient? Client, string? Problem)> ResolveClientAsync(string clientId, CancellationToken cancellationToken)
    {
        if (clientId.StartsWith("https://", StringComparison.Ordinal))
        {
            if (!_metadataFetches.TryAcquire())
            {
                return (null, "Too many connection attempts. Wait a minute and try again.");
            }

            var result = await _metadata.GetAsync(clientId, cancellationToken).ConfigureAwait(false);
            if (result.Metadata is not { } metadata)
            {
                LogMetadataRefused(_logger, result.Problem ?? "unknown");
                return (null, result.Problem ?? "The client's metadata document could not be used.");
            }

            var name = metadata.ClientName ?? new Uri(clientId).IdnHost;
            return (new ResolvedClient(clientId, name, metadata.RedirectUris), null);
        }

        if (clientId.Length > 128)
        {
            return (null, "The client is not known to local-mcp.");
        }

        var registration = await _store!.FindRegistrationAsync(clientId, cancellationToken).ConfigureAwait(false);
        return registration is null
            ? (null, "The client is not known to local-mcp. Register it again, or use its metadata document.")
            : (new ResolvedClient(registration.ClientId, string.IsNullOrEmpty(registration.ClientName) ? "Unnamed client" : registration.ClientName, registration.RedirectUris), null);
    }

    private async Task RefuseAsync(HttpContext context, int status, string title, string message, string reason)
    {
        LogAuthorizeRefused(_logger, reason);
        await OAuthPages.WriteAsync(context, status, title, [message]).ConfigureAwait(false);
    }

    private void RedirectError(HttpContext context, string redirectUri, string error, string description, string? state, string issuer, string reason)
    {
        LogAuthorizeRefused(_logger, reason);
        OAuthPages.NoStore(context.Response);
        context.Response.StatusCode = StatusCodes.Status302Found;
        context.Response.Headers.Location = ErrorLocation(redirectUri, error, description, state, issuer);
    }

    private static string ErrorLocation(string redirectUri, string error, string description, string? state, string issuer) =>
        AppendQuery(redirectUri, [("error", error), ("error_description", description), ("state", state), ("iss", issuer)]);

    /// <summary>Adds parameters to a redirect URI, keeping any query it already has.</summary>
    internal static string AppendQuery(string redirectUri, IEnumerable<(string Name, string? Value)> parameters)
    {
        var builder = new StringBuilder(redirectUri);
        var separator = redirectUri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in parameters)
        {
            if (value is null)
            {
                continue;
            }

            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return builder.ToString();
    }

    private static string WaitUrl(PendingAuthorization pending) => $"{WaitPath}?request={pending.RequestId}";

    /// <summary>An S256 challenge: base64url of 32 bytes, 43 characters.</summary>
    internal static bool IsS256Challenge(string challenge) => S256Challenge().IsMatch(challenge);

    private static byte[] Sha256(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Sha256(a), Sha256(b));

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex S256Challenge();

    [LoggerMessage(EventId = 5310, Level = LogLevel.Information, Message = "OAuth: authorization refused ({Reason}).")]
    private static partial void LogAuthorizeRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 5311, Level = LogLevel.Information, Message = "OAuth: asking the user whether '{ClientName}' may connect (codes go to {RedirectHost}).")]
    private static partial void LogConsentRequested(ILogger logger, string clientName, string redirectHost);

    [LoggerMessage(EventId = 5312, Level = LogLevel.Information, Message = "OAuth: the user approved '{Label}' (codes go to {RedirectHost}).")]
    private static partial void LogConsentApproved(ILogger logger, string label, string redirectHost);

    [LoggerMessage(EventId = 5313, Level = LogLevel.Information, Message = "OAuth: '{ClientName}' was not approved: {Reason}")]
    private static partial void LogConsentDenied(ILogger logger, string clientName, string reason);

    [LoggerMessage(EventId = 5314, Level = LogLevel.Warning, Message = "OAuth: the consent request failed ({ExceptionType}).")]
    private static partial void LogConsentFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 5315, Level = LogLevel.Information, Message = "OAuth: the browser waiting for '{ClientName}' went away; the consent request is closed.")]
    private static partial void LogAbandoned(ILogger logger, string clientName);

    [LoggerMessage(EventId = 5316, Level = LogLevel.Information, Message = "OAuth: client metadata document refused: {Reason}")]
    private static partial void LogMetadataRefused(ILogger logger, string reason);

    private sealed record ResolvedClient(string ClientId, string Name, IReadOnlyList<string> RedirectUris);

    /// <summary>One authorization waiting for the user. At most one exists at a time.</summary>
    private sealed class PendingAuthorization
    {
#pragma warning disable CA1051 // Fields for Interlocked.
        public int ActivePolls;
        public int Delivered;
#pragma warning restore CA1051

        public required string RequestId { get; init; }

        public required byte[] BrowserHash { get; init; }

        public required string ShortCode { get; init; }

        public required string ClientId { get; init; }

        public required string ClientName { get; init; }

        public required string RedirectUri { get; init; }

        public required string RedirectHost { get; init; }

        public required string? State { get; init; }

        public required string CodeChallenge { get; init; }

        public required string Resource { get; init; }

        public required string Issuer { get; init; }

        public DateTimeOffset LastSeen { get; set; }

        public ITimer? AbandonTimer { get; set; }

        public CancellationTokenSource Cancel { get; } = new();

        /// <summary>The URL the browser is sent to once the user has decided.</summary>
        public TaskCompletionSource<string> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override string ToString() => $"authorization for {ClientName}";
    }
}
