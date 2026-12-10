using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;

namespace LocalMcp.App.Features.Profiles;

/// <summary>
/// <see cref="IConnectionInputSplitter"/> over Core's <see cref="ConnectionStringSplitter"/>
/// (WP 1E): turns a pasted URL or connection string with a password into a driver-native
/// connection string plus the password and the client certificate key password.
/// </summary>
internal sealed class CoreConnectionInputSplitter : IConnectionInputSplitter
{
    public ConnectionInputSplit? TrySplit(DatabaseKind kind, string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        SplitConnectionString split;
        try
        {
            split = ConnectionStringSplitter.Split(kind, input);
        }
        catch (LocalMcpException)
        {
            // Leave the text as typed; saving shows the validation error in place.
            return null;
        }

        if (!split.HasPassword && !split.HasClientKeyPassword && string.Equals(split.ConnectionString, input, StringComparison.Ordinal))
        {
            return null;
        }

        return new ConnectionInputSplit(split.ConnectionString, split.Password, split.ClientKeyPassword);
    }
}
