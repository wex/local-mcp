using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using Npgsql;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>Maps Npgsql exceptions to <see cref="LocalMcpException"/> with redacted messages.</summary>
internal static partial class PostgresErrors
{
    /// <summary>SQLSTATE 25006 read_only_sql_transaction.</summary>
    internal const string ReadOnlySqlTransaction = "25006";

    /// <summary>SQLSTATE 57014 query_canceled (statement_timeout, or a cancel request).</summary>
    internal const string QueryCanceled = "57014";

    public static LocalMcpException? Translate(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        switch (exception)
        {
            case LocalMcpException mapped:
                return mapped;

            case PostgresException pg:
                return TranslatePostgres(pg);

            case TimeoutException:
                return new LocalMcpException(ErrorCode.Timeout, "The statement timed out.", exception);

            case NpgsqlException npgsql:
                // A command timeout surfaces as "Exception while reading from stream" with an
                // inner TimeoutException; a connect timeout also has one, but its message
                // ("Failed to connect to ...") says it happened while connecting.
                if (FindInner<TimeoutException>(npgsql) is not null && !IsConnectFailure(npgsql))
                {
                    return new LocalMcpException(ErrorCode.Timeout, "The statement timed out.", exception);
                }

                // Everything Npgsql raises that is not a server error is about the connection:
                // the host cannot be reached, TLS fails, the connection broke mid-statement.
                return new LocalMcpException(
                    ErrorCode.ConnectionFailed,
                    "Cannot connect to the PostgreSQL server: " + Redact(DescribeConnectionFailure(npgsql)),
                    exception);

            default:
                return null;
        }
    }

    private static LocalMcpException TranslatePostgres(PostgresException pg)
    {
        var state = pg.SqlState ?? string.Empty;
        var message = FormatServerMessage(pg);

        if (state == ReadOnlySqlTransaction)
        {
            return new LocalMcpException(ErrorCode.ReadOnlyViolation, message + " Use db_exec for statements that change data.", pg);
        }

        if (state == QueryCanceled)
        {
            return new LocalMcpException(ErrorCode.Timeout, "The statement was cancelled because it ran too long. " + message, pg);
        }

        if (IsConnectionState(state))
        {
            return new LocalMcpException(ErrorCode.ConnectionFailed, "Cannot connect to the PostgreSQL server: " + message, pg);
        }

        return new LocalMcpException(ErrorCode.QueryError, message, pg);
    }

    /// <summary>
    /// SQLSTATE values that mean the session could not be established or was lost:
    /// class 08 (connection exception), 28 (invalid authorization), 3D000 (database does
    /// not exist), 53300 (too many connections), 57P01-57P03 (server shutting down or not
    /// accepting connections).
    /// </summary>
    internal static bool IsConnectionState(string state) =>
        state.StartsWith("08", StringComparison.Ordinal)
        || state.StartsWith("28", StringComparison.Ordinal)
        || state is "3D000" or "53300" or "57P01" or "57P02" or "57P03";

    private static string FormatServerMessage(PostgresException pg)
    {
        var text = pg.MessageText;
        if (!string.IsNullOrWhiteSpace(pg.Detail))
        {
            text += " Detail: " + pg.Detail;
        }

        if (!string.IsNullOrWhiteSpace(pg.Hint))
        {
            text += " Hint: " + pg.Hint;
        }

        return Redact(text) + $" (SQLSTATE {pg.SqlState})";
    }

    private static string DescribeConnectionFailure(NpgsqlException exception)
    {
        // Npgsql's own message ("Failed to connect to 127.0.0.1:5432") names the endpoint
        // but never the password; the inner socket or TLS error says why.
        var inner = exception.InnerException;
        return inner is null || string.IsNullOrWhiteSpace(inner.Message)
            ? exception.Message
            : exception.Message + " (" + inner.Message + ")";
    }

    private static bool IsConnectFailure(NpgsqlException exception) =>
        exception.Message.Contains("connect", StringComparison.OrdinalIgnoreCase);

    private static T? FindInner<T>(Exception exception)
        where T : Exception
    {
        for (var e = exception.InnerException; e is not null; e = e.InnerException)
        {
            if (e is T match)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// Removes password values written as <c>key=value</c>, in libpq (<c>password=x</c>,
    /// <c>password='x y'</c>), ADO.NET (<c>Password=x;</c>) or URL (<c>user:secret@host</c>)
    /// form. Server messages normally contain none, but some do: dblink and postgres_fdw
    /// can echo a connection string an agent wrote.
    /// </summary>
    internal static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = KeyValuePassword().Replace(text, m => m.Groups["key"].Value + "=***");
        return UrlPassword().Replace(text, m => m.Groups["scheme"].Value + m.Groups["user"].Value + ":***@");
    }

    [GeneratedRegex(
        """(?<key>\b(?:password|pwd|sslpassword|ssl\s+password)\s*)=\s*(?:'(?:[^'\\]|\\.|'')*'|"(?:[^"]|"")*"|[^\s;,)]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValuePassword();

    [GeneratedRegex(
        """(?<scheme>\b[a-z][a-z0-9+.\-]*://)(?<user>[^:/@\s]*):[^@/\s]*@""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword();
}
