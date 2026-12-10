using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace LocalMcp.Core.Profiles;

/// <summary>
/// The outcome of <see cref="ConnectionStringSplitter.Split"/>: a driver-native connection
/// string without a password, ready for <see cref="Profile.ConnectionString"/>, and the
/// secrets that were in the input, for <see cref="ISecretStore"/>: the database password
/// (<see cref="SecretKind.Password"/>) and the client certificate key password
/// (<see cref="SecretKind.ClientKeyPassword"/>).
/// </summary>
/// <remarks><see cref="ToString"/> never shows either secret.</remarks>
public sealed class SplitConnectionString
{
    internal SplitConnectionString(string connectionString, string? password, string? clientKeyPassword = null)
    {
        ConnectionString = connectionString;
        Password = string.IsNullOrEmpty(password) ? null : password;
        ClientKeyPassword = string.IsNullOrEmpty(clientKeyPassword) ? null : clientKeyPassword;
    }

    /// <summary>Driver-native connection string (Npgsql, MySqlConnector or Microsoft.Data.Sqlite syntax) with no password in it.</summary>
    public string ConnectionString { get; }

    /// <summary>The password taken out of the input, or null when it had none (an empty password counts as none).</summary>
    public string? Password { get; }

    /// <summary>True when <see cref="Password"/> is set.</summary>
    public bool HasPassword => Password is not null;

    /// <summary>
    /// The password of an encrypted client certificate key taken out of the input
    /// (<c>sslpassword</c> / Npgsql <c>SSL Password</c>, MySqlConnector
    /// <c>CertificatePassword</c>), or null when it had none (an empty one counts as none).
    /// </summary>
    public string? ClientKeyPassword { get; }

    /// <summary>True when <see cref="ClientKeyPassword"/> is set.</summary>
    public bool HasClientKeyPassword => ClientKeyPassword is not null;

    /// <summary>The connection string and which secrets were found; never a secret itself.</summary>
    public override string ToString() =>
        $"{ConnectionString} (password: {(HasPassword ? "split out" : "none")}" +
        $"{(HasClientKeyPassword ? ", client key password: split out" : string.Empty)})";
}

/// <summary>
/// Turns what a user pastes into the profile editor (a URL or a connection string, possibly
/// with a password in it) into a password-free driver-native connection string plus the
/// password and, if there is one, the client certificate key password (SPEC 8.2). The profiles UI calls this on paste; the store would reject the
/// unsplit string.
/// </summary>
/// <remarks>
/// <para><b>Accepted input</b>, per <see cref="DatabaseKind"/>:</para>
/// <list type="bullet">
/// <item><b>PostgreSQL</b>: <c>postgres://</c>, <c>postgresql://</c> or <c>pg://</c> URLs
/// (libpq form: <c>postgres://user:password@host:port,host2:port/dbname?sslmode=require</c>);
/// an Npgsql connection string (<c>Host=...;Username=...;Password=...</c>); a libpq
/// keyword/value string (<c>host=... user=... password='...'</c>, used when the input has
/// no <c>;</c>).</item>
/// <item><b>MySQL/MariaDB</b>: <c>mysql://</c>, <c>mariadb://</c> or <c>my://</c> URLs
/// (<c>mysql://user:password@host:3306/db?ssl-mode=REQUIRED</c>); a MySqlConnector
/// connection string (<c>Server=...;User ID=...;Password=...</c>).</item>
/// <item><b>SQLite</b>: <c>sqlite:</c>, <c>sqlite3:</c> and <c>file:</c> URLs
/// (<c>sqlite:///C:/data/app.db</c>, <c>file:///C:/data/app.db?mode=ro</c>,
/// <c>sqlite::memory:</c>); a Microsoft.Data.Sqlite connection string
/// (<c>Data Source=...</c>); or a plain file path.</item>
/// </list>
/// <para>A <c>jdbc:</c> prefix is ignored. In URLs the user name, password, host, database
/// and query values are percent-decoded; a password containing <c>/ ? # @ :</c> should be
/// percent-encoded, as in any URL (an unencoded <c>@</c> is tolerated). Query parameters
/// are mapped to the driver's settings: for example <c>sslmode</c> to <c>SSL Mode</c>,
/// <c>connect_timeout</c> to <c>Timeout</c>, <c>application_name</c>, <c>options</c>,
/// <c>schema</c>/<c>search_path</c> (PostgreSQL); <c>ssl-mode</c>/<c>sslmode</c>
/// (<c>DISABLED</c>, <c>PREFERRED</c>, <c>REQUIRED</c>, <c>VERIFY_CA</c>,
/// <c>VERIFY_IDENTITY</c>), <c>useSSL</c>, <c>charset</c>, <c>connectTimeout</c>
/// (MySQL); <c>mode=ro|rw|rwc|memory</c> and <c>cache=shared|private</c> (SQLite). Any
/// other parameter is passed to the driver's connection string builder under its own
/// name, and rejected if the driver does not know it.</para>
/// <para><b>Errors</b> are <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/>.
/// Their messages never quote the input, so they are safe to show and log.</para>
/// <para>The password of an encrypted client certificate key (PostgreSQL <c>sslpassword</c>
/// in a URL or libpq string, <c>SSL Password</c> in an Npgsql string; MySQL
/// <c>CertificatePassword</c> in a URL or MySqlConnector string) is split out too, as
/// <see cref="SplitConnectionString.ClientKeyPassword"/>. Two different values of either
/// secret are an error.</para>
/// <para>The returned connection string always passes the profile store's own connection
/// string check.</para>
/// </remarks>
public static class ConnectionStringSplitter
{
    /// <summary>
    /// Returns the database kind a URL's scheme names (<c>postgres://</c> and so on), or null
    /// when the input is not a URL of a known kind. Use it to preselect the kind on paste.
    /// </summary>
    public static DatabaseKind? DetectKind(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var text = StripJdbc(input.Trim());
        return TryGetScheme(text, out var scheme) ? KindOfScheme(scheme) : null;
    }

