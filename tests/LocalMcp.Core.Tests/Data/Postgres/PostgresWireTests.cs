using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;
using Npgsql;
using static LocalMcp.Core.Tests.Data.Postgres.FakePostgresServer;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary>
/// The driver against <see cref="FakePostgresServer"/>: what it makes Npgsql send, and how
/// it reads binary values Npgsql decodes. Runs without Docker.
/// </summary>
public sealed class PostgresWireTests : IAsyncDisposable
{
    private readonly FakePostgresServer _server = new();
    private readonly PostgresDriver _driver = new();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private Profile Profile => new() { Name = "fake", Kind = DatabaseKind.PostgreSql, ConnectionString = _server.ConnectionString };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<NpgsqlConnection> OpenAsync(AccessMode mode = AccessMode.ReadOnly, string? secret = null) =>
        (NpgsqlConnection)await _driver.OpenAsync(Profile, secret, mode, Ct);

    [Fact]
    public async Task Read_only_connections_send_the_startup_option()
    {
        await using (await OpenAsync(AccessMode.ReadOnly))
        {
        }

        await using (await OpenAsync(AccessMode.ReadWrite))
        {
        }

        var startups = _server.Startups.ToArray();
        Assert.Equal("-c default_transaction_read_only=on", startups[0]["options"]);
        Assert.False(startups[1].ContainsKey("options"));
        Assert.All(startups, s => Assert.Equal("local-mcp", s["application_name"]));
    }

    [Fact]
    public async Task The_secret_is_sent_as_the_password()
    {
        _server.RequirePassword = "s3cret";
        await using (await OpenAsync(secret: "s3cret"))
        {
        }

        Assert.Equal(["s3cret"], _server.Passwords);
    }

    [Fact]
    public async Task Both_secrets_open_the_connection()
    {
        _server.RequirePassword = "s3cret";
        await using (var connection = (NpgsqlConnection)await _driver.OpenAsync(Profile, new ProfileSecrets("s3cret", "KeyPass4471"), AccessMode.ReadOnly, Ct))
        {
            // The fake server refuses TLS, so the key password is never used. Persist Security
            // Info=false hides the password from the open connection; Npgsql (10.0) leaves
            // SSL Password in it, which is harmless only because no connection object ever
            // leaves the pipeline.
            Assert.DoesNotContain("s3cret", connection.ConnectionString, StringComparison.Ordinal);
        }

        Assert.Equal(["s3cret"], _server.Passwords);
    }

