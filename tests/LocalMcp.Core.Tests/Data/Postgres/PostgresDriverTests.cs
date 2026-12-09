using System.Data;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary>Driver behaviour that needs no PostgreSQL server.</summary>
public sealed class PostgresDriverTests
{
    private readonly PostgresDriver _driver = new();

    [Fact]
    public void Kind_and_dialect_are_postgresql()
    {
        Assert.Equal(DatabaseKind.PostgreSql, _driver.Kind);
        Assert.Equal(SqlDialect.PostgreSql, _driver.Dialect);
    }

    [Fact]
    public void Module_registers_the_driver_once()
    {
        var services = new ServiceCollection().AddServiceModules(typeof(PostgresDriver).Assembly);
        new PostgresModule().Register(services);
        using var provider = services.BuildServiceProvider();
        var drivers = provider.GetServices<IDatabaseDriver>().Where(d => d.Kind == DatabaseKind.PostgreSql).ToList();
        Assert.Single(drivers);
        Assert.IsType<PostgresDriver>(drivers[0]);
    }

    [Fact]
    public void Parameters_are_positional_and_typed_for_postgresql()
    {
        using var command = new NpgsqlCommand("SELECT $1, $2, $3, $4, $5, $6");
        _driver.BindParameters(command, ["text", 42L, 1.5, 12.34m, true, null]);

        var parameters = command.Parameters.Cast<NpgsqlParameter>().ToList();
        Assert.Equal(6, parameters.Count);
        Assert.All(parameters, p => Assert.Equal(string.Empty, p.ParameterName));

        Assert.Equal(NpgsqlDbType.Unknown, parameters[0].NpgsqlDbType);
        Assert.Equal("text", parameters[0].Value);
        Assert.Equal(NpgsqlDbType.Bigint, parameters[1].NpgsqlDbType);
        Assert.Equal(42L, parameters[1].Value);
        Assert.Equal(NpgsqlDbType.Double, parameters[2].NpgsqlDbType);
        Assert.Equal(NpgsqlDbType.Numeric, parameters[3].NpgsqlDbType);
        Assert.Equal(12.34m, parameters[3].Value);
        Assert.Equal(NpgsqlDbType.Boolean, parameters[4].NpgsqlDbType);
        Assert.Equal(DBNull.Value, parameters[5].Value);
    }

    [Fact]
    public void Binding_appends_in_order()
    {
        using var command = new NpgsqlCommand();
        _driver.BindParameters(command, []);
        Assert.Empty(command.Parameters);
        _driver.BindParameters(command, ["a", "b"]);
        Assert.Equal(["a", "b"], command.Parameters.Cast<NpgsqlParameter>().Select(p => (string)p.Value!));
    }

    [Fact]
    public async Task Begin_transaction_rejects_a_foreign_connection()
    {
        using var foreign = new ForeignConnection();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _driver.BeginTransactionAsync(foreign, AccessMode.ReadOnly, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Foreign_readers_use_the_fallbacks()
    {
        using var table = new DataTable();
        table.Columns.Add("x", typeof(string));
        table.Rows.Add("v");
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        Assert.False(_driver.TryReadValue(reader, 0, out var value));
        Assert.Null(value);
        Assert.Equal("STRING", _driver.GetColumnTypeName(reader, 0));
    }

    /// <summary>A connection of another provider; never opened.</summary>
    private sealed class ForeignConnection : System.Data.Common.DbConnection
    {
#pragma warning disable CS8765 // Nullability of the setter matches the base contract loosely.
        public override string ConnectionString { get; set; } = string.Empty;
#pragma warning restore CS8765

        public override string Database => string.Empty;

        public override string DataSource => string.Empty;

        public override string ServerVersion => string.Empty;

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close()
        {
        }

        public override void Open()
        {
        }

        protected override System.Data.Common.DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override System.Data.Common.DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
