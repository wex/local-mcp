using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalMcp.Core.Tests.Data;

/// <summary>Every row of the SPEC 6 type mapping, through the pipeline against a SQLite file.</summary>
public sealed class TypeMappingTests
{
    private static async Task<JsonObject> SingleRowAsync(string setup, string sql)
    {
        using var db = new TempSqliteDatabase(setup);
        using var fixture = new RunnerFixture(db);
        var result = await fixture.QueryAsync(sql);
        Assert.Single(result.Rows);
        return result.Rows[0];
    }

    private static string Json(JsonNode? node) => node?.ToJsonString(DataTestJson.Relaxed) ?? "null";

    [Fact]
    public async Task Null_maps_to_json_null()
    {
        var row = await SingleRowAsync("CREATE TABLE t (a TEXT, b INTEGER); INSERT INTO t VALUES (NULL, NULL);", "SELECT a, b FROM t");
        Assert.True(row.ContainsKey("a"));
        Assert.Null(row["a"]);
        Assert.Null(row["b"]);
    }

    [Fact]
    public async Task Integers_within_2_pow_53_are_numbers()
    {
        var row = await SingleRowAsync(
            "CREATE TABLE t (a INTEGER, b INTEGER, c INTEGER, d INTEGER); INSERT INTO t VALUES (0, 42, 9007199254740991, -9007199254740991);",
            "SELECT a, b, c, d FROM t");
        Assert.Equal("0", Json(row["a"]));
        Assert.Equal("42", Json(row["b"]));
        Assert.Equal("9007199254740991", Json(row["c"]));
        Assert.Equal("-9007199254740991", Json(row["d"]));
        Assert.Equal(JsonValueKind.Number, row["c"]!.GetValueKind());
    }

    [Fact]
    public async Task Larger_integers_are_strings_without_precision_loss()
    {
        var row = await SingleRowAsync(
            "CREATE TABLE t (a INTEGER, b INTEGER, c INTEGER); INSERT INTO t VALUES (9007199254740992, 9223372036854775807, -9223372036854775808);",
            "SELECT a, b, c FROM t");
        Assert.Equal("\"9007199254740992\"", Json(row["a"]));
        Assert.Equal("\"9223372036854775807\"", Json(row["b"]));
        Assert.Equal("\"-9223372036854775808\"", Json(row["c"]));
    }

    [Fact]
    public async Task Decimal_and_numeric_columns_are_strings()
    {
        var row = await SingleRowAsync(
            "CREATE TABLE t (price DECIMAL(10,2), amount NUMERIC, big NUMERIC); INSERT INTO t VALUES (12.5, 7, 123456789012345678);",
            "SELECT price, amount, big FROM t");
        Assert.Equal("\"12.5\"", Json(row["price"]));
        Assert.Equal("\"7\"", Json(row["amount"]));
        Assert.Equal("\"123456789012345678\"", Json(row["big"]));
    }

    [Fact]
    public async Task Timestamps_are_rfc3339_strings()
    {
        var row = await SingleRowAsync(
            """
            CREATE TABLE t (plain DATETIME, frac TIMESTAMP, utc DATETIME, offs DATETIME, other DATETIME);
            INSERT INTO t VALUES ('2024-01-02 03:04:05', '2024-01-02 03:04:05.125', '2024-01-02T03:04:05Z', '2024-01-02 03:04:05+02:00', 'not a date');
            """,
            "SELECT plain, frac, utc, offs, other FROM t");
        Assert.Equal("\"2024-01-02T03:04:05\"", Json(row["plain"]));
        Assert.Equal("\"2024-01-02T03:04:05.125\"", Json(row["frac"]));
        Assert.Equal("\"2024-01-02T03:04:05Z\"", Json(row["utc"]));
        Assert.Equal("\"2024-01-02T03:04:05+02:00\"", Json(row["offs"]));
        Assert.Equal("\"not a date\"", Json(row["other"]));
    }

    [Fact]
    public async Task Blobs_are_base64()
    {
        var row = await SingleRowAsync("CREATE TABLE t (b BLOB); INSERT INTO t VALUES (x'DEADBEEF');", "SELECT b, x'00FF' AS e FROM t");
        Assert.Equal("\"3q2+7w==\"", Json(row["b"]));
        Assert.Equal("\"AP8=\"", Json(row["e"]));
    }

    [Fact]
    public async Task Guids_are_strings()
    {
        var guid = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var hex = Convert.ToHexString(guid.ToByteArray());
        var row = await SingleRowAsync(
            $"CREATE TABLE t (id UUID, txt UUID); INSERT INTO t VALUES (x'{hex}', '{guid}');",
            "SELECT id, txt FROM t");
        Assert.Equal($"\"{guid}\"", Json(row["id"]));
        Assert.Equal($"\"{guid}\"", Json(row["txt"]));
    }

    [Fact]
    public async Task Booleans_are_json_booleans()
    {
        var row = await SingleRowAsync("CREATE TABLE t (yes BOOLEAN, no BOOL); INSERT INTO t VALUES (1, 0);", "SELECT yes, no FROM t");
        Assert.Equal("true", Json(row["yes"]));
        Assert.Equal("false", Json(row["no"]));
    }

    [Fact]
    public async Task Floating_point_is_a_number_and_infinities_are_strings()
    {
        var row = await SingleRowAsync(
            "CREATE TABLE t (x REAL, y REAL, z REAL); INSERT INTO t VALUES (1.5, 9e999, -9e999);",
            "SELECT x, y, z, 0.1 AS w FROM t");
        Assert.Equal("1.5", Json(row["x"]));
        Assert.Equal("\"Infinity\"", Json(row["y"]));
        Assert.Equal("\"-Infinity\"", Json(row["z"]));
        Assert.Equal("0.1", Json(row["w"]));
    }

    [Fact]
    public async Task Text_stays_text_and_column_types_are_reported_upper_case()
    {
        using var db = new TempSqliteDatabase("CREATE TABLE t (name varchar(20), n integer); INSERT INTO t VALUES ('Äänekoski', 1);");
        using var fixture = new RunnerFixture(db);
        var result = await fixture.QueryAsync("SELECT name, n, 1.5 AS r FROM t");
        Assert.Equal("Äänekoski", result.Rows[0]["name"]!.GetValue<string>());
        Assert.Equal(["VARCHAR", "INTEGER", "REAL"], result.Columns.Select(c => c.Type));
    }

    [Fact]
    public async Task Parameters_of_every_allowed_type_round_trip()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);
        var result = await fixture.QueryAsync("SELECT ? AS a, ? AS b, ? AS c, ? AS d, ? AS e", null, "x", 5L, 2.5, true);
        var row = result.Rows[0];
        Assert.Null(row["a"]);
        Assert.Equal("\"x\"", Json(row["b"]));
        Assert.Equal("5", Json(row["c"]));
        Assert.Equal("2.5", Json(row["d"]));
        Assert.Equal("1", Json(row["e"]));
    }
}
