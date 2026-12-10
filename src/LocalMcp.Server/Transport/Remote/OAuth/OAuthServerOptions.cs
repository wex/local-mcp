namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>Timings and limits of the built-in authorization server. The defaults are the product values; tests shorten them.</summary>
internal sealed class OAuthServerOptions
{
    /// <summary>How long the desktop consent dialog waits for the user.</summary>
    public TimeSpan ConsentTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Lifetime of an authorization code (single use).</summary>
    public TimeSpan CodeLifetime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long one poll of the waiting page is held open before the page reloads.</summary>
    public TimeSpan WaitSlice { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>A waiting browser that has not polled for this long has gone away: its consent dialog is closed.</summary>
    public TimeSpan AbandonAfter { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How often a waiting request is checked for abandonment.</summary>
    public TimeSpan AbandonCheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest token or registration request body.</summary>
    public int MaxBodyBytes { get; init; } = 16 * 1024;

    /// <summary>Registrations accepted per minute (on top of the pairing window).</summary>
    public int RegistrationsPerMinute { get; init; } = 10;

    /// <summary>Client metadata document fetches per minute (on top of the pairing window).</summary>
    public int MetadataFetchesPerMinute { get; init; } = 20;
}
