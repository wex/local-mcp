using System.Data.Common;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace LocalMcp.Core.Profiles;

/// <summary>
/// The rules <see cref="IProfileStore.SaveAsync"/> enforces (SPEC 8.1, 8.2). Every failure is
/// a <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> whose message never
/// repeats the connection string or anything that could be part of a password.
/// </summary>
internal static partial class ProfileValidator
{
    public const int MaxNameLength = 64;

    /// <summary>The longest timeout a <see cref="CancellationTokenSource"/> accepts (about 24.8 days).</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Checks one profile on its own. Name uniqueness is the store's job.</summary>
    public static void Validate(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.Id == Guid.Empty)
        {
            throw Usage("The profile has no id.");
        }

        if (!IsValidName(profile.Name))
        {
            throw Usage($"A profile name must be 1-{MaxNameLength} characters long and use only the letters A-Z and a-z, digits, '.', '_' and '-'.");
        }

        if (!Enum.IsDefined(profile.Kind))
        {
            throw Usage("The profile has an unknown database kind.");
        }

        if (!Enum.IsDefined(profile.WriteMode))
        {
            throw Usage("The profile has an unknown write mode.");
        }

        CheckConnectionString(profile.Kind, profile.ConnectionString);
        CheckLimits(profile.QueryCeiling, profile.LoadCeiling);
    }

    /// <summary>
    /// Checks that <paramref name="connectionString"/> is non-empty, parses for
    /// <paramref name="kind"/>'s driver and holds no password (SPEC 8.2).
    /// </summary>
    public static void CheckConnectionString(DatabaseKind kind, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw Usage("The connection string is empty.");
        }

        DbConnectionStringBuilder generic;
        try
        {
            generic = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            throw Usage($"The connection string is not a valid {KindName(kind)} connection string: it must be a list of Key=Value pairs separated by ';'.");
        }

        foreach (string key in generic.Keys)
        {
            if (generic[key] is string value && EmbeddedSecret().IsMatch(value))
            {
                throw Usage("The connection string has what looks like a password inside another setting. Paste the whole URL or connection string again so the password can be split out.");
            }
        }

        var secretSetting = kind switch
        {
            DatabaseKind.PostgreSql => FindPostgresSecret(connectionString),
            DatabaseKind.MySql => FindMySqlSecret(connectionString),
            DatabaseKind.Sqlite => FindSqliteSecret(connectionString),
            _ => throw Usage("The profile has an unknown database kind."),
        };

        if (secretSetting is not null)
        {
            throw Usage($"The connection string contains a {secretSetting}. Passwords are not kept in the connection string: enter it in its own password box and it is stored encrypted.");
        }
    }

    public static void CheckLimits(QueryLimits? query, LoadLimits? load)
    {
        if (query is null)
        {
            throw Usage("The query limits are missing.");
        }

        if (query.MaxRows <= 0 || query.MaxBytes <= 0)
        {
            throw Usage("The query row and byte limits must be positive.");
        }

        CheckTimeout(query.Timeout, "query");

        if (load is null)
        {
            throw Usage("The workspace load limits are missing.");
        }

        if (load.MaxRows is <= 0 || load.MaxBytes <= 0)
        {
            throw Usage("The workspace load row and byte limits must be positive (no row limit is allowed).");
        }

        CheckTimeout(load.Timeout, "workspace load");
    }

    internal static string KindName(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => "PostgreSQL",
        DatabaseKind.MySql => "MySQL/MariaDB",
        DatabaseKind.Sqlite => "SQLite",
        _ => "database",
    };

    internal static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);

    private static void CheckTimeout(TimeSpan timeout, string what)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            throw Usage($"The {what} timeout must be positive and at most 24 days.");
        }
    }

    private static string? FindPostgresSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.PostgreSql, () => new NpgsqlConnectionStringBuilder(connectionString));
        if (!string.IsNullOrEmpty(builder.Password))
        {
            return "password";
        }

        return string.IsNullOrEmpty(builder.SslPassword) ? null : "client certificate key password (SSL Password)";
    }

    private static string? FindMySqlSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.MySql, () => new MySqlConnectionStringBuilder(connectionString));
        if (!string.IsNullOrEmpty(builder.Password))
        {
            return "password";
        }

        return string.IsNullOrEmpty(builder.CertificatePassword) ? null : "client certificate key password (CertificatePassword)";
    }

    private static string? FindSqliteSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.Sqlite, () => new SqliteConnectionStringBuilder(connectionString));
        return string.IsNullOrEmpty(builder.Password) ? null : "password";
    }

    /// <summary>
    /// Runs a driver's builder. Driver exceptions are not passed on, not even as the inner
    /// exception, because their messages can quote a keyword or value from the input.
    /// </summary>
    internal static T Parse<T>(DatabaseKind kind, Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw Usage($"The connection string is not valid for {KindName(kind)}: it has a setting the driver does not know, or a value of the wrong type.");
        }
    }

    /// <summary>A password assignment or URL credentials hidden inside another setting's value.</summary>
    [GeneratedRegex(@"(password|pwd|psw)\s*=|://[^\s/@]*:[^\s/@]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedSecret();
}
