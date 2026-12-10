using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace LocalMcp.Core.Packages;

/// <summary>
/// Turns a profile into a <see cref="ProfileTemplate"/> and back (WP 6B). Only what is listed
/// here travels: host, port, database, optionally the user name, and a short allow-list of
/// options that cannot hold a secret or a path on the sender's machine (TLS mode, timeouts,
/// search path, application name, SQLite open mode). Passwords, key passwords, pass files,
/// certificate and key files, and every other setting of the connection string stay behind.
/// </summary>
internal static class ProfileTemplates
{
    public const string SslMode = "sslMode";
    public const string Timeout = "timeout";
    public const string CommandTimeout = "commandTimeout";
    public const string SearchPath = "searchPath";
    public const string ApplicationName = "applicationName";
    public const string Mode = "mode";

    private const int MaxTextOption = 200;
    private const int MaxSeconds = 24 * 60 * 60;

    /// <summary>The options each kind carries.</summary>
    public static IReadOnlyList<string> OptionsOf(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => [SslMode, Timeout, CommandTimeout, SearchPath, ApplicationName],
        DatabaseKind.MySql => [SslMode, Timeout, CommandTimeout],
        DatabaseKind.Sqlite => [Mode],
        _ => [],
    };

    /// <summary>The template of <paramref name="profile"/>; the user name only when <paramref name="includeUsername"/>.</summary>
    public static ProfileTemplate From(Profile profile, bool includeUsername)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var options = new SortedDictionary<string, string>(StringComparer.Ordinal);
        switch (profile.Kind)
        {
            case DatabaseKind.PostgreSql:
            {
                var b = ProfileValidator.Parse(profile.Kind, () => new NpgsqlConnectionStringBuilder(profile.ConnectionString));
                var defaults = new NpgsqlConnectionStringBuilder();
                AddIfChanged(options, SslMode, b.SslMode.ToString(), defaults.SslMode.ToString());
                AddIfChanged(options, Timeout, Number(b.Timeout), Number(defaults.Timeout));
                AddIfChanged(options, CommandTimeout, Number(b.CommandTimeout), Number(defaults.CommandTimeout));
                AddIfChanged(options, SearchPath, b.SearchPath, defaults.SearchPath);
                AddIfChanged(options, ApplicationName, b.ApplicationName, defaults.ApplicationName);
                return new ProfileTemplate(profile.Name, profile.Description, profile.Kind, b.Host, b.Port, b.Database, includeUsername ? b.Username : null, options);
            }

            case DatabaseKind.MySql:
            {
                var b = ProfileValidator.Parse(profile.Kind, () => new MySqlConnectionStringBuilder(profile.ConnectionString));
                var defaults = new MySqlConnectionStringBuilder();
                AddIfChanged(options, SslMode, b.SslMode.ToString(), defaults.SslMode.ToString());
                AddIfChanged(options, Timeout, Number(b.ConnectionTimeout), Number(defaults.ConnectionTimeout));
                AddIfChanged(options, CommandTimeout, Number(b.DefaultCommandTimeout), Number(defaults.DefaultCommandTimeout));
                return new ProfileTemplate(profile.Name, profile.Description, profile.Kind, Empty(b.Server), (int)b.Port, Empty(b.Database), includeUsername ? Empty(b.UserID) : null, options);
            }

            case DatabaseKind.Sqlite:
            {
                var b = ProfileValidator.Parse(profile.Kind, () => new SqliteConnectionStringBuilder(profile.ConnectionString));
                var defaults = new SqliteConnectionStringBuilder();
                AddIfChanged(options, Mode, b.Mode.ToString(), defaults.Mode.ToString());
                return new ProfileTemplate(profile.Name, profile.Description, profile.Kind, null, null, Empty(b.DataSource), null, options);
            }

            default:
                throw new LocalMcpException(ErrorCode.Usage, $"The profile '{profile.Name}' has an unknown database kind.");
        }
    }

    /// <summary>
    /// The connection string for a template from a package. Fails with
    /// <see cref="ErrorCode.Usage"/> on an option value it does not accept; options it does not
    /// know are left out.
    /// </summary>
    public static string ConnectionString(ProfileTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var options = template.Options;
        switch (template.Kind)
        {
            case DatabaseKind.PostgreSql:
            {
                var b = new NpgsqlConnectionStringBuilder();
                if (template.Host is { } host)
                {
                    b.Host = host;
                }

                if (template.Port is { } port)
                {
                    b.Port = port;
                }

                b.Database = template.Database;
                b.Username = template.Username;
                if (Option(options, SslMode) is { } ssl)
                {
                    b.SslMode = ParseEnum<Npgsql.SslMode>(SslMode, ssl);
                }

                if (Option(options, Timeout) is { } timeout)
                {
                    b.Timeout = Seconds(Timeout, timeout);
                }

                if (Option(options, CommandTimeout) is { } command)
                {
                    b.CommandTimeout = Seconds(CommandTimeout, command);
                }

                b.SearchPath = Text(SearchPath, Option(options, SearchPath));
                b.ApplicationName = Text(ApplicationName, Option(options, ApplicationName));
                return b.ConnectionString;
            }

            case DatabaseKind.MySql:
            {
                var b = new MySqlConnectionStringBuilder();
                if (template.Host is { } host)
                {
                    b.Server = host;
                }

                if (template.Port is { } port)
                {
                    b.Port = (uint)port;
                }

                if (template.Database is { } database)
                {
                    b.Database = database;
                }

                if (template.Username is { } user)
                {
                    b.UserID = user;
                }

                if (Option(options, SslMode) is { } ssl)
                {
                    b.SslMode = ParseEnum<MySqlSslMode>(SslMode, ssl);
                }

                if (Option(options, Timeout) is { } timeout)
                {
                    b.ConnectionTimeout = (uint)Seconds(Timeout, timeout);
                }

                if (Option(options, CommandTimeout) is { } command)
                {
                    b.DefaultCommandTimeout = (uint)Seconds(CommandTimeout, command);
                }

                return b.ConnectionString;
            }

            case DatabaseKind.Sqlite:
            {
                var b = new SqliteConnectionStringBuilder { DataSource = template.Database ?? string.Empty };
                if (Option(options, Mode) is { } mode)
                {
                    b.Mode = ParseEnum<SqliteOpenMode>(Mode, mode);
                }

                return b.ConnectionString;
            }

            default:
                throw new LocalMcpException(ErrorCode.Usage, "The profile template has an unknown database kind.");
        }
    }

    private static void AddIfChanged(SortedDictionary<string, string> options, string key, string? value, string? defaultValue)
    {
        if (!string.IsNullOrEmpty(value) && !string.Equals(value, defaultValue, StringComparison.Ordinal))
        {
            options[key] = value;
        }
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Option(IReadOnlyDictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) ? value : null;

    private static T ParseEnum<T>(string key, string value)
        where T : struct, Enum
    {
        // Names only: Enum.TryParse also takes numbers, which could name a value that is not defined.
        if (value.Length is > 0 and <= 64 && char.IsAsciiLetter(value[0]) && Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw Invalid(key);
    }

    private static int Seconds(string key, string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= MaxSeconds ? seconds : throw Invalid(key);

    private static string? Text(string key, string? value) =>
        value is null || (value.Length <= MaxTextOption && !value.Any(char.IsControl)) ? value : throw Invalid(key);

    private static LocalMcpException Invalid(string key) =>
        new(ErrorCode.Usage, $"A profile template has a value for '{key}' that local-mcp does not accept.");
}
