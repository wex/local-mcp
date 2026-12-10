using System.IO;
using System.Text;
using System.Text.Json;
using LocalMcp.App.Features.About;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Tests.Features.About;

public sealed class ContributorCatalogTests
{
    [Fact]
    public void The_embedded_file_is_in_the_app_and_parses()
    {
        var logger = new RecordingLogger();
        var catalog = new ContributorCatalog(
            () => typeof(ContributorCatalog).Assembly.GetManifestResourceStream(ContributorCatalog.ResourceName), logger);

        Assert.NotEmpty(catalog.Contributors);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.All(catalog.Contributors, c => Assert.True(AboutLinks.IsAllowed(c.Profile)));
    }

    [Fact]
    public void The_public_constructor_reads_the_embedded_file()
    {
        Assert.NotEmpty(new ContributorCatalog().Contributors);
    }

    [Fact]
    public void A_valid_file_gives_login_profile_and_count()
    {
        var contributors = ContributorCatalog.Parse(File(("wex", "https://github.com/wex", 123)));

        var only = Assert.Single(contributors);
        Assert.Equal("wex", only.Login);
        Assert.Equal(new Uri("https://github.com/wex"), only.Profile);
        Assert.Equal(123, only.Contributions);
    }

    [Fact]
    public void Contributors_are_ordered_by_contributions_then_login()
    {
        var contributors = ContributorCatalog.Parse(File(
            ("zed", "https://github.com/zed", 5),
            ("Bob", "https://github.com/Bob", 10),
            ("alice", "https://github.com/alice", 10),
            ("carol", "https://github.com/carol", 1),
            ("anna", "https://github.com/anna", 5)));

        Assert.Equal(["alice", "Bob", "anna", "zed", "carol"], contributors.Select(c => c.Login));
    }

    [Theory]
    [InlineData("https://evil.example/wex")]
    [InlineData("http://github.com/wex")]
    [InlineData("https://github.com/someone-else")]
    [InlineData("https://github.com/wex?tab=repositories")]
    [InlineData("https://github.com/wex#top")]
    [InlineData("https://github.com:8443/wex")]
    [InlineData("https://user@github.com/wex")]
    [InlineData("https://github.com/wex/local-mcp")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("not a url")]
    public void An_entry_whose_profile_is_not_its_github_page_is_left_out(string url)
    {
        var contributors = ContributorCatalog.Parse(File(("wex", url, 3), ("other", "https://github.com/other", 1)));

        Assert.Equal(["other"], contributors.Select(c => c.Login));
    }

    [Theory]
    [InlineData("-wex")]
    [InlineData("wex/../x")]
    [InlineData("")]
    [InlineData("dependabot[bot]")]
    [InlineData("a-very-long-login-name-that-goes-past-39-chars")]
    public void An_entry_with_an_invalid_login_is_left_out(string login)
    {
        var contributors = ContributorCatalog.Parse(File((login, "https://github.com/" + login, 3)));

        Assert.Empty(contributors);
    }

    [Fact]
    public void A_login_listed_twice_is_shown_once()
    {
        var contributors = ContributorCatalog.Parse(File(("wex", "https://github.com/wex", 3), ("WEX", "https://github.com/WEX", 1)));

        Assert.Equal(3, Assert.Single(contributors).Contributions);
    }

    [Fact]
    public void Unknown_properties_are_ignored()
    {
        const string json = """
            {"schemaVersion":1,"repository":"https://github.com/wex/local-mcp","generated":"2026-12-10",
             "contributors":[{"login":"wex","url":"https://github.com/wex","contributions":2,"email":"x@example.com"}]}
            """;

        Assert.Single(ContributorCatalog.Parse(json));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":2,"contributors":[]}""")]
    [InlineData("""{"schemaVersion":"1","contributors":[]}""")]
    [InlineData("""{"schemaVersion":1}""")]
    [InlineData("""{"schemaVersion":1,"contributors":{}}""")]
    [InlineData("""{"schemaVersion":1,"contributors":["wex"]}""")]
    [InlineData("""{"schemaVersion":1,"contributors":[{"login":"wex","url":"https://github.com/wex"}]}""")]
    [InlineData("""{"schemaVersion":1,"contributors":[{"login":"wex","url":"https://github.com/wex","contributions":-1}]}""")]
    [InlineData("""{"schemaVersion":1,"contributors":[{"login":"wex","url":"https://github.com/wex","contributions":"5"}]}""")]
    public void A_file_of_the_wrong_shape_is_refused(string json)
    {
        Assert.Throws<FormatException>(() => ContributorCatalog.Parse(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("not json")]
    public void Invalid_json_is_refused(string json)
    {
        Assert.ThrowsAny<JsonException>(() => ContributorCatalog.Parse(json));
    }

    [Fact]
    public void A_missing_file_shows_nothing_and_logs()
    {
        var logger = new RecordingLogger();

        var catalog = new ContributorCatalog(() => null, logger);

        Assert.Empty(catalog.Contributors);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("""{"schemaVersion":99,"contributors":[]}""")]
    public void A_malformed_file_shows_nothing_and_logs(string json)
    {
        var logger = new RecordingLogger();

        var catalog = new ContributorCatalog(() => new MemoryStream(Encoding.UTF8.GetBytes(json)), logger);

        Assert.Empty(catalog.Contributors);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.NotNull(warning.Exception);
    }

    [Fact]
    public void An_oversized_file_shows_nothing_and_logs()
    {
        var logger = new RecordingLogger();
        var big = new MemoryStream(new byte[(1024 * 1024) + 1]);

        var catalog = new ContributorCatalog(() => big, logger);

        Assert.Empty(catalog.Contributors);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void A_failing_stream_shows_nothing_and_logs()
    {
        var logger = new RecordingLogger();

        var catalog = new ContributorCatalog(() => throw new IOException("disk gone"), logger);

        Assert.Empty(catalog.Contributors);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    internal static string File(params (string Login, string Url, int Contributions)[] entries) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            repository = "https://github.com/wex/local-mcp",
            contributors = entries.Select(e => new { login = e.Login, url = e.Url, contributions = e.Contributions }),
        });

    internal static ContributorCatalog Catalog(params (string Login, string Url, int Contributions)[] entries) =>
        new(() => new MemoryStream(Encoding.UTF8.GetBytes(File(entries))), new RecordingLogger());
}

internal sealed class RecordingLogger : ILogger
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