    [Fact]
    public async Task Tls_failure_with_a_client_key_password_does_not_quote_it()
    {
        // SSL Mode=Require against a server that refuses TLS fails before any key is loaded.
        var profile = Profile with { ConnectionString = _server.ConnectionString.Replace("SSL Mode=Disable", "SSL Mode=Require", StringComparison.Ordinal) };
        var e = await Assert.ThrowsAnyAsync<Exception>(() => _driver.OpenAsync(profile, new ProfileSecrets("pw", "KeyPass4471"), AccessMode.ReadOnly, Ct));

        Assert.DoesNotContain("KeyPass4471", e.ToString(), StringComparison.Ordinal);
        var mapped = _driver.TranslateException(e);
        Assert.NotNull(mapped);
        Assert.Equal(ErrorCode.ConnectionFailed, mapped.Code);
        Assert.DoesNotContain("KeyPass4471", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authentication_failure_is_connection_failed_without_the_password()
    {
        _server.RequirePassword = "right";
        var e = await Assert.ThrowsAnyAsync<Exception>(() => OpenAsync(secret: "wrong-pass-77"));
        var mapped = _driver.TranslateException(e);
        Assert.NotNull(mapped);
        Assert.Equal(ErrorCode.ConnectionFailed, mapped.Code);
        Assert.Contains("28P01", mapped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-pass-77", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_transaction_is_begun_and_set_read_only()
    {
        await using var connection = await OpenAsync();
        await using var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct);
        await transaction.RollbackAsync(Ct);

        var statements = _server.Statements.Select(s => s.Trim()).ToList();
        var begin = statements.FindIndex(s => s.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
        Assert.True(begin >= 0, string.Join(" | ", statements));
        Assert.Equal("SET TRANSACTION READ ONLY", statements[begin + 1]);
    }

    [Fact]
    public async Task Read_write_transaction_is_a_plain_begin()
    {
        await using var connection = await OpenAsync(AccessMode.ReadWrite);
        await using var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadWrite, Ct);
        await using (var command = new NpgsqlCommand("SELECT 1", connection, (NpgsqlTransaction)transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);
        Assert.DoesNotContain(_server.Statements, s => s.Contains("READ ONLY", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Parameters_go_out_with_the_expected_types()
    {
        const string sql = "SELECT $1, $2, $3, $4, $5, $6";
        await using var connection = await OpenAsync();
        await using (var command = new NpgsqlCommand(sql, connection))
        {
            _driver.BindParameters(command, ["2024-01-01", 42L, 1.5, 12.34m, true, null]);
            await command.ExecuteNonQueryAsync(Ct);
        }

        var parameters = _server.Parameters.ToArray();
        Assert.Equal(6, parameters.Length);

        // unknown (705), as text: the server infers the type from the context.
        Assert.Equal(705u, parameters[0].Oid);
        Assert.Equal(0, parameters[0].Format);
        Assert.Equal("2024-01-01", Encoding.UTF8.GetString(parameters[0].Value!));

        Assert.Equal(20u, parameters[1].Oid);
        Assert.Equal(701u, parameters[2].Oid);
        Assert.Equal(1700u, parameters[3].Oid);
        Assert.Equal(16u, parameters[4].Oid);

        // NULL without a type.
        Assert.Null(parameters[5].Value);
        Assert.Contains(parameters[5].Oid, new uint[] { 0, 705 });
    }

    [Fact]
    public async Task Server_errors_are_translated()
    {
        _server.Fail("INSERT INTO t VALUES (1)", "25006", "cannot execute INSERT in a read-only transaction");
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO t VALUES (1)", connection);
        var e = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        var mapped = _driver.TranslateException(e);
        Assert.Equal(ErrorCode.ReadOnlyViolation, mapped?.Code);
        Assert.StartsWith("cannot execute INSERT in a read-only transaction", mapped?.Message, StringComparison.Ordinal);
    }

    private static readonly Dictionary<string, (string Label, Column Column, string Type, string Json)> Cases = new()
    {
        // Left to the pipeline.
        ["int8"] = ("int8", new Column("v", 20, Binary(w => w.Int64(9_007_199_254_740_993))), "INT8", Pipeline),
        ["text"] = ("text", new Column("v", 25, "hi"u8.ToArray()), "TEXT", Pipeline),
        ["money"] = ("money", new Column("v", 790, Binary(w => w.Int64(1234))), "MONEY", Pipeline),

        // numeric: exact text, including the paths past decimal.
        ["numeric 1.50"] = ("numeric 1.50", new Column("v", 1700, Numeric(weight: 0, dscale: 2, sign: 0, 1, 5000)), "NUMERIC", "\"1.50\""),
        ["numeric -12345.678"] = ("numeric -12345.678", new Column("v", 1700, Numeric(weight: 1, dscale: 3, sign: 0x4000, 1, 2345, 6780)), "NUMERIC", "\"-12345.678\""),
        ["numeric 30 digits"] = ("numeric 30 digits", new Column("v", 1700, Numeric(weight: 7, dscale: 0, sign: 0, 12, 3456, 7890, 1234, 5678, 9012, 3456, 7890)), "NUMERIC", "\"123456789012345678901234567890\""),
        ["numeric NaN"] = ("numeric NaN", new Column("v", 1700, Numeric(weight: 0, dscale: 0, sign: unchecked((short)0xC000))), "NUMERIC", "\"NaN\""),
        ["numeric infinity"] = ("numeric infinity", new Column("v", 1700, Numeric(weight: 0, dscale: 0, sign: unchecked((short)0xD000))), "NUMERIC", "\"Infinity\""),

        ["numeric -Infinity"] = ("numeric -Infinity", new Column("v", 1700, Numeric(weight: 0, dscale: 0, sign: unchecked((short)0xF000))), "NUMERIC", "\"-Infinity\""),
        ["numeric 31 fraction digits"] = ("numeric 31 fraction digits", new Column("v", 1700, Numeric(weight: -1, dscale: 31, sign: 0, 1234, 5678, 9012, 3456, 7890, 1234, 5678, 9010)), "NUMERIC", "\"0.1234567890123456789012345678901\""),
        ["numeric[] with NaN and NULL"] = ("numeric[] with NaN and NULL", new Column("v", 1231, NumericArray(Numeric(weight: 0, dscale: 2, sign: 0, 1, 5000), null, Numeric(weight: 0, dscale: 0, sign: unchecked((short)0xC000)))), "NUMERIC[]", "[\"1.50\",null,\"NaN\"]"),

        // JSON.
        ["jsonb"] = ("jsonb", new Column("v", 3802, [1, .. """{"a": 1, "b": [true, null]}"""u8]), "JSONB", """{"a":1,"b":[true,null]}"""),
        ["json"] = ("json", new Column("v", 114, "[1, 2]"u8.ToArray()), "JSON", "[1,2]"),

        // Arrays, with NULL elements and two dimensions.
        ["int4[]"] = ("int4[]", new Column("v", 1007, IntArray([3], [1, null, 3])), "INT4[]", "[1,null,3]"),
        ["int4[][]"] = ("int4[][]", new Column("v", 1007, IntArray([2, 2], [1, 2, 3, 4])), "INT4[]", "[[1,2],[3,4]]"),

        ["interval[]"] = ("interval[]", new Column("v", 1187, ArrayOf(1186, Binary(w => w.Int64(0).Int32(0).Int32(1)), null)), "INTERVAL[]", "[\"P1M\",null]"),
        ["timestamptz[]"] = ("timestamptz[]", new Column("v", 1185, ArrayOf(1184, Binary(w => w.Int64(Micros(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)))))), "TIMESTAMPTZ[]", "[\"2024-01-02T03:04:05Z\"]"),
        ["jsonb[]"] = ("jsonb[]", new Column("v", 3807, ArrayOf(3802, [1, .. """{"k": 1}"""u8])), "JSONB[]", "[{\"k\":1}]"),
        ["int8[]"] = ("int8[]", new Column("v", 1016, ArrayOf(20, Binary(w => w.Int64(9_007_199_254_740_993)), Binary(w => w.Int64(1)))), "INT8[]", "[\"9007199254740993\",1]"),
        ["text[]"] = ("text[]", new Column("v", 1009, ArrayOf(25, "a"u8.ToArray(), null)), "TEXT[]", "[\"a\",null]"),

        // Date and time.
        ["timestamptz"] = ("timestamptz", new Column("v", 1184, Binary(w => w.Int64(Micros(new DateTime(2024, 1, 2, 1, 4, 5, DateTimeKind.Utc)) + 123_456))), "TIMESTAMPTZ", "\"2024-01-02T01:04:05.123456Z\""),
        ["timestamptz infinity"] = ("timestamptz infinity", new Column("v", 1184, Binary(w => w.Int64(long.MaxValue))), "TIMESTAMPTZ", "\"infinity\""),
        ["timestamp"] = ("timestamp", new Column("v", 1114, Binary(w => w.Int64(Micros(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc))))), "TIMESTAMP", "\"2024-01-02T03:04:05\""),
        ["date"] = ("date", new Column("v", 1082, Binary(w => w.Int32(8767))), "DATE", "\"2024-01-02\""),
        ["date infinity"] = ("date infinity", new Column("v", 1082, Binary(w => w.Int32(int.MaxValue))), "DATE", "\"infinity\""),
        ["time"] = ("time", new Column("v", 1083, Binary(w => w.Int64(47_655_500_000))), "TIME", "\"13:14:15.5\""),
        ["timetz"] = ("timetz", new Column("v", 1266, Binary(w => w.Int64(47_655_000_000).Int32(-7200))), "TIMETZ", "\"13:14:15+02:00\""),
        ["interval with months"] = ("interval with months", new Column("v", 1186, Binary(w => w.Int64(14_706_500_000).Int32(3).Int32(14))), "INTERVAL", "\"P1Y2M3DT4H5M6.5S\""),

        // Other types.
        ["uuid"] = ("uuid", new Column("v", 2950, Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11").ToByteArray(bigEndian: true)), "UUID", "\"a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11\""),
        ["inet /24"] = ("inet /24", new Column("v", 869, [2, 24, 0, 4, 192, 168, 0, 1]), "INET", "\"192.168.0.1/24\""),
        ["inet host"] = ("inet host", new Column("v", 869, [2, 32, 0, 4, 192, 168, 0, 1]), "INET", "\"192.168.0.1\""),
        ["cidr"] = ("cidr", new Column("v", 650, [2, 8, 1, 4, 10, 0, 0, 0]), "CIDR", "\"10.0.0.0/8\""),
        ["macaddr"] = ("macaddr", new Column("v", 829, [0x08, 0x00, 0x2b, 0x01, 0x02, 0x03]), "MACADDR", "\"08:00:2b:01:02:03\""),
        ["bit(4)"] = ("bit(4)", new Column("v", 1560, Binary(w => w.Int32(4).Byte(0xA0))), "BIT", "\"1010\""),
        ["oid"] = ("oid", new Column("v", 26, Binary(w => w.Int32(42))), "OID", "42"),
    };

    private const string Pipeline = "<pipeline>";

    public static TheoryData<string> Values() => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(Values))]
    public async Task Reads_binary_values(string label)
    {
        var (_, column, expectedType, expectedJson) = Cases[label];
        var sql = "SELECT /* " + label + " */ v";
        _server.Respond(sql, column);
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        Assert.Equal(expectedType, _driver.GetColumnTypeName(reader, 0));
        var handled = _driver.TryReadValue(reader, 0, out var value);
        if (expectedJson == Pipeline)
        {
            Assert.False(handled);
            Assert.NotNull(reader.GetValue(0));
        }
        else
        {
            Assert.True(handled, label);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), value), $"{label}: got {value?.ToJsonString() ?? "null"}");
        }
    }

    [Fact]
    public async Task A_type_npgsql_did_not_load_is_named_unknown_and_left_to_the_pipeline()
    {
        // Only with Server Compatibility Mode=NoTypeLoading; a real server's types are all loaded.
        _server.Respond("SELECT r", new Column("r", 2249, Binary(w => w.Int32(0))));
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT r", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal("UNKNOWN", _driver.GetColumnTypeName(reader, 0));
        Assert.False(_driver.TryReadValue(reader, 0, out _));
    }

    private static long Micros(DateTime utc) => (utc - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10;

    private static byte[] Numeric(short weight, short dscale, short sign, params short[] digits) => Binary(w =>
    {
        w.Int16((short)digits.Length).Int16(weight).Int16(sign).Int16(dscale);
        foreach (var d in digits)
        {
            w.Int16(d);
        }
    });

    private static byte[] NumericArray(params byte[]?[] values) => ArrayOf(1700, values);

    private static byte[] ArrayOf(int elementOid, params byte[]?[] values) => Binary(w =>
    {
        w.Int32(1).Int32(values.Any(v => v is null) ? 1 : 0).Int32(elementOid).Int32(values.Length).Int32(1);
        foreach (var v in values)
        {
            if (v is null)
            {
                w.Int32(-1);
            }
            else
            {
                w.Int32(v.Length).Raw(v);
            }
        }
    });

    private static byte[] IntArray(int[] dimensions, int?[] values) => Binary(w =>
    {
        w.Int32(dimensions.Length).Int32(values.Any(v => v is null) ? 1 : 0).Int32(23);
        foreach (var d in dimensions)
        {
            w.Int32(d).Int32(1);
        }

        foreach (var v in values)
        {
            if (v is null)
            {
                w.Int32(-1);
            }
            else
            {
                w.Int32(4).Int32(v.Value);
            }
        }
    });
}
