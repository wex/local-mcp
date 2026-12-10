namespace LocalMcp.App.Features.About;

/// <summary>An update found on the release feed. <paramref name="Handle"/> belongs to the <see cref="IUpdateClient"/> that found it.</summary>
/// <param name="Version">The new version, for display.</param>
/// <param name="Handle">The client's own description of the update, passed back to <see cref="IUpdateClient.DownloadAsync"/>.</param>
internal sealed record AvailableUpdate(string Version, object? Handle = null);

/// <summary>
/// The updater, behind an interface so the update schedule and the About page can be tested
/// without an installation or the network. The real one is <see cref="VelopackUpdateClient"/>.
/// </summary>
internal interface IUpdateClient
{
    /// <summary>
    /// False when the app does not run from an installation (a development build or a copied
    /// folder): nothing is checked or downloaded then.
    /// </summary>
    bool IsInstalled { get; }

    /// <summary>The installed version, or null when not installed.</summary>
    string? InstalledVersion { get; }

    /// <summary>The version of an update already downloaded and waiting for a restart, or null.</summary>
    string? PendingVersion { get; }

    /// <summary>Asks the release feed for a newer version; null when the app is up to date.</summary>
    Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken);

    /// <summary>Downloads <paramref name="update"/>, after which it is the <see cref="PendingVersion"/>.</summary>
    Task DownloadAsync(AvailableUpdate update, CancellationToken cancellationToken);

    /// <summary>
    /// Starts the updater, which waits for this process to exit, installs the pending update
    /// and starts the app again. The caller then exits the app normally.
    /// </summary>
    void ApplyAfterExit();
}
