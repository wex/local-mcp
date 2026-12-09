using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Profiles;

/// <summary>
/// What <see cref="IConnectionInputSplitter"/> made of a pasted connection string or URL.
/// </summary>
/// <param name="ConnectionString">Driver-native connection string without the password.</param>
/// <param name="Password">The password that was taken out, or null if there was none.</param>
internal sealed record ConnectionInputSplit(string ConnectionString, string? Password);

/// <summary>
/// Hook for WP 1E's helper that turns a pasted URL or connection string into a
/// driver-native connection string plus a password (SPEC 8.2). The profile editor calls it
/// when the connection string field loses focus and before testing or saving.
/// </summary>
/// <remarks>
/// Integration 1 registers an adapter over the Core/Profiles helper (an
/// <c>IServiceModule</c> or override that registers this interface before
/// <see cref="ProfilesFeature"/> does; this feature only uses <c>TryAdd</c>). Until then
/// <see cref="PassThroughConnectionInputSplitter"/> leaves the input as it is.
/// </remarks>
internal interface IConnectionInputSplitter
{
    /// <summary>Returns null when the input needs no change.</summary>
    ConnectionInputSplit? TrySplit(DatabaseKind kind, string input);
}

/// <summary>Default until WP 1E's helper is wired: never changes the input.</summary>
internal sealed class PassThroughConnectionInputSplitter : IConnectionInputSplitter
{
    public ConnectionInputSplit? TrySplit(DatabaseKind kind, string input) => null;
}
