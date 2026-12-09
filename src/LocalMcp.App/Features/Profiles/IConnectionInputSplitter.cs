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
/// The app uses <see cref="CoreConnectionInputSplitter"/>; tests may use
/// <see cref="PassThroughConnectionInputSplitter"/>.
/// </remarks>
internal interface IConnectionInputSplitter
{
    /// <summary>Returns null when the input needs no change.</summary>
    ConnectionInputSplit? TrySplit(DatabaseKind kind, string input);
}

/// <summary>Never changes the input. For tests.</summary>
internal sealed class PassThroughConnectionInputSplitter : IConnectionInputSplitter
{
    public ConnectionInputSplit? TrySplit(DatabaseKind kind, string input) => null;
}
