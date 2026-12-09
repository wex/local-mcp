using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Data;

public sealed class DataModuleTests
{
    [Fact]
    public async Task Modules_register_the_pipeline_and_the_sqlite_driver()
    {
        using var db = new TempSqliteDatabase();
        var services = new ServiceCollection()
            .AddSingleton<IProfileStore>(new InMemoryProfileStore(TestProfiles.Sqlite("local", db.Path)))
            .AddSingleton<ISecretStore>(new InMemorySecretStore())
            .AddSingleton<ISqlPreparer>(new FakeSqlPreparer())
            .AddServiceModules(typeof(QueryRunner).Assembly);

        // Running the modules twice must not register the driver twice.
        new SqliteModule().Register(services);

        await using var provider = services.BuildServiceProvider();
        Assert.IsType<QueryRunner>(provider.GetRequiredService<IQueryRunner>());
        Assert.IsType<SqliteDriver>(Assert.Single(provider.GetServices<IDatabaseDriver>(), d => d.Kind == DatabaseKind.Sqlite));

        var result = await provider.GetRequiredService<IQueryRunner>().QueryAsync(
            new StatementRequest("local", "SELECT 1 AS one", []),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, result.RowCount);
    }
}
