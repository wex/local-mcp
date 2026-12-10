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
    [InlineData(DatabaseKind.PostgreSql, "postgres://reader:s3cret@db/shop?sslkey=C:%5Cc.key&sslpassword=k3y", "s3cret")]
    [InlineData(DatabaseKind.PostgreSql, "Host=db;SSL Key=C:\\c.key;SSL Password=k3y", null)]
    [InlineData(DatabaseKind.MySql, "Server=db;Certificate File=C:\\c.pfx;CertificatePassword=k3y", null)]
    public void Client_key_password_is_split(DatabaseKind kind, string input, string? password)
    {
        var split = _splitter.TrySplit(kind, input);
        Assert.NotNull(split);
        Assert.Equal(password, split.Password);
        Assert.Equal("k3y", split.ClientKeyPassword);
        Assert.DoesNotContain("k3y", split.ConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("k3y", split.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", split.ToString(), StringComparison.Ordinal);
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
