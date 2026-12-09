using System.Numerics;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace.Loading;

namespace LocalMcp.Core.Tests.Workspace.Loading;

/// <summary>The SPEC 9.2 type mapping for the engines that need a server (names as the drivers report them).</summary>
public sealed class SourceColumnsTests
{
    [Theory]
    [InlineData("NUMERIC", typeof(decimal), 12, 2, "DECIMAL(12,2)")]
    [InlineData("NUMERIC", typeof(decimal), 38, 10, "DECIMAL(38,10)")]
    [InlineData("NUMERIC", typeof(decimal), 50, 10, "VARCHAR")]
    [InlineData("NUMERIC", typeof(decimal), null, null, "VARCHAR")]
    [InlineData("NUMERIC[]", typeof(decimal[]), null, null, "JSON")]
    [InlineData("INT4[]", typeof(int[]), null, null, "JSON")]
    [InlineData("JSONB", typeof(string), null, null, "JSON")]
    [InlineData("JSON", typeof(string), null, null, "JSON")]
    [InlineData("HSTORE", typeof(object), null, null, "JSON")]
    [InlineData("TIMESTAMPTZ", typeof(DateTime), null, null, "TIMESTAMP WITH TIME ZONE")]
    [InlineData("TIMESTAMP", typeof(DateTime), null, null, "TIMESTAMP")]
    [InlineData("DATE", typeof(DateTime), null, null, "DATE")]
    [InlineData("TIME", typeof(TimeSpan), null, null, "TIME")]
    [InlineData("TIMETZ", typeof(DateTimeOffset), null, null, "TIME WITH TIME ZONE")]
    [InlineData("INTERVAL", typeof(TimeSpan), null, null, "INTERVAL")]
    [InlineData("INT2", typeof(short), null, null, "SMALLINT")]
    [InlineData("INT4", typeof(int), null, null, "INTEGER")]
    [InlineData("INT8", typeof(long), null, null, "BIGINT")]
    [InlineData("OID", typeof(uint), null, null, "UINTEGER")]
    [InlineData("FLOAT4", typeof(float), null, null, "FLOAT")]
    [InlineData("FLOAT8", typeof(double), null, null, "DOUBLE")]
    [InlineData("BOOL", typeof(bool), null, null, "BOOLEAN")]
    [InlineData("TEXT", typeof(string), null, null, "VARCHAR")]
    [InlineData("BPCHAR", typeof(string), null, null, "VARCHAR")]
    [InlineData("BYTEA", typeof(byte[]), null, null, "BLOB")]
    [InlineData("UUID", typeof(Guid), null, null, "UUID")]
    [InlineData("INET", typeof(object), null, null, "VARCHAR")]
    [InlineData("MONEY", typeof(decimal), null, null, "DECIMAL(22,4)")]
    [InlineData("SOMETHING_NEW", typeof(string), null, null, "VARCHAR")]
    public void PostgreSql(string name, Type clr, int? precision, int? scale, string expected) =>
        Assert.Equal(expected, SourceColumns.MapType(DatabaseKind.PostgreSql, name, clr, precision, scale));

    [Theory]
    [InlineData("DECIMAL", typeof(decimal), 10, 2, "DECIMAL(10,2)")]
    [InlineData("DECIMAL", typeof(decimal), 65, 30, "VARCHAR")]
    [InlineData("TINYINT", typeof(bool), null, null, "BOOLEAN")]
    [InlineData("TINYINT", typeof(sbyte), null, null, "TINYINT")]
    [InlineData("TINYINT UNSIGNED", typeof(byte), null, null, "UTINYINT")]
    [InlineData("SMALLINT UNSIGNED", typeof(ushort), null, null, "USMALLINT")]
    [InlineData("MEDIUMINT", typeof(int), null, null, "INTEGER")]
    [InlineData("INT UNSIGNED", typeof(uint), null, null, "UINTEGER")]
    [InlineData("BIGINT UNSIGNED", typeof(ulong), null, null, "UBIGINT")]
    [InlineData("BIGINT", typeof(long), null, null, "BIGINT")]
    [InlineData("FLOAT", typeof(float), null, null, "FLOAT")]
    [InlineData("DOUBLE", typeof(double), null, null, "DOUBLE")]
    [InlineData("DATETIME", typeof(DateTime), null, null, "TIMESTAMP")]
    [InlineData("TIMESTAMP", typeof(DateTime), null, null, "TIMESTAMP")]
    [InlineData("TIME", typeof(TimeSpan), null, null, "INTERVAL")]
    [InlineData("YEAR", typeof(int), null, null, "SMALLINT")]
    [InlineData("BIT", typeof(ulong), null, null, "UBIGINT")]
    [InlineData("JSON", typeof(string), null, null, "JSON")]
    [InlineData("VECTOR", typeof(float[]), null, null, "JSON")]
    [InlineData("ENUM", typeof(string), null, null, "VARCHAR")]
    [InlineData("LONGBLOB", typeof(byte[]), null, null, "BLOB")]
    [InlineData("CHAR", typeof(Guid), null, null, "VARCHAR")]
    public void MySql(string name, Type clr, int? precision, int? scale, string expected) =>
        Assert.Equal(expected, SourceColumns.MapType(DatabaseKind.MySql, name, clr, precision, scale));