    /// <summary>
    /// Splits <paramref name="input"/> (a URL or a connection string for <paramref name="kind"/>)
    /// into a password-free driver-native connection string and the password.
    /// </summary>
    /// <param name="kind">The profile's database kind. A URL of another kind is an error.</param>
    /// <param name="input">What the user pasted. Leading and trailing white space is ignored.</param>
    /// <exception cref="LocalMcpException">With <see cref="ErrorCode.Usage"/> when the input cannot be understood.</exception>
    public static SplitConnectionString Split(DatabaseKind kind, string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Enum.IsDefined(kind))
        {
            throw ProfileValidator.Usage("Unknown database kind.");
        }

        var text = StripJdbc(input.Trim());
        if (text.Length == 0)
        {
            throw ProfileValidator.Usage("Paste a connection string or a URL.");
        }

        SplitConnectionString result;
        if (TryGetScheme(text, out var scheme))
        {
            var schemeKind = KindOfScheme(scheme);
            if (schemeKind is null)
            {
                throw ProfileValidator.Usage($"The URL scheme is not one local-mcp knows. Use {SchemesFor(kind)}, or a connection string.");
            }

            if (schemeKind != kind)
            {
                throw ProfileValidator.Usage($"This is a {ProfileValidator.KindName(schemeKind.Value)} URL, but the profile's database kind is {ProfileValidator.KindName(kind)}.");
            }

            result = kind switch
            {
                DatabaseKind.PostgreSql => PostgresFromUrl(ParseUrl(text, scheme)),
                DatabaseKind.MySql => MySqlFromUrl(ParseUrl(text, scheme)),
                _ => SqliteFromUrl(text, scheme),
            };
        }
        else
        {
            result = kind switch
            {
                DatabaseKind.PostgreSql => PostgresFromNative(text),
                DatabaseKind.MySql => MySqlFromNative(text),
                _ => SqliteFromNative(text),
            };
        }

