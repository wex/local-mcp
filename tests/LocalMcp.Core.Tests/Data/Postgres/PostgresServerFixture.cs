using System.Data.Common;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.Postgres;
using Npgsql;
using Testcontainers.PostgreSql;

namespace LocalMcp.Core.Tests.Data.Postgres;

[CollectionDefinition(Name)]
public sealed class PostgresServerGroup : ICollectionFixture<PostgresServerFixture>
{
    public const string Name = "PostgreSQL server";
}

/// <summary>
/// A PostgreSQL server for the integration tests: a Testcontainers container, or the
/// server named by <see cref="ConnectionStringVariable"/>. Without Docker (or with a Docker
/// engine that runs Windows containers) every test that needs the server is skipped.
/// </summary>
/// <remarks>
/// The tests connect as a superuser on purpose: read-only mode has to hold even for the
/// most privileged account, and some side effects (COPY TO PROGRAM, dblink) need one.
/// </remarks>
public sealed class PostgresServerFixture : IAsyncLifetime
{
    /// <summary>Superuser connection string (with password) of an existing server to use instead of a container.</summary>
    public const string ConnectionStringVariable = "LOCALMCP_TEST_POSTGRES";

    /// <summary>When "1", a missing Docker engine fails the tests instead of skipping them. Implied on Linux in GitHub Actions.</summary>
    public const string RequireDockerVariable = "LOCALMCP_REQUIRE_DOCKER";

    public const string Image = "postgres:17-alpine";

    private PostgreSqlContainer? _container;

    public string? SkipReason { get; private set; }

    /// <summary>Superuser connection string, with password. For setup and checks outside the driver.</summary>
    public string AdminConnectionString { get; private set; } = string.Empty;

    /// <summary>The profile the driver connects with: the same account, connection string without the password.</summary>
    public Profile Profile { get; private set; } = null!;

    public string? Secret { get; private set; }

    public string DatabaseName { get; private set; } = string.Empty;

    public string UserName { get; private set; } = string.Empty;

