using System.Globalization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>One remote client in the list: a remote token or an OAuth client. Never a token value.</summary>
internal sealed class RemoteClientRow
{
    public RemoteClientRow(ClientToken token, ClientPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(token);
        Id = token.Id;
        Label = token.Label;
        IsOAuth = false;
        KindText = "Remote token";
        Detail = "Sends the token in the Authorization or X-Api-Key header.";
        Created = Format(token.CreatedAt);
        LastUsed = token.LastUsedAt is { } used ? Format(used) : "Never";
        PolicySummary = Summarize(policy);
    }

    public RemoteClientRow(OAuthClient client, ClientPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        Id = client.Id;
        Label = client.Label;
        IsOAuth = true;
        KindText = "OAuth";
        Detail = $"Registered as \"{client.ClientName}\", signs in through {client.RedirectHost}.";
        Created = Format(client.CreatedAt);
        LastUsed = client.LastUsedAt is { } used ? Format(used) : "Never";
        PolicySummary = Summarize(policy);
    }

    /// <summary>The principal id its policy and session are keyed by.</summary>
    public Guid Id { get; }

    public string Label { get; }

    public bool IsOAuth { get; }

    public string KindText { get; }

    public string Detail { get; }

    public string Created { get; }

    public string LastUsed { get; }

    /// <summary>The policy in one line, or empty when there is no policy store.</summary>
    public string PolicySummary { get; }

    internal static string Summarize(ClientPolicy? policy)
    {
        if (policy is null)
        {
            return string.Empty;
        }

        var profiles = policy.AllowedProfiles.Count == 0 ? "no profiles" : "profiles: " + string.Join(", ", policy.AllowedProfiles);
        var folders = policy.ReadSharedFolders ? "reads shared folders" : "no shared folders";
        return $"Read-only, {profiles}, {folders}.";
    }

    private static string Format(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
