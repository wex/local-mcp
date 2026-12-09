using System.Net.Sockets;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;
using Npgsql;

namespace LocalMcp.Core.Tests.Data.Postgres;

public sealed class PostgresErrorTests
{
    private readonly PostgresDriver _driver = new();

    private static PostgresException ServerError(string sqlState, string message = "boom", string? detail = null, string? hint = null) =>
        new(message, "ERROR", "ERROR", sqlState, detail, hint, 0, 0, null, null, null, null, null, null, null, null, null, null);

    [Theory]
    [InlineData("25006", ErrorCode.ReadOnlyViolation)]
    [InlineData("57014", ErrorCode.Timeout)]
    [InlineData("28P01", ErrorCode.ConnectionFailed)]
    [InlineData("28000", ErrorCode.ConnectionFailed)]
    [InlineData("3D000", ErrorCode.ConnectionFailed)]
    [InlineData("08006", ErrorCode.ConnectionFailed)]
    [InlineData("53300", ErrorCode.ConnectionFailed)]
    [InlineData("57P01", ErrorCode.ConnectionFailed)]
    [InlineData("42P01", ErrorCode.QueryError)]
    [InlineData("42501", ErrorCode.QueryError)]
    [InlineData("23505", ErrorCode.QueryError)]
    [InlineData("25001", ErrorCode.QueryError)]
    public void Server_errors_map_by_sqlstate(string sqlState, ErrorCode expected)
    {
        var mapped = _driver.TranslateException(ServerError(sqlState));
        Assert.NotNull(mapped);
        Assert.Equal(expected, mapped.Code);
        Assert.Contains("SQLSTATE " + sqlState, mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_only_violation_tells_the_agent_what_to_use_instead()
    {
        var mapped = _driver.TranslateException(ServerError("25006", "cannot execute INSERT in a read-only transaction"));
        Assert.NotNull(mapped);
        Assert.StartsWith("cannot execute INSERT in a read-only transaction", mapped.Message, StringComparison.Ordinal);
        Assert.Contains("db_exec", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Query_error_carries_detail_and_hint()
    {
        var mapped = _driver.TranslateException(ServerError(
            "23505",
            "duplicate key value violates unique constraint \"users_email_key\"",
            "Key (email)=(a@example.com) already exists.",
            "Try another email."));
        Assert.NotNull(mapped);
        Assert.Equal(
            "duplicate key value violates unique constraint \"users_email_key\" Detail: Key (email)=(a@example.com) already exists. Hint: Try another email. (SQLSTATE 23505)",
            mapped.Message);
    }

    [Fact]
    public void Passwords_in_server_messages_are_redacted()
    {
        // dblink and postgres_fdw can echo a connection string the agent wrote.
        var mapped = _driver.TranslateException(ServerError(
            "08001",
            "could not establish connection",
            "host=10.0.0.5 user=admin password=hunter2 dbname=x"));
        Assert.NotNull(mapped);
        Assert.DoesNotContain("hunter2", mapped.Message, StringComparison.Ordinal);
        Assert.Contains("password=***", mapped.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("password=hunter2 dbname=x", "password=*** dbname=x")]
    [InlineData("PASSWORD = 'hunter 2' dbname=x", "PASSWORD =*** dbname=x")]
    [InlineData("Host=h;Password=hunter2;Database=d", "Host=h;Password=***;Database=d")]
    [InlineData("Host=h;Pwd=\"hun;ter2\";Database=d", "Host=h;Pwd=***;Database=d")]
    [InlineData("postgresql://admin:hunter2@db:5432/app", "postgresql://admin:***@db:5432/app")]
    [InlineData("relation \"users\" does not exist", "relation \"users\" does not exist")]
    public void Redact_removes_password_values(string input, string expected) =>
        Assert.Equal(expected, PostgresErrors.Redact(input));

    [Fact]
    public void Command_timeout_maps_to_timeout()
    {
        var e = new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));
        Assert.Equal(ErrorCode.Timeout, _driver.TranslateException(e)?.Code);
        Assert.Equal(ErrorCode.Timeout, _driver.TranslateException(new TimeoutException())?.Code);
    }

    [Fact]
    public void Connect_timeout_and_socket_errors_map_to_connection_failed()
    {
        var timeout = new NpgsqlException("Failed to connect to 10.0.0.5:5432", new TimeoutException());
        Assert.Equal(ErrorCode.ConnectionFailed, _driver.TranslateException(timeout)?.Code);

        var refused = new NpgsqlException("Failed to connect to 127.0.0.1:1", new SocketException((int)SocketError.ConnectionRefused));
        var mapped = _driver.TranslateException(refused);
        Assert.NotNull(mapped);
        Assert.Equal(ErrorCode.ConnectionFailed, mapped.Code);
        Assert.StartsWith("Cannot connect to the PostgreSQL server: Failed to connect to 127.0.0.1:1", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unrelated_exceptions_are_not_recognised()
    {
        Assert.Null(_driver.TranslateException(new InvalidOperationException("x")));
        Assert.Null(_driver.TranslateException(new OperationCanceledException()));
    }

    [Fact]
    public void Already_translated_exceptions_pass_through()
    {
        var e = new LocalMcpException(ErrorCode.ConnectionFailed, "bad connection string");
        Assert.Same(e, _driver.TranslateException(e));
    }

    [Fact]
    public async Task Failed_connect_is_translated_without_the_password()
    {
        // Nothing listens on port 1; no server is needed for this test.
        var profile = new Profile
        {
            Name = "unreachable",
            Kind = DatabaseKind.PostgreSql,
            ConnectionString = "Host=127.0.0.1;Port=1;Username=u;Database=d;Timeout=5",
        };

        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            _driver.OpenAsync(profile, "hunter2-secret", AccessMode.ReadOnly, TestContext.Current.CancellationToken));
        var mapped = _driver.TranslateException(e);
        Assert.NotNull(mapped);
        Assert.Equal(ErrorCode.ConnectionFailed, mapped.Code);
        Assert.DoesNotContain("hunter2-secret", mapped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Username=", mapped.Message, StringComparison.OrdinalIgnoreCase);
    }
}
