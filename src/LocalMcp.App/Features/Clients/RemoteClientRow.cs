using System.Globalization;
using LocalMcp.App.Localization;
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
        KindText = T.Get("Clients.RemoteTokenKind");
        Detail = T.Get("Clients.RemoteTokenDetail");
        Created = Format(token.CreatedAt);
        LastUsed = token.LastUsedAt is { } used ? Format(used) : T.Get("Clients.Never");
        PolicySummary = Summarize(policy);
    }

    public RemoteClientRow(OAuthClient client, ClientPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(client);
        Id = client.Id;
        Label = client.Label;
        IsOAuth = true;
        KindText = T.Get("Clients.OAuthKind");
        Detail = T.Format("Clients.OAuthDetail", client.ClientName, client.RedirectHost);
        Created = Format(client.CreatedAt);
        LastUsed = client.LastUsedAt is { } used ? Format(used) : T.Get("Clients.Never");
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

    /// <summary>The policy in one line (writes, profiles, APIs, shared folders), or empty when there is no policy store.</summary>
    public string PolicySummary { get; }

    internal static string Summarize(ClientPolicy? policy)
    {
        if (policy is null)
        {
            return string.Empty;
        }

        var profiles = policy.AllowedProfiles.Count == 0
            ? T.Get("Clients.PolicyNoProfiles")
            : T.Format("Clients.PolicyProfiles", string.Join(", ", policy.AllowedProfiles));
        var apis = policy.AllowedApis.Count == 0
            ? T.Get("Clients.PolicyNoApis")
            : T.Format("Clients.PolicyApis", string.Join(", ", policy.AllowedApis));
        var folders = policy.ReadSharedFolders ? T.Get("Clients.PolicyReadsFolders") : T.Get("Clients.PolicyNoFolders");
        var writes = policy.AllowWrites ? T.Get("Clients.PolicyWritesAsk") : T.Get("Clients.PolicyReadOnly");
        return T.Format("Clients.PolicySummary", writes, profiles, apis, folders);
    }

    private static string Format(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
