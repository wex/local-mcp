using LocalMcp.Core.Contracts;
using Npgsql;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>Builds the Npgsql connection string for a profile, secret and access mode.</summary>
internal static class PostgresConnectionStrings
{
    /// <summary>Startup option that makes every transaction of the session read-only (SPEC 7.2).</summary>
    internal const string ReadOnlyStartupOption = "-c default_transaction_read_only=on";

    internal const string DefaultApplicationName = "local-mcp";

    /// <summary>
    /// Returns the connection string to open. The result contains the password, so it must
    /// never be shown, logged or put in an exception message.
    /// </summary>
    /// <remarks>
    /// <para>Read-only mode adds <see cref="ReadOnlyStartupOption"/> to the startup
    /// <c>Options</c>. Client startup options take precedence over per-database and per-role
    /// defaults (<c>ALTER ROLE ... SET</c>), and <c>DISCARD ALL</c>, which Npgsql runs when a
    /// pooled connection is reused, resets the session to them. Because the option is part of
    /// the connection string, read-only and read-write connections also live in different
    /// Npgsql pools, so a pooled connection never carries one mode's setting into the
    /// other.</para>
    /// <para>The pool reset is forced on (<c>No Reset On Close=false</c>) so that session
    /// state an agent's statement left behind (prepared statements, session advisory locks,
    /// <c>SET</c> in a committed write) does not reach the next user of the connection, and
    /// <c>Persist Security Info</c> is forced off so the opened connection's
    /// <c>ConnectionString</c> no longer contains the password.</para>
    /// </remarks>
    /// <exception cref="LocalMcpException"><see cref="ErrorCode.ConnectionFailed"/> when the profile's connection string cannot be parsed.</exception>
    public static string Build(Profile profile, string? secret, AccessMode mode) =>
        Build(profile, new ProfileSecrets(secret), mode);

    /// <summary>
    /// Like <see cref="Build(Profile, string?, AccessMode)"/>, and sets <c>SSL Password</c>
    /// (the password of an encrypted client certificate key, <c>SSL Key</c>) when
    /// <see cref="ProfileSecrets.ClientKeyPassword"/> is set. The result contains both secrets.
    /// </summary>
    public static string Build(Profile profile, ProfileSecrets secrets, AccessMode mode)
    {
        ArgumentNullException.ThrowIfNull(profile);
        secrets ??= ProfileSecrets.None;

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(profile.ConnectionString);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException)
        {
            // The parser's message can quote parts of the connection string; leave it out.
            throw new LocalMcpException(
                ErrorCode.ConnectionFailed,
                $"The connection string of profile '{profile.Name}' is not a valid PostgreSQL (Npgsql) connection string.");
        }

        if (secrets.Password is not null)
        {
            builder.Password = secrets.Password;
        }

        if (secrets.ClientKeyPassword is not null)
        {
            builder.SslPassword = secrets.ClientKeyPassword;
        }

        builder.PersistSecurityInfo = false;
        builder.NoResetOnClose = false;

        // Arrays with NULL elements come back as int?[] and so on instead of throwing.
        builder.ArrayNullabilityMode = ArrayNullabilityMode.PerInstance;

        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = DefaultApplicationName;
        }

        if (mode == AccessMode.ReadOnly)
        {
            // Appended last: when the same setting appears twice the later one wins.
            builder.Options = string.IsNullOrWhiteSpace(builder.Options)
                ? ReadOnlyStartupOption
                : builder.Options.Trim() + " " + ReadOnlyStartupOption;
        }

        return builder.ConnectionString;
    }
}
