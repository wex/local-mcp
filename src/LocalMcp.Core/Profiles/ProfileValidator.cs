using System.Data.Common;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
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
            throw Usage(CoreText.Message("Profile.NoId"));
        }

        if (!IsValidName(profile.Name))
        {
            throw Usage(CoreText.Message("Profile.BadName", MaxNameLength));
        }

        if (!Enum.IsDefined(profile.Kind))
        {
            throw Usage(CoreText.Message("Profile.UnknownKind"));
        }

        if (!Enum.IsDefined(profile.WriteMode))
        {
            throw Usage(CoreText.Message("Profile.UnknownWriteMode"));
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
            throw Usage(CoreText.Message("Profile.ConnectionStringEmpty"));
        }

        DbConnectionStringBuilder generic;
        try
        {
            generic = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            throw Usage(CoreText.Message("Profile.ConnectionStringNotPairs", KindName(kind)));
        }

        foreach (string key in generic.Keys)
        {
            if (generic[key] is string value && EmbeddedSecret().IsMatch(value))
            {
                throw Usage(CoreText.Message("Profile.EmbeddedPassword"));
            }
        }

        var secretSetting = kind switch
        {
            DatabaseKind.PostgreSql => FindPostgresSecret(connectionString),
            DatabaseKind.MySql => FindMySqlSecret(connectionString),
            DatabaseKind.Sqlite => FindSqliteSecret(connectionString),
            _ => throw Usage(CoreText.Message("Profile.UnknownKind")),
        };

        if (secretSetting is not null)
        {
            throw Usage(CoreText.Message("Profile.ContainsSecret", secretSetting));
        }
    }

    public static void CheckLimits(QueryLimits? query, LoadLimits? load)
    {
        if (query is null)
        {
            throw Usage(CoreText.Message("Profile.QueryLimitsMissing"));
        }

        if (query.MaxRows <= 0 || query.MaxBytes <= 0)
        {
            throw Usage(CoreText.Message("Profile.QueryLimitsPositive"));
        }

        CheckTimeout(query.Timeout, "Profile.QueryTimeoutRange");

        if (load is null)
        {
            throw Usage(CoreText.Message("Profile.LoadLimitsMissing"));
        }

        if (load.MaxRows is <= 0 || load.MaxBytes <= 0)
        {
            throw Usage(CoreText.Message("Profile.LoadLimitsPositive"));
        }

        CheckTimeout(load.Timeout, "Profile.LoadTimeoutRange");
    }

    internal static string KindName(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => "PostgreSQL",
        DatabaseKind.MySql => "MySQL/MariaDB",
        DatabaseKind.Sqlite => "SQLite",
        _ => CoreText.Message("Profile.KindUnknown"),
    };

    internal static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);

    private static void CheckTimeout(TimeSpan timeout, string message)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            throw Usage(CoreText.Message(message));
        }
    }

    private static string? FindPostgresSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.PostgreSql, () => new NpgsqlConnectionStringBuilder(connectionString));
        if (!string.IsNullOrEmpty(builder.Password))
        {
            return CoreText.Message("Profile.SecretPassword");
        }

        return string.IsNullOrEmpty(builder.SslPassword) ? null : CoreText.Message("Profile.SecretSslPassword");
    }

    private static string? FindMySqlSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.MySql, () => new MySqlConnectionStringBuilder(connectionString));
        if (!string.IsNullOrEmpty(builder.Password))
        {
            return CoreText.Message("Profile.SecretPassword");
        }

        return string.IsNullOrEmpty(builder.CertificatePassword) ? null : CoreText.Message("Profile.SecretCertificatePassword");
    }

    private static string? FindSqliteSecret(string connectionString)
    {
        var builder = Parse(DatabaseKind.Sqlite, () => new SqliteConnectionStringBuilder(connectionString));
        return string.IsNullOrEmpty(builder.Password) ? null : CoreText.Message("Profile.SecretPassword");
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
            throw Usage(CoreText.Message("Profile.DriverRefused", KindName(kind)));
        }
    }

    /// <summary>A password assignment or URL credentials hidden inside another setting's value.</summary>
    [GeneratedRegex(@"(password|pwd|psw)\s*=|://[^\s/@]*:[^\s/@]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedSecret();
}
