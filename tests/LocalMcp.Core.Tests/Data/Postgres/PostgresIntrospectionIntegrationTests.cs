using LocalMcp.Core.Contracts;
using Npgsql;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary><c>db_tables</c> and <c>db_describe</c> against a real catalog.</summary>
[Collection(PostgresServerGroup.Name)]
public sealed class PostgresIntrospectionIntegrationTests(PostgresServerFixture server)
{
    private async Task<IReadOnlyList<TableInfo>> ListAsync(string? schema)
    {
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        return await server.Driver.ListTablesAsync(connection, schema, TestContext.Current.CancellationToken);
    }

    private async Task<TableDescription?> DescribeAsync(string table, Profile? profile = null)
    {
        var connection = (NpgsqlConnection)await server.Driver.OpenAsync(
            profile ?? server.Profile, server.Secret, AccessMode.ReadOnly, TestContext.Current.CancellationToken);
        await using (connection)
        {
            return await server.Driver.DescribeTableAsync(connection, table, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Lists_tables_and_views_of_every_user_schema()
    {
        server.SkipIfUnavailable();
        var tables = await ListAsync(null);

        Assert.Contains(new TableInfo("lm", "items", TableKind.Table), tables);
        Assert.Contains(new TableInfo("lm", "events", TableKind.Table), tables);
        Assert.Contains(new TableInfo("lm", "big_orders", TableKind.View), tables);
        Assert.Contains(new TableInfo("lm", "order_totals", TableKind.View), tables);
        Assert.Contains(new TableInfo("Mixed Case", "Order Lines", TableKind.Table), tables);
        Assert.Contains(new TableInfo("public", "lm_search_path_probe", TableKind.Table), tables);

        // Partitions are represented by their parent; system schemas are left out.
        Assert.DoesNotContain(tables, t => t.Name == "events_2024");
        Assert.DoesNotContain(tables, t => t.Schema is "pg_catalog" or "information_schema");

        // Sequences and indexes are not tables.
        Assert.DoesNotContain(tables, t => t.Name is "counter" or "orders_pkey");

        Assert.Equal(tables.OrderBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal), tables);
    }

    [Theory]
    [InlineData("lm", "lm")]
    [InlineData("LM", "lm")]
    [InlineData("\"Mixed Case\"", "Mixed Case")]
    [InlineData("Mixed Case", "Mixed Case")]
    public async Task Lists_one_schema(string schema, string expected)
    {
        server.SkipIfUnavailable();
        var tables = await ListAsync(schema);
        Assert.NotEmpty(tables);
        Assert.All(tables, t => Assert.Equal(expected, t.Schema));
    }

    [Fact]
    public async Task A_system_schema_can_be_listed_explicitly_and_a_missing_one_is_empty()
    {
        server.SkipIfUnavailable();
        Assert.Contains(new TableInfo("pg_catalog", "pg_class", TableKind.Table), await ListAsync("pg_catalog"));
        Assert.Empty(await ListAsync("no_such_schema"));
    }

    [Fact]
    public async Task Describes_columns_keys_and_indexes()
    {
        server.SkipIfUnavailable();
        var orders = await DescribeAsync("lm.orders");
        Assert.NotNull(orders);
        Assert.Equal("lm", orders.Schema);
        Assert.Equal("orders", orders.Name);
        Assert.Equal(TableKind.Table, orders.Kind);

        Assert.Equal(["id", "line", "customer_id", "total", "note", "total_with_tax"], orders.Columns.Select(c => c.Name));
        Assert.Equal(new ColumnDescription("id", "integer", false, null), orders.Columns[0]);
        Assert.Equal(new ColumnDescription("line", "smallint", false, null), orders.Columns[1]);
        Assert.Equal(new ColumnDescription("customer_id", "integer", false, null), orders.Columns[2]);
        Assert.Equal(new ColumnDescription("total", "numeric(12,2)", true, null), orders.Columns[3]);
        Assert.Equal(new ColumnDescription("note", "text", true, "'none'::text"), orders.Columns[4]);
        Assert.StartsWith("GENERATED ALWAYS AS (", orders.Columns[5].Default, StringComparison.Ordinal);
        Assert.Contains("1.24", orders.Columns[5].Default, StringComparison.Ordinal);

        Assert.Equal(["id", "line"], orders.PrimaryKey);

        var fk = Assert.Single(orders.ForeignKeys);
        Assert.Equal("orders_customer_fk", fk.Name);
        Assert.Equal(["customer_id"], fk.Columns);
        Assert.Equal("lm", fk.ReferencedSchema);
        Assert.Equal("customers", fk.ReferencedTable);
        Assert.Equal(["id"], fk.ReferencedColumns);

        Assert.Equal(["orders_customer_idx", "orders_lower_note_idx", "orders_pkey"], orders.Indexes.Select(i => i.Name));
        Assert.Equal(["customer_id", "total"], orders.Indexes[0].Columns);
        Assert.False(orders.Indexes[0].Unique);
        Assert.Equal(["lower(note)"], orders.Indexes[1].Columns);
        Assert.Equal(["id", "line"], orders.Indexes[2].Columns);
        Assert.True(orders.Indexes[2].Unique);
    }

    [Fact]
    public async Task Describes_identity_defaults_unique_constraints_and_composite_foreign_keys()
    {
        server.SkipIfUnavailable();
        var items = await DescribeAsync("lm.items");
        Assert.NotNull(items);
        Assert.Equal("GENERATED ALWAYS AS IDENTITY", items.Columns[0].Default);
        Assert.Equal("bigint", items.Columns[0].Type);
        Assert.Equal("now()", items.Columns.Single(c => c.Name == "created_at").Default);
        Assert.Equal("timestamp with time zone", items.Columns.Single(c => c.Name == "created_at").Type);

        var customers = await DescribeAsync("lm.customers");
        Assert.NotNull(customers);
        Assert.Contains(customers.Indexes, i => i.Unique && i.Columns.SequenceEqual(["email"]));
        Assert.Equal("character varying(100)", customers.Columns.Single(c => c.Name == "name").Type);

        var pointer = await DescribeAsync("lm_other.pointer");
        Assert.NotNull(pointer);
        var fk = Assert.Single(pointer.ForeignKeys);
        Assert.Equal(["x", "y"], fk.Columns);
        Assert.Equal("lm_other", fk.ReferencedSchema);
        Assert.Equal("target", fk.ReferencedTable);
        Assert.Equal(["a", "b"], fk.ReferencedColumns);
        Assert.Empty(pointer.PrimaryKey);
    }

    [Fact]
    public async Task Describes_views_and_partitioned_tables()
    {
        server.SkipIfUnavailable();
        var view = await DescribeAsync("lm.big_orders");
        Assert.NotNull(view);
        Assert.Equal(TableKind.View, view.Kind);
        Assert.Equal(["id", "total"], view.Columns.Select(c => c.Name));
        Assert.Empty(view.PrimaryKey);
        Assert.Empty(view.Indexes);

        var matview = await DescribeAsync("lm.order_totals");
        Assert.Equal(TableKind.View, matview?.Kind);

        var events = await DescribeAsync("lm.events");
        Assert.Equal(TableKind.Table, events?.Kind);
    }

    [Theory]
    [InlineData("\"Mixed Case\".\"Order Lines\"", "Mixed Case", "Order Lines")]
    [InlineData("lm.\"CamelTable\"", "lm", "CamelTable")]
    [InlineData("lm.CamelTable", "lm", "CamelTable")]
    [InlineData("LM.ITEMS", "lm", "items")]
    [InlineData(" lm . items ", "lm", "items")]
    public async Task Resolves_quoted_and_unquoted_names(string input, string schema, string name)
    {
        server.SkipIfUnavailable();
        var table = await DescribeAsync(input);
        Assert.NotNull(table);
        Assert.Equal(schema, table.Schema);
        Assert.Equal(name, table.Name);
    }

    [Fact]
    public async Task Unqualified_names_follow_the_search_path()
    {
        server.SkipIfUnavailable();
        var byDefault = await DescribeAsync("lm_search_path_probe");
        Assert.Equal("public", byDefault?.Schema);

        var profile = server.Profile with
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(server.Profile.ConnectionString) { SearchPath = "lm, public" }.ConnectionString,
        };
        var viaSearchPath = await DescribeAsync("lm_search_path_probe", profile);
        Assert.Equal("lm", viaSearchPath?.Schema);
        Assert.Equal("in_lm", viaSearchPath?.Columns[0].Name);
    }

    [Theory]
    [InlineData("lm.no_such_table")]
    [InlineData("no_such_schema.items")]
    [InlineData("items")]
    [InlineData("lm.counter")]
    [InlineData("lm.orders_pkey")]
    [InlineData("postgres.lm.items")]
    [InlineData("lm.")]
    [InlineData("\"unterminated")]
    [InlineData("")]
    public async Task Missing_or_invalid_names_return_null(string input)
    {
        server.SkipIfUnavailable();
        Assert.Null(await DescribeAsync(input));
    }
}
