using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;

namespace LocalMcp.Core.Tests.Data;

public sealed class IntrospectionTests
{
    private const string Shop = """
        CREATE TABLE customers (
            id INTEGER PRIMARY KEY,
            email TEXT NOT NULL UNIQUE,
            name TEXT DEFAULT 'anon'
        );
        CREATE TABLE "order items" (
            order_id INTEGER NOT NULL,
            line INTEGER NOT NULL,
            customer_id INTEGER REFERENCES customers,
            sku TEXT,
            PRIMARY KEY (order_id, line),
            FOREIGN KEY (sku) REFERENCES products (code)
        );
        CREATE TABLE products (code TEXT PRIMARY KEY, price DECIMAL(10,2));
        CREATE INDEX ix_items_sku ON "order items" (sku, line);
        CREATE VIEW big_customers AS SELECT id, email FROM customers;
        CREATE TABLE counters (id INTEGER PRIMARY KEY AUTOINCREMENT);
        INSERT INTO counters DEFAULT VALUES;
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task List_tables_returns_tables_and_views_without_internal_tables()
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var tables = await fixture.Runner.ListTablesAsync("local", null, Ct);

        Assert.Equal(
            [
                new TableInfo(null, "big_customers", TableKind.View),
                new TableInfo(null, "counters", TableKind.Table),
                new TableInfo(null, "customers", TableKind.Table),
                new TableInfo(null, "order items", TableKind.Table),
                new TableInfo(null, "products", TableKind.Table),
            ],
            tables);
        Assert.Equal(tables, await fixture.Runner.ListTablesAsync("local", "main", Ct));
        Assert.Empty(await fixture.Runner.ListTablesAsync("local", "no_such_schema", Ct));
    }

    [Fact]
    public async Task Describe_reports_columns_keys_and_indexes()
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var items = await fixture.Runner.DescribeAsync("local", "\"order items\"", Ct);

        Assert.Null(items.Schema);
        Assert.Equal("order items", items.Name);
        Assert.Equal(TableKind.Table, items.Kind);
        Assert.Equal(
            [
                new ColumnDescription("order_id", "INTEGER", false, null),
                new ColumnDescription("line", "INTEGER", false, null),
                new ColumnDescription("customer_id", "INTEGER", true, null),
                new ColumnDescription("sku", "TEXT", true, null),
            ],
            items.Columns);
        Assert.Equal(["order_id", "line"], items.PrimaryKey);

        var byTable = items.ForeignKeys.ToDictionary(f => f.ReferencedTable);
        Assert.Equal(["customer_id"], byTable["customers"].Columns);
        Assert.Equal(["id"], byTable["customers"].ReferencedColumns);
        Assert.Equal(["sku"], byTable["products"].Columns);
        Assert.Equal(["code"], byTable["products"].ReferencedColumns);
        Assert.All(items.ForeignKeys, f => Assert.Null(f.ReferencedSchema));

        var index = Assert.Single(items.Indexes, i => i.Name == "ix_items_sku");
        Assert.Equal(["sku", "line"], index.Columns);
        Assert.False(index.Unique);
        Assert.Contains(items.Indexes, i => i.Unique && i.Columns.SequenceEqual(["order_id", "line"]));
    }

    [Fact]
    public async Task Describe_handles_rowid_primary_keys_defaults_and_unique_constraints()
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var customers = await fixture.Runner.DescribeAsync("local", "main.Customers", Ct);

        Assert.Equal("customers", customers.Name);
        Assert.Equal(new ColumnDescription("id", "INTEGER", false, null), customers.Columns[0]);
        Assert.Equal(new ColumnDescription("email", "TEXT", false, null), customers.Columns[1]);
        Assert.Equal(new ColumnDescription("name", "TEXT", true, "'anon'"), customers.Columns[2]);
        Assert.Equal(["id"], customers.PrimaryKey);
        Assert.Contains(customers.Indexes, i => i.Unique && i.Columns.SequenceEqual(["email"]));
    }

    [Fact]
    public async Task Describe_a_view()
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var view = await fixture.Runner.DescribeAsync("local", "[big_customers]", Ct);

        Assert.Equal(TableKind.View, view.Kind);
        Assert.Equal(["id", "email"], view.Columns.Select(c => c.Name));
        Assert.Empty(view.PrimaryKey);
        Assert.Empty(view.Indexes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other.customers")]
    [InlineData("\"unterminated")]
    [InlineData("a.b.c")]
    [InlineData(" ")]
    public async Task Describe_missing_table_is_usage(string table)
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runner.DescribeAsync("local", table, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData("t", null, "t")]
    [InlineData("main.t", "main", "t")]
    [InlineData("\"a \"\"b\"\"\".\"c.d\"", "a \"b\"", "c.d")]
    [InlineData("`x``y`", null, "x`y")]
    [InlineData(" [my table] ", null, "my table")]
    public void Sqlite_names_parse(string text, string? schema, string name)
    {
        Assert.True(SqliteName.TryParse(text, out var s, out var n));
        Assert.Equal(schema, s);
        Assert.Equal(name, n);
    }

    [Fact]
    public async Task Schema_returns_every_table_when_it_fits()
    {
        using var db = new TempSqliteDatabase(Shop);
        using var fixture = new RunnerFixture(db);

        var schema = await fixture.Runner.SchemaAsync("local", null, null, Ct);

        Assert.False(schema.Truncated);
        Assert.Empty(schema.OmittedTables);
        Assert.Equal(["big_customers", "counters", "customers", "order items", "products"], schema.Tables.Select(t => t.Name));
        Assert.Equal(["order_id", "line"], schema.Tables.Single(t => t.Name == "order items").PrimaryKey);
    }

    [Fact]
    public async Task Schema_leaves_out_whole_tables_beyond_max_bytes()
    {
        var setup = string.Concat(Enumerable.Range(1, 30).Select(i =>
            $"CREATE TABLE table_{i:00} (id INTEGER PRIMARY KEY, name TEXT NOT NULL, created DATETIME DEFAULT CURRENT_TIMESTAMP);"));
        using var db = new TempSqliteDatabase(setup);
        using var fixture = new RunnerFixture(db);

        const long maxBytes = 2000;
        var schema = await fixture.Runner.SchemaAsync("local", null, new RequestedLimits(MaxBytes: maxBytes), Ct);

        Assert.True(schema.Truncated);
        Assert.NotEmpty(schema.Tables);
        Assert.Equal(30, schema.Tables.Count + schema.OmittedTables.Count);

        // A prefix is kept and the rest is named, in order.
        var expected = Enumerable.Range(1, 30).Select(i => $"table_{i:00}").ToList();
        Assert.Equal(expected, schema.Tables.Select(t => t.Name).Concat(schema.OmittedTables));

        // Kept tables are complete.
        Assert.All(schema.Tables, t => Assert.Equal(3, t.Columns.Count));

        var bytes = JsonSerializer.SerializeToUtf8Bytes(schema, ResultJson.Options);
        Assert.True(bytes.Length <= maxBytes, $"Serialized size {bytes.Length} exceeds {maxBytes}.");
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(schema.OmittedTables.Count, document.RootElement.GetProperty("omitted_tables").GetArrayLength());
    }

    [Fact]
    public void Fit_schema_keeps_nothing_when_even_one_table_is_too_big()
    {
        var table = new TableDescription(null, "t", TableKind.Table, [new ColumnDescription(new string('x', 500), "TEXT", true, null)], [], [], []);

        var result = QueryRunner.FitSchema([table, table with { Name = "u" }], 300);

        Assert.Empty(result.Tables);
        Assert.True(result.Truncated);
        Assert.Equal(["t", "u"], result.OmittedTables);
    }

    [Fact]
    public void Fit_schema_names_tables_of_other_schemas_with_their_schema()
    {
        var table = new TableDescription("aux", "t", TableKind.Table, [new ColumnDescription(new string('x', 500), "TEXT", true, null)], [], [], []);

        var result = QueryRunner.FitSchema([table], 100);

        Assert.Equal(["aux.t"], result.OmittedTables);
    }
}