        ProfileValidator.CheckConnectionString(kind, result.ConnectionString);
        return result;
    }

    // ---- Schemes ------------------------------------------------------------------------

    private static string StripJdbc(string text) =>
        text.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase) ? text[5..] : text;

    /// <summary>A URL scheme of at least two characters, so that a drive letter (C:\...) is not one.</summary>
    private static bool TryGetScheme(string text, out string scheme)
    {
        scheme = string.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 2 || !char.IsAsciiLetter(text[0]))
        {
            return false;
        }

        for (var i = 1; i < colon; i++)
        {
            var c = text[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            {
                return false;
            }
        }

        scheme = text[..colon];
        return true;
    }

    private static DatabaseKind? KindOfScheme(string scheme) => Normalize(scheme) switch
    {
        "POSTGRES" or "POSTGRESQL" or "PG" => DatabaseKind.PostgreSql,
        "MYSQL" or "MARIADB" or "MY" => DatabaseKind.MySql,
        "SQLITE" or "SQLITE3" or "FILE" => DatabaseKind.Sqlite,
        _ => null,
    };

    private static string SchemesFor(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => "postgres://, postgresql:// or pg://",
        DatabaseKind.MySql => "mysql://, mariadb:// or my://",
        _ => "sqlite: or file:",
    };

    /// <summary>Upper case with '-', '_' and spaces removed, so ssl-mode, ssl_mode, sslMode and SSL Mode all match.</summary>
    private static string Normalize(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (var c in key)
        {
            if (c is not ('-' or '_' or ' '))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }

        return sb.ToString();
    }

    // ---- Generic URL parsing ------------------------------------------------------------

    private sealed record UrlHost(string Host, int? Port);

    private sealed record ParsedUrl(
        string? User,
        string? Password,
        IReadOnlyList<UrlHost> Hosts,
        string? Database,
        IReadOnlyList<KeyValuePair<string, string>> Query);

    private static LocalMcpException Malformed(string detail) =>
        ProfileValidator.Usage($"The URL could not be read: {detail}. Characters such as / ? # @ : in the user name or password must be percent-encoded (for example %2F for /).");

    /// <summary>Parses <c>scheme://[user[:password]@]host[:port][,host[:port]...][/database][?query]</c>.</summary>
    private static ParsedUrl ParseUrl(string text, string scheme)
    {
        var rest = text[(scheme.Length + 1)..];
        if (!rest.StartsWith("//", StringComparison.Ordinal))
        {
            throw Malformed("it must start with " + scheme + "://");
        }

        rest = rest[2..];
        if (rest.Contains('#', StringComparison.Ordinal))
        {
            throw Malformed("it contains '#'");
        }

        var authorityEnd = rest.IndexOfAny(['/', '?']);
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        var tail = authorityEnd < 0 ? string.Empty : rest[authorityEnd..];

        string? user = null;
        string? password = null;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            var userInfo = authority[..at];
            authority = authority[(at + 1)..];
            var colon = userInfo.IndexOf(':', StringComparison.Ordinal);
            user = Decode(colon < 0 ? userInfo : userInfo[..colon]);
            password = colon < 0 ? null : Decode(userInfo[(colon + 1)..]);
            if (user.Length == 0)
            {
                user = null;
            }
        }

        var question = tail.IndexOf('?', StringComparison.Ordinal);
        var path = question < 0 ? tail : tail[..question];
        var queryText = question < 0 ? string.Empty : tail[(question + 1)..];

        if (path.Contains('@', StringComparison.Ordinal))
        {
            throw Malformed("the part after the host contains '@'");
        }

        string? database = null;
        if (path.Length > 1)
        {
            var name = path[1..];
            if (name.Contains('/', StringComparison.Ordinal))
            {
                throw Malformed("the database name contains '/'");
            }

            database = Decode(name);
        }

        return new ParsedUrl(user, password, ParseHosts(authority), database, ParseQuery(queryText));
    }

    private static List<UrlHost> ParseHosts(string authority)
    {
        var hosts = new List<UrlHost>();
        if (authority.Length == 0)
        {
            return hosts;
        }

        foreach (var part in authority.Split(','))
        {
            string host;
            string? portText = null;
            if (part.StartsWith('['))
            {
                var close = part.IndexOf(']', StringComparison.Ordinal);
                if (close < 0)
                {
                    throw Malformed("an IPv6 address is missing ']'");
                }

                host = part[1..close];
                var after = part[(close + 1)..];
                if (after.Length > 0)
                {
                    if (after[0] != ':')
                    {
                        throw Malformed("unexpected text after an IPv6 address");
                    }

                    portText = after[1..];
                }
            }
            else
            {
                var colon = part.IndexOf(':', StringComparison.Ordinal);
                if (colon >= 0 && part.IndexOf(':', colon + 1) >= 0)
                {
                    throw Malformed("a host has more than one ':'; put IPv6 addresses in [brackets]");
                }

                host = colon < 0 ? part : part[..colon];
                portText = colon < 0 ? null : part[(colon + 1)..];
            }

            host = Decode(host);
            if (host.Length == 0)
            {
                throw Malformed("a host name is empty");
            }

            int? port = null;
            if (!string.IsNullOrEmpty(portText))
            {
                port = ParsePort(portText) ?? throw Malformed("a port is not a number between 1 and 65535");
            }

            hosts.Add(new UrlHost(host, port));
        }

        return hosts;
    }

    private static int? ParsePort(string text) =>
        text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port
            : null;

    private static List<KeyValuePair<string, string>> ParseQuery(string query)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var index = 0;
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            index++;
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw Malformed($"query parameter {index} is not in name=value form");
            }

            pairs.Add(new(Decode(part[..eq]), Decode(part[(eq + 1)..])));
        }

        return pairs;
    }

    private static string Decode(string text) => Uri.UnescapeDataString(text);

    /// <summary>The secrets found so far in one input.</summary>
    private sealed class Secrets(string? password = null)
    {
        public string? Password { get; private set; } = string.IsNullOrEmpty(password) ? null : password;

        public string? ClientKeyPassword { get; private set; }

        /// <summary>Records a password, refusing a second, different one.</summary>
        public void TakePassword(string? value) =>
            Password = Take(Password, value, "The input has two different passwords.");

        /// <summary>Records a client certificate key password, refusing a second, different one.</summary>
        public void TakeClientKeyPassword(string? value) =>
            ClientKeyPassword = Take(ClientKeyPassword, value, "The input has two different client certificate key passwords.");

        public SplitConnectionString Result(string connectionString) => new(connectionString, Password, ClientKeyPassword);

        private static string? Take(string? current, string? value, string conflict)
        {
            if (string.IsNullOrEmpty(value))
            {
                return current;
            }

            if (current is not null && !string.Equals(current, value, StringComparison.Ordinal))
            {
                throw ProfileValidator.Usage(conflict);
            }

            return value;
        }
    }

    private static LocalMcpException UnknownParameter(int index, DatabaseKind kind) =>
        ProfileValidator.Usage($"Setting {index} of the input is not a {ProfileValidator.KindName(kind)} setting local-mcp knows, or has an invalid value.");

    private static LocalMcpException BadValue(string setting, string allowed) =>
        ProfileValidator.Usage($"The value of {setting} is not supported. Use one of: {allowed}.");

    private static bool ParseBool(string value, string setting) => Normalize(value) switch
    {
        "TRUE" or "1" or "YES" or "ON" => true,
        "FALSE" or "0" or "NO" or "OFF" => false,
        _ => throw BadValue(setting, "true, false"),
    };

    private static int ParseSeconds(string value, string setting) =>
        value.All(char.IsAsciiDigit) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : throw BadValue(setting, "a whole number of seconds");

    // ---- PostgreSQL ---------------------------------------------------------------------

    private static SplitConnectionString PostgresFromUrl(ParsedUrl url)
    {
        var builder = new NpgsqlConnectionStringBuilder();
        if (url.Hosts.Count == 1)
        {
            builder.Host = url.Hosts[0].Host;
            if (url.Hosts[0].Port is { } port)
            {
                builder.Port = port;
            }
        }
        else if (url.Hosts.Count > 1)
        {
            var ports = url.Hosts.Select(h => h.Port).Distinct().ToList();
            if (ports.Count == 1)
            {
                builder.Host = string.Join(',', url.Hosts.Select(h => h.Host));
                if (ports[0] is { } port)
                {
                    builder.Port = port;
                }
            }
            else
            {
                // Npgsql accepts host:port per host in a multi-host Host setting.
                builder.Host = string.Join(',', url.Hosts.Select(h => h.Port is { } p ? $"{h.Host}:{p}" : h.Host));
            }
        }

        if (url.User is not null)
        {
            builder.Username = url.User;
        }

        if (url.Database is not null)
        {
            builder.Database = url.Database;
        }

        var secrets = new Secrets(url.Password);
        var index = 0;
        foreach (var (key, value) in url.Query)
        {
            ApplyPostgres(builder, key, value, ++index, secrets);
        }

        return secrets.Result(builder.ConnectionString);
    }

    private static SplitConnectionString PostgresFromNative(string text)
    {
        if (!text.Contains(';', StringComparison.Ordinal) && TryParseLibpq(text, out var pairs))
        {
            var fromLibpq = new NpgsqlConnectionStringBuilder();
            var libpqSecrets = new Secrets();
            var index = 0;
            foreach (var (key, value) in pairs)
            {
                ApplyPostgres(fromLibpq, key, value, ++index, libpqSecrets);
            }

            return libpqSecrets.Result(fromLibpq.ConnectionString);
        }

        var builder = ProfileValidator.Parse(DatabaseKind.PostgreSql, () => new NpgsqlConnectionStringBuilder(text));
        var secrets = new Secrets(builder.Password);
        secrets.TakeClientKeyPassword(builder.SslPassword);
        builder.Password = null;
        builder.SslPassword = null;
        return secrets.Result(builder.ConnectionString);
    }

    /// <summary>Maps one libpq URL query parameter or keyword onto Npgsql's settings.</summary>
    private static void ApplyPostgres(NpgsqlConnectionStringBuilder builder, string key, string value, int index, Secrets secrets)
    {
        switch (Normalize(key))
        {
            case "PASSWORD" or "PWD" or "PSW":
                secrets.TakePassword(value);
                break;
            case "SSLPASSWORD":
                secrets.TakeClientKeyPassword(value);
                break;
            case "USER" or "USERNAME" or "USERID" or "UID":
                builder.Username = value;
                break;
            case "DBNAME" or "DATABASE":
                builder.Database = value;
                break;
            case "HOST" or "HOSTADDR" or "SERVER":
                builder.Host = value;
                break;
            case "PORT":
                builder.Port = ParsePort(value) ?? throw BadValue("port", "a number between 1 and 65535");
                break;
            case "SSLMODE":
                builder.SslMode = ParsePostgresSslMode(value);
                break;
            case "SSL":
                builder.SslMode = ParseBool(value, "ssl") ? SslMode.Require : SslMode.Disable;
                break;
            case "CONNECTTIMEOUT" or "TIMEOUT":
                builder.Timeout = ParseSeconds(value, "connect_timeout");
                break;
            case "APPLICATIONNAME":
                builder.ApplicationName = value;
                break;
            case "OPTIONS":
                builder.Options = value;
                break;
            case "SSLCERT":
                builder.SslCertificate = value;
                break;
            case "SSLKEY":
                builder.SslKey = value;
                break;
            case "SSLROOTCERT":
                builder.RootCertificate = value;
                break;
            case "PASSFILE":
                builder.Passfile = value;
                break;
            case "TARGETSESSIONATTRS":
                builder.TargetSessionAttributes = value;
                break;
            case "SCHEMA" or "SEARCHPATH" or "CURRENTSCHEMA":
                builder.SearchPath = value;
                break;
            default:
                SetByName(builder, key, value, index, DatabaseKind.PostgreSql);
                break;
        }
    }

    private static SslMode ParsePostgresSslMode(string value) => Normalize(value) switch
    {
        "DISABLE" or "DISABLED" => SslMode.Disable,
        "ALLOW" => SslMode.Allow,
        "PREFER" or "PREFERRED" => SslMode.Prefer,
        "REQUIRE" or "REQUIRED" => SslMode.Require,
        "VERIFYCA" => SslMode.VerifyCA,
        "VERIFYFULL" => SslMode.VerifyFull,
        _ => throw BadValue("sslmode", "disable, allow, prefer, require, verify-ca, verify-full"),
    };

    /// <summary>
    /// Parses libpq's keyword/value form: <c>key=value</c> pairs separated by white space,
    /// values optionally in single quotes, with backslash escapes.
    /// </summary>
    internal static bool TryParseLibpq(string text, out List<KeyValuePair<string, string>> pairs)
    {
        pairs = [];
        var i = 0;
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i == text.Length)
            {
                break;
            }

            var keyStart = i;
            while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            if (i == keyStart)
            {
                return false;
            }

            var key = text[keyStart..i];
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i == text.Length || text[i] != '=')
            {
                return false;
            }

            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var value = new StringBuilder();
            if (i < text.Length && text[i] == '\'')
            {
                i++;
                var closed = false;
                while (i < text.Length)
                {
                    var c = text[i++];
                    if (c == '\\' && i < text.Length)
                    {
                        value.Append(text[i++]);
                    }
                    else if (c == '\'')
                    {
                        closed = true;
                        break;
                    }
                    else
                    {
                        value.Append(c);
                    }
                }

                if (!closed)
                {
                    return false;
                }
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    var c = text[i++];
                    if (c == '\\' && i < text.Length)
                    {
                        value.Append(text[i++]);
                    }
                    else
                    {
                        value.Append(c);
                    }
                }
            }

            pairs.Add(new(key, value.ToString()));
        }

        return pairs.Count > 0;
    }

    // ---- MySQL / MariaDB ----------------------------------------------------------------

    private static SplitConnectionString MySqlFromUrl(ParsedUrl url)
    {
        var builder = new MySqlConnectionStringBuilder();
        if (url.Hosts.Count > 0)
        {
            var ports = url.Hosts.Where(h => h.Port is not null).Select(h => h.Port).Distinct().ToList();
            if (ports.Count > 1)
            {
                throw ProfileValidator.Usage("MySQL connections take one port for all hosts; the URL gives different ports.");
            }

            builder.Server = string.Join(',', url.Hosts.Select(h => h.Host));
            if (ports.Count == 1)
            {
                builder.Port = (uint)ports[0]!.Value;
            }
        }

        if (url.User is not null)
        {
            builder.UserID = url.User;
        }

        if (url.Database is not null)
        {
            builder.Database = url.Database;
        }

        var secrets = new Secrets(url.Password);
        var index = 0;
        foreach (var (key, value) in url.Query)
        {
            ApplyMySql(builder, key, value, ++index, secrets);
        }

        return secrets.Result(builder.ConnectionString);
    }

    private static SplitConnectionString MySqlFromNative(string text)
    {
        var builder = ProfileValidator.Parse(DatabaseKind.MySql, () => new MySqlConnectionStringBuilder(text));
        var secrets = new Secrets(builder.Password);
        secrets.TakeClientKeyPassword(builder.CertificatePassword);
        builder.Remove("Password");
        builder.Remove("CertificatePassword");
        return secrets.Result(builder.ConnectionString);
    }

    private static void ApplyMySql(MySqlConnectionStringBuilder builder, string key, string value, int index, Secrets secrets)
    {
        switch (Normalize(key))
        {
            case "PASSWORD" or "PWD":
                secrets.TakePassword(value);
                break;
            case "CERTIFICATEPASSWORD" or "SSLPASSWORD":
                secrets.TakeClientKeyPassword(value);
                break;
            case "USER" or "USERNAME" or "USERID" or "UID":
                builder.UserID = value;
                break;
            case "DATABASE" or "DBNAME":
                builder.Database = value;
                break;
            case "PORT":
                builder.Port = (uint)(ParsePort(value) ?? throw BadValue("port", "a number between 1 and 65535"));
                break;
            case "SSLMODE":
                builder.SslMode = ParseMySqlSslMode(value);
                break;
            case "SSL" or "USESSL":
                builder.SslMode = ParseBool(value, key) ? MySqlSslMode.Required : MySqlSslMode.None;
                break;
            case "CHARSET" or "CHARACTERSET" or "CHARACTERENCODING":
                builder.CharacterSet = value;
                break;
            case "CONNECTTIMEOUT" or "CONNECTIONTIMEOUT":
                builder.ConnectionTimeout = (uint)ParseSeconds(value, key);
                break;
            case "SSLCA":
                builder.SslCa = value;
                break;
            case "SSLCERT":
                builder.SslCert = value;
                break;
            case "SSLKEY":
                builder.SslKey = value;
                break;
            default:
                SetByName(builder, key, value, index, DatabaseKind.MySql);
                break;
        }
    }

    private static MySqlSslMode ParseMySqlSslMode(string value) => Normalize(value) switch
    {
        "DISABLED" or "DISABLE" or "NONE" => MySqlSslMode.None,
        "PREFERRED" or "PREFER" => MySqlSslMode.Preferred,
        "REQUIRED" or "REQUIRE" => MySqlSslMode.Required,
        "VERIFYCA" => MySqlSslMode.VerifyCA,
        "VERIFYIDENTITY" or "VERIFYFULL" => MySqlSslMode.VerifyFull,
        _ => throw BadValue("ssl-mode", "DISABLED, PREFERRED, REQUIRED, VERIFY_CA, VERIFY_IDENTITY"),
    };

    // ---- SQLite -------------------------------------------------------------------------

    private static SplitConnectionString SqliteFromUrl(string text, string scheme)
    {
        var rest = text[(scheme.Length + 1)..];
        if (rest.Contains('#', StringComparison.Ordinal))
        {
            throw Malformed("it contains '#'");
        }

        var question = rest.IndexOf('?', StringComparison.Ordinal);
        var pathText = question < 0 ? rest : rest[..question];
        var query = ParseQuery(question < 0 ? string.Empty : rest[(question + 1)..]);

        string path;
        if (Normalize(scheme) == "FILE" && pathText.StartsWith("//", StringComparison.Ordinal))
        {
            // file://authority/path: an empty authority or localhost is this machine,
            // anything else is a UNC share.
            var afterSlashes = pathText[2..];
            var slash = afterSlashes.IndexOf('/', StringComparison.Ordinal);
            var authority = slash < 0 ? afterSlashes : afterSlashes[..slash];
            var localPath = slash < 0 ? string.Empty : afterSlashes[slash..];
            path = authority.Length == 0 || authority.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                ? Decode(localPath)
                : @"\\" + Decode(authority) + Decode(localPath).Replace('/', '\\');
        }
        else
        {
            // sqlite://x.db, sqlite:///abs/x.db, sqlite:////abs/x.db (SQLAlchemy) and sqlite:x.db.
            path = pathText.StartsWith("//", StringComparison.Ordinal) ? pathText[2..] : pathText;
            path = Decode(path);
            if (path.StartsWith("//", StringComparison.Ordinal))
            {
                path = "/" + path.TrimStart('/');
            }
        }

        // /C:/data/x.db -> C:\data\x.db
        if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
        {
            path = path[1..];
        }

        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            path = path.Replace('/', '\\');
        }

        if (path.Length == 0)
        {
            throw Malformed("it names no database file");
        }

        var builder = new SqliteConnectionStringBuilder { DataSource = path };
        var secrets = new Secrets();
        var index = 0;
        foreach (var (key, value) in query)
        {
            index++;
            switch (Normalize(key))
            {
                case "PASSWORD" or "PWD" or "KEY":
                    secrets.TakePassword(value);
                    break;
                case "MODE":
                    builder.Mode = Normalize(value) switch
                    {
                        "RO" or "READONLY" => SqliteOpenMode.ReadOnly,
                        "RW" or "READWRITE" => SqliteOpenMode.ReadWrite,
                        "RWC" or "READWRITECREATE" => SqliteOpenMode.ReadWriteCreate,
                        "MEMORY" => SqliteOpenMode.Memory,
                        _ => throw BadValue("mode", "ro, rw, rwc, memory"),
                    };
                    break;
                case "CACHE":
                    builder.Cache = Normalize(value) switch
                    {
                        "SHARED" => SqliteCacheMode.Shared,
                        "PRIVATE" => SqliteCacheMode.Private,
                        _ => throw BadValue("cache", "shared, private"),
                    };
                    break;
                default:
                    SetByName(builder, key, value, index, DatabaseKind.Sqlite);
                    break;
            }
        }

        return secrets.Result(builder.ConnectionString);
    }

    private static SplitConnectionString SqliteFromNative(string text)
    {
        if (!text.Contains('=', StringComparison.Ordinal))
        {
            // A plain file path.
            return new SplitConnectionString(new SqliteConnectionStringBuilder { DataSource = text }.ConnectionString, null);
        }

        var builder = ProfileValidator.Parse(DatabaseKind.Sqlite, () => new SqliteConnectionStringBuilder(text));
        var password = builder.Password;
        builder.Remove("Password");
        return new SplitConnectionString(builder.ConnectionString, password);
    }

    // ---- Shared -------------------------------------------------------------------------

    /// <summary>
    /// Sets a parameter the mapping tables do not know through the builder's indexer, so any
    /// driver keyword works in a URL. The driver's message is not passed on: it can quote the input.
    /// </summary>
    private static void SetByName(System.Data.Common.DbConnectionStringBuilder builder, string key, string value, int index, DatabaseKind kind)
    {
        try
        {
            builder[key] = value;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException or InvalidOperationException or KeyNotFoundException or NotSupportedException)
        {
            throw UnknownParameter(index, kind);
        }
    }
}
