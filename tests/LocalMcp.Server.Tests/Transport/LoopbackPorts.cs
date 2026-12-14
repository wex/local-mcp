using System.Globalization;
using System.Net;
using LocalMcp.Server.Tests.Transport.Http;

namespace LocalMcp.Server.Tests.Transport;

/// <summary>
/// Starts a test listener on a free loopback port and tries another port when the chosen one
/// was taken before the listener bound it.
/// </summary>
/// <remarks>
/// The listeners bind a port chosen in their settings, so a test picks one with
/// <see cref="HttpTestServer.FreePort"/>, which binds port 0 and closes it again. Under load
/// (the whole solution's tests at once) the port can go to someone else before the listener
/// binds it: another test's listener, or the local end of an outgoing loopback connection, since
/// both draw from the same dynamic port range. The listener then reports <c>Failed</c> and the
/// test's client gets "connection refused". This was seen in stress runs; see WP 11F.
/// </remarks>
internal static class LoopbackPorts
{
    /// <summary>Ports tried before giving up. A clash is rare; ten in a row means something else is wrong.</summary>
    public const int Attempts = 10;

    /// <summary>
    /// Calls <paramref name="tryBindAsync"/> with a port that is free right now until it reports
    /// that the listener is bound there.
    /// </summary>
    /// <param name="tryBindAsync">Starts (or moves) the listener to the port; true when it is bound there.</param>
    /// <param name="describeFailure">The listener's own reason, for the message when every port failed.</param>
    /// <param name="pickPort">Where the ports come from; <see cref="HttpTestServer.FreePort"/> unless a test of this class says otherwise.</param>
    /// <returns>The port the listener is bound to.</returns>
    public static async Task<int> BindAsync(Func<int, Task<bool>> tryBindAsync, Func<string> describeFailure, Func<int>? pickPort = null)
    {
        pickPort ??= HttpTestServer.FreePort;
        var tried = new List<int>();
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var port = pickPort();
            if (await tryBindAsync(port))
            {
                return port;
            }

            tried.Add(port);
        }

        throw new InvalidOperationException(string.Create(
            CultureInfo.InvariantCulture,
            $"The listener could not bind any of the free ports {string.Join(", ", tried)}: {describeFailure()}"));
    }

    /// <summary>
    /// Asserts that nothing accepts <paramref name="request"/> (which carries a token only this
    /// test's listener knows) after that listener was stopped: the connection is refused, or
    /// someone else answers and refuses the token. Once the port is released, another test's
    /// listener may bind it at once, so "connection refused" alone is not a safe check.
    /// </summary>
    public static async Task AssertNotAcceptedAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (HttpRequestException)
        {
            return;
        }

        using (response)
        {
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
    }
}