    [Theory]
    [InlineData("DECIMAL(18,4)", typeof(double), "DECIMAL(18,4)")]
    [InlineData("NUMERIC(10)", typeof(long), "DECIMAL(10,0)")]
    [InlineData("NUMERIC", typeof(double), "DOUBLE")]
    [InlineData("INTEGER", typeof(long), "BIGINT")]
    [InlineData("VARCHAR(20)", typeof(string), "VARCHAR")]
    [InlineData("DATETIME", typeof(string), "TIMESTAMP")]
    [InlineData("TIMESTAMP WITH TIME ZONE", typeof(string), "TIMESTAMP WITH TIME ZONE")]
    [InlineData("DATE", typeof(string), "DATE")]
    [InlineData("BOOLEAN", typeof(long), "BOOLEAN")]
    [InlineData("REAL", typeof(double), "DOUBLE")]
    [InlineData("", typeof(long), "BIGINT")]
    [InlineData("", typeof(double), "DOUBLE")]
    [InlineData("", typeof(string), "VARCHAR")]
    [InlineData("", typeof(byte[]), "BLOB")]
    public void Sqlite(string name, Type clr, string expected) =>
        Assert.Equal(expected, SourceColumns.MapType(DatabaseKind.Sqlite, name, clr, null, null));

    [Theory]
    [InlineData(typeof(BigInteger), "HUGEINT")]
    [InlineData(typeof(UInt128), "UHUGEINT")]
    [InlineData(typeof(DateTimeOffset), "TIMESTAMP WITH TIME ZONE")]
    [InlineData(typeof(DateOnly), "DATE")]
    [InlineData(typeof(TimeOnly), "TIME")]
    public void Unknown_names_fall_back_to_the_clr_type(Type clr, string expected) =>
        Assert.Equal(expected, SourceColumns.MapType(DatabaseKind.PostgreSql, "X", clr, null, null));

    [Theory]
    [InlineData("P1Y2M3DT4H5M6.5S", "1 years 2 months 3 days 4 hours 5 minutes 6.5 seconds")]
    [InlineData("P-1Y-2M3DT-4H", "-1 years -2 months 3 days -4 hours")]
    [InlineData("PT0S", "0 seconds")]
    [InlineData("P3D", "3 days")]
    [InlineData("838:59:59", "838:59:59")]
    public void Iso_intervals_become_duckdb_text(string iso, string expected) =>
        Assert.Equal(expected, SourceColumns.IntervalText(iso));

    [Fact]
    public async Task Iso_interval_text_round_trips_through_the_workspace()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("iv", [new WorkspaceColumn("v", "INTERVAL")], false, TestContext.Current.CancellationToken);
        await using (writer)
        {
            foreach (var iso in new[] { "P1Y2M3DT4H5M6.5S", "P-1Y-2M3DT-4H", "PT0S", "838:59:59" })
            {
                writer.AppendRow([SourceColumns.IntervalText(iso)]);
            }

            await writer.CompleteAsync(TestContext.Current.CancellationToken);
        }

        var values = (await ws.QueryAsync("SELECT v FROM iv")).Rows.Select(r => r["v"]!.GetValue<string>()).ToList();
        Assert.Equal(["P1Y2M3DT4H5M6.5S", "P-1Y-2M3DT-4H", "PT0S", "PT838H59M59S"], values);
    }
}
