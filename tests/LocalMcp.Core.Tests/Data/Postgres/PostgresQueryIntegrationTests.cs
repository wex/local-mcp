using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using Npgsql;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary>Connecting, reading every type family, binding parameters and committing writes, against a real server.</summary>
[Collection(PostgresServerGroup.Name)]
public sealed class PostgresQueryIntegrationTests(PostgresServerFixture server)
{
    /// <summary>Marks a value the driver leaves to the pipeline's generic CLR mapping.</summary>
    private const string Pipeline = "<pipeline>";

    [Fact]
    public async Task Connects_with_the_profile_and_secret()
    {
        server.SkipIfUnavailable();
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);

        var rows = await server.QueryOnAsync(connection, "SELECT current_user::text, current_setting('application_name')");
        Assert.Equal(server.UserName, rows[0][0].Clr);
        Assert.Equal("local-mcp", rows[0][1].Clr);

        // Persist Security Info is off, so the open connection no longer shows the password.
        // (Checked by key: the container's default password is also its user and database name.)
        Assert.DoesNotContain("Password", connection.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Wrong_password_is_connection_failed_without_the_password()
    {
        server.SkipIfUnavailable();
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            server.Driver.OpenAsync(server.Profile, "wrong-password-123", AccessMode.ReadOnly, TestContext.Current.CancellationToken));
        var mapped = server.Driver.TranslateException(e);
        Assert.NotNull(mapped);
        Assert.Equal(ErrorCode.ConnectionFailed, mapped.Code);
        Assert.DoesNotContain("wrong-password-123", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_database_is_connection_failed()
    {
        server.SkipIfUnavailable();
        var profile = server.Profile with
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(server.Profile.ConnectionString) { Database = "no_such_db" }.ConnectionString,
        };
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            server.Driver.OpenAsync(profile, server.Secret, AccessMode.ReadOnly, TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.ConnectionFailed, server.Driver.TranslateException(e)?.Code);
    }

    [Theory]
    // Left to the pipeline: integers, floats, booleans, text, bytea, money.
    [InlineData("1::int2", "INT2", Pipeline)]
    [InlineData("2::int4", "INT4", Pipeline)]
    [InlineData("9007199254740993::int8", "INT8", Pipeline)]
    [InlineData("1.5::float4", "FLOAT4", Pipeline)]
    [InlineData("2.5::float8", "FLOAT8", Pipeline)]
    [InlineData("true", "BOOL", Pipeline)]
    [InlineData("'x'::text", "TEXT", Pipeline)]
    [InlineData("'y'::varchar(5)", "VARCHAR", Pipeline)]
    [InlineData("'z'::char(3)", "BPCHAR", Pipeline)]
    [InlineData("'\\xdeadbeef'::bytea", "BYTEA", Pipeline)]
    [InlineData("12.34::money", "MONEY", Pipeline)]
    [InlineData("'<a/>'::xml", "XML", Pipeline)]
    // numeric as exact text.
    [InlineData("12345.67::numeric(10,2)", "NUMERIC", "\"12345.67\"")]
    [InlineData("1.50::numeric", "NUMERIC", "\"1.50\"")]
    [InlineData("'123456789012345678901234567890'::numeric", "NUMERIC", "\"123456789012345678901234567890\"")]
    [InlineData("'NaN'::numeric", "NUMERIC", "\"NaN\"")]
    [InlineData("'-Infinity'::numeric", "NUMERIC", "\"-Infinity\"")]
    [InlineData("0.1234567890123456789012345678901::numeric", "NUMERIC", "\"0.1234567890123456789012345678901\"")]
    [InlineData("0::numeric(5,2)", "NUMERIC", "\"0.00\"")]
    // JSON embedded.
    [InlineData("'{\"a\": 1, \"b\": [true, null]}'::jsonb", "JSONB", "{\"a\":1,\"b\":[true,null]}")]
    [InlineData("'[1, 2]'::json", "JSON", "[1,2]")]
    [InlineData("'\"s\"'::jsonb", "JSONB", "\"s\"")]
    [InlineData("'null'::jsonb", "JSONB", "null")]
    // Arrays.
    [InlineData("ARRAY[1, NULL, 3]::int4[]", "INT4[]", "[1,null,3]")]
    [InlineData("ARRAY[[1, 2], [3, 4]]::int4[]", "INT4[]", "[[1,2],[3,4]]")]
    [InlineData("ARRAY['a', 'b']::text[]", "TEXT[]", "[\"a\",\"b\"]")]
    [InlineData("ARRAY[9007199254740993]::int8[]", "INT8[]", "[\"9007199254740993\"]")]
    [InlineData("ARRAY[1.50, NULL, 'NaN']::numeric[]", "NUMERIC[]", "[\"1.50\",null,\"NaN\"]")]
    [InlineData("ARRAY['{\"k\": 1}'::jsonb]", "JSONB[]", "[{\"k\":1}]")]
    [InlineData("ARRAY['2024-01-02T03:04:05Z'::timestamptz]", "TIMESTAMPTZ[]", "[\"2024-01-02T03:04:05Z\"]")]
    [InlineData("ARRAY['1 mon'::interval]", "INTERVAL[]", "[\"P1M\"]")]
    [InlineData("'{}'::int4[]", "INT4[]", "[]")]
    // Date and time.
    [InlineData("'2024-01-02 03:04:05.123456+02'::timestamptz", "TIMESTAMPTZ", "\"2024-01-02T01:04:05.123456Z\"")]
    [InlineData("'infinity'::timestamptz", "TIMESTAMPTZ", "\"infinity\"")]
    [InlineData("'2024-01-02 03:04:05'::timestamp", "TIMESTAMP", "\"2024-01-02T03:04:05\"")]
    [InlineData("'2024-01-02'::date", "DATE", "\"2024-01-02\"")]
    [InlineData("'13:14:15.5'::time", "TIME", "\"13:14:15.5\"")]
    [InlineData("'13:14:15+02'::timetz", "TIMETZ", "\"13:14:15+02:00\"")]
    [InlineData("'1 year 2 mons 3 days 04:05:06.5'::interval", "INTERVAL", "\"P1Y2M3DT4H5M6.5S\"")]
    // Other types as text or structures.
    [InlineData("'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'::uuid", "UUID", "\"a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11\"")]
    [InlineData("'192.168.0.1/24'::inet", "INET", "\"192.168.0.1/24\"")]
    [InlineData("'192.168.0.1'::inet", "INET", "\"192.168.0.1\"")]
    [InlineData("'10.0.0.0/8'::cidr", "CIDR", "\"10.0.0.0/8\"")]
    [InlineData("'08:00:2b:01:02:03'::macaddr", "MACADDR", "\"08:00:2b:01:02:03\"")]
    [InlineData("B'1010'::bit(4)", "BIT", "\"1010\"")]
    [InlineData("B'101'::varbit", "VARBIT", "\"101\"")]
    [InlineData("'a=>1, b=>NULL'::hstore", "HSTORE", "{\"a\":\"1\",\"b\":null}")]
    [InlineData("'[1,5)'::int4range", "INT4RANGE", "\"[1,5)\"")]
    [InlineData("'(1.5,2)'::point", "POINT", "\"(1.5,2)\"")]
    [InlineData("42::oid", "OID", "42")]
    [InlineData("'x'::\"char\"", "CHAR", "\"x\"")]
    public async Task Reads_every_type_family(string expression, string expectedType, string expectedJson)
    {
        server.SkipIfUnavailable();
        var cell = (await server.QueryAsync("SELECT " + expression))[0][0];
        Assert.Equal(expectedType, cell.Type);
        if (expectedJson == Pipeline)
        {
            Assert.False(cell.Handled, $"{expression} should be left to the pipeline");
            Assert.NotNull(cell.Clr);
        }
        else
        {
            Assert.True(cell.Handled, $"{expression} should be read by the driver");
            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(expectedJson), cell.Json),
                $"{expression}: expected {expectedJson}, got {cell.Json?.ToJsonString() ?? "null"}");
        }
    }

    [Fact]
    public async Task Null_is_left_to_the_pipeline()
    {
        server.SkipIfUnavailable();
        var cell = (await server.QueryAsync("SELECT NULL::jsonb"))[0][0];
        Assert.Equal("JSONB", cell.Type);
        Assert.Null(cell.Clr);
    }

    [Fact]
    public async Task Record_and_domain_values()
    {
        server.SkipIfUnavailable();
        var record = (await server.QueryAsync("SELECT ROW(1, 'x')"))[0][0];
        Assert.Equal("RECORD", record.Type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[1,\"x\"]"), record.Json));

        // The server describes a domain-typed column with its base type.
        var domain = (await server.QueryAsync("SELECT '{\"a\": 1}'::lm.doc"))[0][0];
        Assert.Equal("JSONB", domain.Type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("{\"a\":1}"), domain.Json));
    }

    [Fact]
    public async Task Parameters_bind_positionally_with_their_types()
    {
        server.SkipIfUnavailable();
        var row = (await server.QueryAsync(
            "SELECT $1::text, $2 + 1, $3 * 2, $4::numeric + 1, NOT $5, $6::text IS NULL",
            "a", 41L, 1.25, 1.10m, false, null))[0];
        Assert.Equal("a", row[0].Clr);
        Assert.Equal(42L, row[1].Clr);
        Assert.Equal(2.5, row[2].Clr);
        Assert.Equal("\"2.10\"", row[3].Json?.ToJsonString());
        Assert.Equal(true, row[4].Clr);
        Assert.Equal(true, row[5].Clr);
    }

    [Fact]
    public async Task String_parameters_take_the_type_the_statement_needs()
    {
        server.SkipIfUnavailable();
        var rows = await server.QueryAsync(
            "SELECT count(*) FROM lm.items WHERE name = $1 AND created_at >= $2 AND id >= $3 AND price < $4",
            "seed", "2019-12-31", "1", "100");
        Assert.Equal(1L, rows[0][0].Clr);
    }

    [Fact]
    public async Task Question_mark_free_jsonb_operators_work_with_parameters()
    {
        server.SkipIfUnavailable();
        var rows = await server.QueryAsync("SELECT '{\"a\": {\"b\": 2}}'::jsonb #> $1::text[]", "{a,b}");
        Assert.Equal("2", rows[0][0].Json?.ToJsonString());
    }

    [Fact]
    public async Task Exec_commits_and_reports_rows_affected()
    {
        server.SkipIfUnavailable();
        var name = "exec-" + Guid.NewGuid().ToString("N");
        Assert.Equal(1, await server.ExecAsync("INSERT INTO lm.items (name, price) VALUES ($1, $2)", name, 12.5m));
        Assert.Equal(1, await server.ExecAsync("UPDATE lm.items SET price = price + $1 WHERE name = $2", 1L, name));

        var rows = await server.QueryAsync("SELECT price FROM lm.items WHERE name = $1", name);
        Assert.Equal("\"13.50\"", rows[0][0].Json?.ToJsonString());

        Assert.Equal(1, await server.ExecAsync("DELETE FROM lm.items WHERE name = $1", name));
    }

    [Fact]
    public async Task Exec_can_run_ddl()
    {
        server.SkipIfUnavailable();
        var table = "lm.ddl_" + Guid.NewGuid().ToString("N")[..8];
        await server.ExecAsync($"CREATE TABLE {table} (id int)");
        await using (var connection = await server.OpenAsync(AccessMode.ReadOnly))
        {
            Assert.NotNull(await server.Driver.DescribeTableAsync(connection, table, TestContext.Current.CancellationToken));
        }

        await server.ExecAsync($"DROP TABLE {table}");
    }

    [Fact]
    public async Task Syntax_error_is_a_query_error()
    {
        server.SkipIfUnavailable();
        var e = await Assert.ThrowsAsync<PostgresException>(() => server.QueryAsync("SELEC 1"));
        var mapped = server.Driver.TranslateException(e);
        Assert.Equal(ErrorCode.QueryError, mapped?.Code);
        Assert.Contains("42601", mapped!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Statement_timeout_is_a_timeout()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        await using var transaction = await server.Driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, ct);
        await using (var set = new NpgsqlCommand("SET LOCAL statement_timeout = '50ms'", connection, (NpgsqlTransaction)transaction))
        {
            await set.ExecuteNonQueryAsync(ct);
        }

        await using var sleep = new NpgsqlCommand("SELECT pg_sleep(2)", connection, (NpgsqlTransaction)transaction);
        var e = await Assert.ThrowsAsync<PostgresException>(() => sleep.ExecuteNonQueryAsync(ct));
        Assert.Equal("57014", e.SqlState);
        Assert.Equal(ErrorCode.Timeout, server.Driver.TranslateException(e)?.Code);
    }

    [Fact]
    public async Task Command_timeout_is_a_timeout()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        await using var transaction = await server.Driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, ct);
        await using var command = new NpgsqlCommand("SELECT pg_sleep(5)", connection, (NpgsqlTransaction)transaction) { CommandTimeout = 1 };
        var e = await Assert.ThrowsAnyAsync<Exception>(() => command.ExecuteNonQueryAsync(ct));
        Assert.Equal(ErrorCode.Timeout, server.Driver.TranslateException(e)?.Code);
    }
}
