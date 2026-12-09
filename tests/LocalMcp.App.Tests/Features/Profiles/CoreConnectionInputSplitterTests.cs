using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Profiles;

public sealed class CoreConnectionInputSplitterTests
{
    private readonly CoreConnectionInputSplitter _splitter = new();

    [Fact]
    public void Url_with_password_is_split()
    {
        var split = _splitter.TrySplit(DatabaseKind.PostgreSql, "postgres://reader:s3cret@db.example.com:5432/shop");
        Assert.NotNull(split);
        Assert.Equal("s3cret", split.Password);
        Assert.DoesNotContain("s3cret", split.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("db.example.com", split.ConnectionString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("postgres://[broken")]
    public void Unusable_input_is_left_alone(string input) =>
        Assert.Null(_splitter.TrySplit(DatabaseKind.PostgreSql, input));

    [Fact]
    public void The_app_registers_the_core_splitter()
    {
        var paths = global::LocalMcp.Core.Runtime.AppPaths.ForTemp();
        using var host = global::LocalMcp.App.Composition.AppComposition.BuildHost([], s => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(s, paths));
        Assert.IsType<CoreConnectionInputSplitter>(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IConnectionInputSplitter>(host.Services));
    }
}
