using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// The few Cloudflare API v4 calls a named tunnel needs (zones, <c>cfd_tunnel</c>, its
/// configuration and token, DNS records). The API token goes only into the
/// <c>Authorization</c> header of each request; it is never stored on the client, logged or
/// put in a message. Failures throw <see cref="LocalMcpException"/>
/// (<see cref="ErrorCode.ConnectionFailed"/>) with Cloudflare's own reason.
/// </summary>
internal sealed class CloudflareApi(HttpClient http, Uri? baseAddress = null)
{
    public static readonly Uri DefaultBaseAddress = new("https://api.cloudflare.com/client/v4/");

    private readonly Uri _base = baseAddress ?? DefaultBaseAddress;

    /// <summary>The zone <paramref name="hostname"/> is in (the longest matching zone name) and its account.</summary>
    public async Task<(string ZoneId, string AccountId, string ZoneName)> FindZoneAsync(string token, string hostname, CancellationToken ct)
    {
        var labels = hostname.Split('.');
        for (var i = 0; i < labels.Length - 1; i++)
        {
            var name = string.Join('.', labels[i..]);
            var result = await SendAsync(token, HttpMethod.Get, $"zones?name={Uri.EscapeDataString(name)}", null, "look up the domain", ct).ConfigureAwait(false);
            if (result is JsonArray { Count: > 0 } zones && zones[0] is JsonObject zone
                && Str(zone, "id") is { } id && zone["account"] is JsonObject account && Str(account, "id") is { } accountId)
            {
                return (id, accountId, name);
            }
        }

        throw new LocalMcpException(
            ErrorCode.ConnectionFailed,
            $"No Cloudflare zone for {hostname} was found with this API token. The domain must be on Cloudflare, and the token needs Zone Read, DNS Edit and Cloudflare Tunnel Edit for it.");
    }

    /// <summary>The id of the account's tunnel named <paramref name="name"/> that is not deleted, or null.</summary>
    public async Task<string?> FindTunnelAsync(string token, string accountId, string name, CancellationToken ct)
    {
        var result = await SendAsync(
            token,
            HttpMethod.Get,
            $"accounts/{Uri.EscapeDataString(accountId)}/cfd_tunnel?is_deleted=false&name={Uri.EscapeDataString(name)}",
            null,
            "list the tunnels",
            ct).ConfigureAwait(false);
        return result is JsonArray tunnels
            ? tunnels.OfType<JsonObject>().Where(t => Str(t, "name") == name && t["deleted_at"] is null).Select(t => Str(t, "id")).FirstOrDefault(id => id is not null)
            : null;
    }

    /// <summary>Creates a remotely managed tunnel (its routes are kept at Cloudflare) and returns its id.</summary>
    public async Task<string> CreateTunnelAsync(string token, string accountId, string name, CancellationToken ct)
    {
        var body = new JsonObject { ["name"] = name, ["config_src"] = "cloudflare" };
        var result = await SendAsync(token, HttpMethod.Post, $"accounts/{Uri.EscapeDataString(accountId)}/cfd_tunnel", body, "create the tunnel", ct).ConfigureAwait(false);
        return result is JsonObject tunnel && Str(tunnel, "id") is { } id
            ? id
            : throw Unexpected("create the tunnel");
    }

    /// <summary>The tunnel's run token (a secret: the caller stores it with DPAPI and passes it only as <c>TUNNEL_TOKEN</c>).</summary>
    public async Task<string> GetTunnelTokenAsync(string token, string accountId, string tunnelId, CancellationToken ct)
    {
        var result = await SendAsync(
            token,
            HttpMethod.Get,
            $"accounts/{Uri.EscapeDataString(accountId)}/cfd_tunnel/{Uri.EscapeDataString(tunnelId)}/token",
            null,
            "get the tunnel's token",
            ct).ConfigureAwait(false);
        return result is JsonValue value && value.TryGetValue<string>(out var runToken) && runToken.Length > 0
            ? runToken
            : throw Unexpected("get the tunnel's token");
    }

