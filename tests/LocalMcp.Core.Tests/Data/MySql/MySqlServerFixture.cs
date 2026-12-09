using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MySqlConnector;

namespace LocalMcp.Core.Tests.Data.MySql;

/// <summary>
/// One MySQL or MariaDB container per test class. When Docker (with Linux containers) is
/// not available the fixture records <see cref="SkipReason"/> and every test skips, except
/// where Docker is required: on GitHub Actions' Linux runner, or with
/// <c>LOCALMCP_REQUIRE_DOCKER=1</c>, a failed start fails the tests instead.
/// </summary>
public abstract class MySqlServerFixture : IAsyncLifetime
{
    /// <summary>Root password of the container; tests check that it never reaches a message.</summary>
    public const string Password = "Lm-Root-Pw-7c1f";

    public const string Database = "test";

    private IContainer? _container;

    public abstract string Image { get; }

    public abstract bool IsMariaDb { get; }

    /// <summary>Set when the container could not be started and the tests must skip.</summary>
    public string? SkipReason { get; private set; }

    /// <summary>Connection string as a profile stores it: without the password.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>The same with the root password, for setting up and checking state.</summary>
    public string AdminConnectionString => new MySqlConnectionStringBuilder(ConnectionString) { Password = Password, AllowUserVariables = true }.ConnectionString;

    private static bool DockerRequired =>
        Environment.GetEnvironmentVariable("LOCALMCP_REQUIRE_DOCKER") == "1"
        || (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true");

    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var prefix = IsMariaDb ? "MARIADB" : "MYSQL";
            _container = new ContainerBuilder(Image)
                .WithPortBinding(3306, assignRandomHostPort: true)
                .WithEnvironment(prefix + "_ROOT_PASSWORD", Password)
                .WithEnvironment(prefix + "_DATABASE", Database)
                .Build();
            await _container.StartAsync(timeout.Token);

            ConnectionString = new MySqlConnectionStringBuilder
            {
                Server = _container.Hostname,
                Port = _container.GetMappedPublicPort(3306),
                UserID = "root",
                Database = Database,
                AllowPublicKeyRetrieval = true,
            }.ConnectionString;

            await WaitUntilReadyAsync(timeout.Token);
        }
        catch (Exception ex) when (!DockerRequired)
        {
            SkipReason = $"No Docker with Linux containers for {Image} ({ex.GetType().Name}: {ex.Message})";
            if (_container is not null)
            {
                await _container.DisposeAsync();
                _container = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>The image's init scripts run a server without networking first; wait for the real one.</summary>
    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        var unpooled = new MySqlConnectionStringBuilder(AdminConnectionString) { Pooling = false }.ConnectionString;
        while (true)
        {
            try
            {
                await using var connection = new MySqlConnection(unpooled);
                await connection.OpenAsync(cancellationToken);
                await using var command = new MySqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(cancellationToken);
                return;
            }
            catch (MySqlException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }
}

public sealed class MySql84Fixture : MySqlServerFixture
{
    public override string Image => "mysql:8.4";

    public override bool IsMariaDb => false;
}

public sealed class MariaDb106Fixture : MySqlServerFixture
{
    public override string Image => "mariadb:10.6";

    public override bool IsMariaDb => true;
}

public sealed class MariaDb114Fixture : MySqlServerFixture
{
    public override string Image => "mariadb:11.4";

    public override bool IsMariaDb => true;
}
