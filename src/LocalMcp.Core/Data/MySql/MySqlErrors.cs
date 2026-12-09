using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using MySqlConnector;

namespace LocalMcp.Core.Data.MySql;

/// <summary>Maps MySqlConnector exceptions to SPEC 6 error codes with redacted messages.</summary>
internal static partial class MySqlErrors
{
    /// <summary>ER_CANT_EXECUTE_IN_READ_ONLY_TRANSACTION, the same number on MySQL and MariaDB.</summary>
    public const int CantExecuteInReadOnlyTransaction = 1792;

    /// <summary>SQLSTATE of a write in a read-only transaction (class 25, invalid transaction state).</summary>
    private const string ReadOnlySqlState = "25006";

    private static readonly HashSet<int> TimeoutNumbers =
    [
        1205, // ER_LOCK_WAIT_TIMEOUT
        1317, // ER_QUERY_INTERRUPTED (KILL QUERY, what a client-side command timeout sends)
        1969, // MariaDB ER_STATEMENT_TIMEOUT (max_statement_time)
        3024, // MySQL ER_QUERY_TIMEOUT (MAX_EXECUTION_TIME)
    ];

    private static readonly HashSet<int> ConnectionNumbers =
    [
        1040, // ER_CON_COUNT_ERROR (too many connections)
        1042, // ER_BAD_HOST_ERROR, also MySqlConnector's UnableToConnectToHost
        1043, // ER_HANDSHAKE_ERROR
        1044, // ER_DBACCESS_DENIED_ERROR
        1045, // ER_ACCESS_DENIED_ERROR
        1049, // ER_BAD_DB_ERROR (unknown database in the connection string)
        1129, // ER_HOST_IS_BLOCKED
        1130, // ER_HOST_NOT_PRIVILEGED
        1251, // ER_NOT_SUPPORTED_AUTH_MODE
        1698, // ER_ACCESS_DENIED_NO_PASSWORD_ERROR
        1820, // ER_MUST_CHANGE_PASSWORD
        1862, // ER_MUST_CHANGE_PASSWORD_LOGIN
        2002, // CR_CONNECTION_ERROR
        2003, // CR_CONN_HOST_ERROR
        2005, // CR_UNKNOWN_HOST
        2006, // CR_SERVER_GONE_ERROR
        2013, // CR_SERVER_LOST
        2026, // CR_SSL_CONNECTION_ERROR
        2059, // CR_AUTH_PLUGIN_CANNOT_LOAD
        2061, // CR_AUTH_PLUGIN_ERR
        3118, // ER_ACCOUNT_HAS_BEEN_LOCKED
        3159, // ER_SECURE_TRANSPORT_REQUIRED
        4031, // ER_CLIENT_INTERACTION_TIMEOUT (disconnected for inactivity)
    ];

    public static LocalMcpException? Translate(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            LocalMcpException already => already,
            MySqlException mySql => FromMySqlException(mySql),
            MySqlEndOfStreamException or SocketException or IOException => new LocalMcpException(
                ErrorCode.ConnectionFailed,
                "The connection to the MySQL server failed or was lost.",
                exception),
            _ => null,
        };
    }

    private static LocalMcpException FromMySqlException(MySqlException exception)
    {
        var number = exception.Number;
        var message = Redact(exception.Message);
        var detail = number > 0
            ? string.Create(CultureInfo.InvariantCulture, $"MySQL error {number}: {message}")
            : message;

        if (number == CantExecuteInReadOnlyTransaction || exception.SqlState == ReadOnlySqlState)
        {
            return new LocalMcpException(
                ErrorCode.ReadOnlyViolation,
                $"The statement tries to change data, which a read-only call does not allow. {detail}",
                exception);
        }

        if (exception.ErrorCode == MySqlErrorCode.CommandTimeoutExpired || TimeoutNumbers.Contains(number))
        {
            return new LocalMcpException(ErrorCode.Timeout, $"The statement ran out of time. {detail}", exception);
        }

        if (IsConnectionFailure(exception))
        {
            return new LocalMcpException(ErrorCode.ConnectionFailed, $"Cannot connect to the MySQL server. {detail}", exception);
        }

        return new LocalMcpException(ErrorCode.QueryError, detail, exception);
    }

    private static bool IsConnectionFailure(MySqlException exception)
    {
        if (ConnectionNumbers.Contains(exception.Number))
        {
            return true;
        }

        // SQLSTATE class 08 is "connection exception", 28 "invalid authorization specification".
        if (exception.SqlState is { Length: 5 } state && (state.StartsWith("08", StringComparison.Ordinal) || state.StartsWith("28", StringComparison.Ordinal)))
        {
            return true;
        }

        return exception.InnerException is SocketException or IOException or TimeoutException;
    }

    /// <summary>
    /// Removes <c>password=...</c> / <c>pwd=...</c> values in case a connection string ever
    /// ends up in a driver message. Server messages do not contain the password, and the
    /// driver never builds a message from the connection string.
    /// </summary>
    internal static string Redact(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PasswordPattern().Replace(message, m => m.Groups["key"].Value + "=***");
    }

    [GeneratedRegex("""(?<key>\b(?:password|pwd))\s*=\s*(?:"[^"]*"|'[^']*'|[^;]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordPattern();
}