    /// <summary>Routes <c>https://hostname</c> to <c>http://127.0.0.1:port</c> and everything else to 404.</summary>
    public async Task ConfigureIngressAsync(string token, string accountId, string tunnelId, string hostname, int port, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["ingress"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["hostname"] = hostname,
                        ["service"] = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}"),
                    },
                    new JsonObject { ["service"] = "http_status:404" },
                },
            },
        };
        await SendAsync(
            token,
            HttpMethod.Put,
            $"accounts/{Uri.EscapeDataString(accountId)}/cfd_tunnel/{Uri.EscapeDataString(tunnelId)}/configurations",
            body,
            "set the tunnel's route",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes <paramref name="hostname"/> a proxied CNAME to the tunnel. An existing record that
    /// already points at the tunnel is kept; any other record for the name is left alone and
    /// the setup fails, so the app never overwrites the user's DNS.
    /// </summary>
    public async Task EnsureDnsAsync(string token, string zoneId, string hostname, string tunnelId, CancellationToken ct)
    {
        var target = tunnelId + ".cfargotunnel.com";
        var existing = await SendAsync(
            token,
            HttpMethod.Get,
            $"zones/{Uri.EscapeDataString(zoneId)}/dns_records?name={Uri.EscapeDataString(hostname)}",
            null,
            "read the DNS records",
            ct).ConfigureAwait(false);
        if (existing is JsonArray { Count: > 0 } records)
        {
            var ours = records.OfType<JsonObject>().Any(r =>
                string.Equals(Str(r, "type"), "CNAME", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Str(r, "content"), target, StringComparison.OrdinalIgnoreCase));
            if (ours)
            {
                return;
            }

            throw new LocalMcpException(
                ErrorCode.ConnectionFailed,
                $"{hostname} already has a DNS record at Cloudflare. local-mcp does not change existing records: remove it in the Cloudflare dashboard or choose another host name.");
        }

        var body = new JsonObject
        {
            ["type"] = "CNAME",
            ["name"] = hostname,
            ["content"] = target,
            ["proxied"] = true,
            ["comment"] = "local-mcp tunnel",
        };
        await SendAsync(token, HttpMethod.Post, $"zones/{Uri.EscapeDataString(zoneId)}/dns_records", body, "add the DNS record", ct).ConfigureAwait(false);
    }

    private async Task<JsonNode?> SendAsync(string token, HttpMethod method, string path, JsonObject? body, string what, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_base, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new LocalMcpException(ErrorCode.ConnectionFailed, $"Cloudflare could not be reached to {what}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.ConnectionFailed, $"Cloudflare did not answer in time to {what}.", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonObject? envelope = null;
            try
            {
                envelope = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
            }

            var success = envelope?["success"] is JsonValue ok && ok.TryGetValue<bool>(out var s) && s;
            if (response.IsSuccessStatusCode && success)
            {
                return envelope!["result"];
            }

            var reasons = envelope?["errors"] is JsonArray errors
                ? string.Join("; ", errors.OfType<JsonObject>().Select(e => $"{Str(e, "message") ?? "error"} ({e["code"]?.ToJsonString() ?? "?"})"))
                : string.Empty;
            var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? " Check that the API token is valid and has Cloudflare Tunnel Edit, DNS Edit and Zone Read for this domain."
                : string.Empty;
            throw new LocalMcpException(
                ErrorCode.ConnectionFailed,
                string.Create(CultureInfo.InvariantCulture, $"Cloudflare refused to {what} (HTTP {(int)response.StatusCode}){(reasons.Length > 0 ? ": " + Shorten(reasons) : ".")}{hint}"));
        }
    }

    private static string? Str(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Shorten(string text) => text.Length <= 400 ? text : text[..400] + "...";

    private static LocalMcpException Unexpected(string what) =>
        new(ErrorCode.ConnectionFailed, $"Cloudflare's answer when trying to {what} was not understood.");
}
