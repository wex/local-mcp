using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The API sources the policy editor offers (PLAN 7g), read from <see cref="IApiSourceStore"/>.
/// When they cannot be listed (no store, or an unusable <c>api-sources.json</c>),
/// <see cref="Problem"/> says why: the editor then lists no APIs and keeps the client's allowed
/// APIs as they are.
/// </summary>
/// <param name="Names">The API sources' names; empty when there is a <paramref name="Problem"/>.</param>
/// <param name="Problem">Why the APIs cannot be listed, in the UI language, or null.</param>
internal sealed record ClientPolicyApiNames(IReadOnlyList<string> Names, string? Problem)
{
    /// <summary>No API source store: the APIs cannot be listed here.</summary>
    public static ClientPolicyApiNames Unavailable => new([], T.Get("Clients.ApisUnavailable"));

    /// <summary>The names of the store's API sources, or the reason they cannot be read. Never throws <see cref="LocalMcpException"/>.</summary>
    public static async Task<ClientPolicyApiNames> LoadAsync(IApiSourceStore? store, CancellationToken cancellationToken = default)
    {
        if (store is null)
        {
            return Unavailable;
        }

        try
        {
            var sources = await store.ListAsync(cancellationToken).ConfigureAwait(false);
            return new([.. sources.Select(s => s.Name)], null);
        }
        catch (LocalMcpException ex)
        {
            return new([], T.Format("Clients.ApisUnreadable", CoreText.ForUser(ex)));
        }
    }
}