    internal PostgresDriver Driver { get; } = new();

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (!string.IsNullOrWhiteSpace(external))
        {
            AdminConnectionString = external;
        }
        else
        {
            SkipReason = await GetDockerProblemAsync().ConfigureAwait(false);
            if (SkipReason is not null)
            {
                if (DockerRequired())
                {
                    throw new InvalidOperationException("Docker is required for the PostgreSQL integration tests: " + SkipReason);
                }

                return;
            }

            _container = new PostgreSqlBuilder(Image).Build();
            await _container.StartAsync().ConfigureAwait(false);
            AdminConnectionString = _container.GetConnectionString();
        }

        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString);
        Secret = builder.Password;
        DatabaseName = builder.Database ?? string.Empty;
        UserName = builder.Username ?? string.Empty;
        builder.Password = null;
        Profile = new Profile
        {
            Name = "pg-it",
            Kind = DatabaseKind.PostgreSql,
            ConnectionString = builder.ConnectionString,
            WriteMode = WriteMode.Allow,
        };

        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        // Npgsql's SQL rewriting is off (Directory.Build.props), so one command carries one
        // statement: the seed goes as a batch. Its statements end with ';' at the end of a line
        // and its one $$ body has no ';' inside.
        await using var batch = new NpgsqlBatch(connection);
        foreach (var statement in SeedSql.ReplaceLineEndings("\n").Split(";\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var text = statement.Trim().TrimEnd(';');
            if (text.Split('\n').Any(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith("--", StringComparison.Ordinal)))
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(text));
            }
        }

        await batch.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void SkipIfUnavailable() => Assert.SkipWhen(SkipReason is not null, SkipReason ?? string.Empty);

    /// <summary>Opens a connection through the driver, as the pipeline does.</summary>
    internal async Task<NpgsqlConnection> OpenAsync(AccessMode mode) =>
        (NpgsqlConnection)await Driver.OpenAsync(Profile, Secret, mode, TestContext.Current.CancellationToken).ConfigureAwait(false);

    /// <summary>A connection outside the driver, for setup and for checking effects.</summary>
    internal async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        return connection;
    }

    internal async Task<T> AdminScalarAsync<T>(string sql)
    {
        await using var connection = await OpenAdminAsync().ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken).ConfigureAwait(false))!;
    }

    internal async Task AdminExecuteAsync(string sql)
    {
        await using var connection = await OpenAdminAsync().ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one statement the way <c>db_query</c> does: read-only connection, read-only
    /// transaction, always rolled back. Returns the rows read, each cell as the pipeline
    /// would see it.
    /// </summary>
    internal async Task<IReadOnlyList<IReadOnlyList<Cell>>> QueryAsync(string sql, params object?[] parameters)
    {
        await using var connection = await OpenAsync(AccessMode.ReadOnly).ConfigureAwait(false);
        return await QueryOnAsync(connection, sql, parameters).ConfigureAwait(false);
    }

    /// <summary><see cref="QueryAsync"/> on a connection the caller keeps open.</summary>
    internal async Task<IReadOnlyList<IReadOnlyList<Cell>>> QueryOnAsync(NpgsqlConnection connection, string sql, params object?[] parameters)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var transaction = await Driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = (NpgsqlTransaction)transaction;
            Driver.BindParameters(command, parameters);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var rows = new List<IReadOnlyList<Cell>>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new List<Cell>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row.Add(ReadCell(reader, i));
                }

                rows.Add(row);
            }

            return rows;
        }
        finally
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one statement through the read-only path and discards any result.</summary>
    internal async Task RunReadOnlyAsync(string sql, params object?[] parameters) =>
        await QueryAsync(sql, parameters).ConfigureAwait(false);

    /// <summary>Runs one statement the way <c>db_exec</c> does: read-write connection and transaction, committed.</summary>
    internal async Task<int> ExecAsync(string sql, params object?[] parameters)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync(AccessMode.ReadWrite).ConfigureAwait(false);
        await using var transaction = await Driver.BeginTransactionAsync(connection, AccessMode.ReadWrite, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = (NpgsqlTransaction)transaction;
        Driver.BindParameters(command, parameters);
        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return affected;
    }

    private Cell ReadCell(DbDataReader reader, int ordinal)
    {
        var type = Driver.GetColumnTypeName(reader, ordinal);
        if (reader.IsDBNull(ordinal))
        {
            return new Cell(type, Handled: false, Json: null, Clr: null);
        }

        return Driver.TryReadValue(reader, ordinal, out var json)
            ? new Cell(type, Handled: true, json, Clr: null)
            : new Cell(type, Handled: false, Json: null, reader.GetValue(ordinal));
    }

    private static bool DockerRequired() =>
        Environment.GetEnvironmentVariable(RequireDockerVariable) == "1"
        || (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true");

    private static async Task<string?> GetDockerProblemAsync()
    {
        try
        {
            var endpoint = DotNet.Testcontainers.Configurations.TestcontainersSettings.OS.DockerEndpointAuthConfig;
            if (endpoint is null)
            {
                return "Docker is not available, so the PostgreSQL integration tests are skipped.";
            }

            using var client = endpoint.GetDockerClientBuilder(Guid.NewGuid()).Build();
            var info = await client.System.GetSystemInfoAsync().ConfigureAwait(false);
            return string.Equals(info.OSType, "linux", StringComparison.OrdinalIgnoreCase)
                ? null
                : $"The Docker engine runs {info.OSType} containers; the PostgreSQL integration tests need Linux containers.";
        }
#pragma warning disable CA1031 // Any failure to reach Docker means the tests cannot run here.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return "Docker is not available (" + e.GetType().Name + ": " + e.Message + "), so the PostgreSQL integration tests are skipped.";
        }
    }

    /// <summary>
    /// Objects the tests use. Everything lives in schemas created here, dropped first so the
    /// seed also works against a reused external server.
    /// </summary>
    private const string SeedSql = """
        CREATE EXTENSION IF NOT EXISTS hstore;
        CREATE EXTENSION IF NOT EXISTS dblink;

        DROP SCHEMA IF EXISTS lm CASCADE;
        DROP SCHEMA IF EXISTS "Mixed Case" CASCADE;
        DROP SCHEMA IF EXISTS lm_other CASCADE;
        DROP TABLE IF EXISTS public.lm_search_path_probe;
        CREATE SCHEMA lm;
        CREATE SCHEMA lm_other;
        CREATE SCHEMA "Mixed Case";

        -- Writes and the side-effect study.
        CREATE TABLE lm.items (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            name text NOT NULL,
            price numeric(10,2) NOT NULL DEFAULT 0,
            created_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO lm.items (name, price, created_at) VALUES ('seed', 9.50, '2020-01-01T00:00:00Z');
        CREATE TABLE lm.side_effects (id serial PRIMARY KEY, note text NOT NULL);
        CREATE SEQUENCE lm.counter;
        CREATE DOMAIN lm.doc AS jsonb;
        CREATE FUNCTION lm.definer_insert(p_note text) RETURNS void
            LANGUAGE sql SECURITY DEFINER
            AS $$ INSERT INTO lm.side_effects (note) VALUES (p_note) $$;

        -- Introspection.
        CREATE TABLE lm.customers (
            id integer PRIMARY KEY,
            email text NOT NULL UNIQUE,
            name varchar(100),
            score numeric(5,2) DEFAULT 0.5);
        CREATE TABLE lm.orders (
            id integer,
            line smallint,
            customer_id integer NOT NULL,
            total numeric(12,2),
            note text DEFAULT 'none',
            total_with_tax numeric GENERATED ALWAYS AS (total * 1.24) STORED,
            PRIMARY KEY (id, line),
            CONSTRAINT orders_customer_fk FOREIGN KEY (customer_id) REFERENCES lm.customers (id));
        CREATE INDEX orders_customer_idx ON lm.orders (customer_id, total DESC);
        CREATE INDEX orders_lower_note_idx ON lm.orders (lower(note));
        CREATE VIEW lm.big_orders AS SELECT id, total FROM lm.orders WHERE total > 100;
        CREATE MATERIALIZED VIEW lm.order_totals AS SELECT customer_id, sum(total) AS total FROM lm.orders GROUP BY customer_id;
        CREATE TABLE lm."CamelTable" (id integer);
        CREATE TABLE lm.events (id integer, at date) PARTITION BY RANGE (at);
        CREATE TABLE lm.events_2024 PARTITION OF lm.events FOR VALUES FROM ('2024-01-01') TO ('2025-01-01');
        CREATE TABLE "Mixed Case"."Order Lines" (
            "Line Id" integer PRIMARY KEY,
            "Order Id" integer NOT NULL);
        CREATE TABLE lm_other.target (a integer, b integer, PRIMARY KEY (a, b));
        CREATE TABLE lm_other.pointer (
            x integer, y integer,
            FOREIGN KEY (x, y) REFERENCES lm_other.target (a, b));
        CREATE TABLE public.lm_search_path_probe (in_public boolean DEFAULT true);
        CREATE TABLE lm.lm_search_path_probe (in_lm boolean DEFAULT true);
        """;
}

/// <summary>One value as the pipeline sees it: the column type, and the driver's JSON or else the CLR value.</summary>
internal sealed record Cell(string Type, bool Handled, JsonNode? Json, object? Clr);
