using System.Windows.Controls;
using LocalMcp.App.Features.Apis;
using LocalMcp.App.Tests.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Apis;

/// <summary>The APIs page laid out in English and Finnish (WP 9B); screenshots with <c>LOCALMCP_SCREENSHOTS</c>.</summary>
public sealed class ApisPageTests
{
    [Theory]
    [InlineData("en-US", "APIs", "Edit API", "Authentication", "Client secret", "Token URL", "Allowed paths")]
    [InlineData("fi-FI", "Rajapinnat", "Muokkaa rajapintaa", "Todennus", "Asiakkaan salaisuus (client secret)", "Tunnuksen osoite (token URL)", "Sallitut polut")]
    public void The_page_renders_in_the_ui_language(
        string culture, string title, string heading, string authentication, string secret, string tokenUrl, string paths) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var page = new ApisPage();
        var source = TestApis.Rest("crm") with
        {
            Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "client-1", TokenUrl = "https://login.example.com/token" },
            WriteMode = WriteMode.Ask,
            EnabledForAgents = false,
        };
        page.Store.SaveAsync(source).GetAwaiter().GetResult();
        page.Store.SaveAsync(TestApis.GraphQl("graph")).GetAwaiter().GetResult();
        page.Secrets.SetAsync(source.Id, SecretKind.Password, "client-secret").GetAwaiter().GetResult();
        var (vm, editor) = page.OpenAsync(source).GetAwaiter().GetResult();
        editor.TestCommand.ExecuteAsync(null).GetAwaiter().GetResult();

        var view = new ApisView(vm);
        var rendered = PageRendering.Layout(view, 980);

        var texts = PageRendering.Texts(rendered).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(title, texts);
        Assert.Contains(heading, texts);
        Assert.Contains(authentication, texts);
        Assert.Contains(secret, texts);
        Assert.Contains(tokenUrl, texts);
        Assert.Contains(paths, texts);
        Assert.Contains("HTTP 200  ·  application/json  ·  1 ms", texts);
        Assert.Empty(PageRendering.Clipped(rendered));
        if (culture == "fi-FI")
        {
            Assert.Contains("Testaa", texts);
            Assert.Contains("Tallenna", texts);
            Assert.Contains("REST  ·  kirjoitus: Kysy", texts);
            Assert.Contains("Ei agenttien käytössä", texts);
            Assert.DoesNotContain(texts, t => t is "Save" or "Test" or "Remove" or "Add API");
        }

        PageRendering.Screenshot(rendered, $"apis-{culture}");
    });

    [Theory]
    [InlineData("en-US", "The API sources file cannot be used")]
    [InlineData("fi-FI", "Rajapintojen tiedostoa ei voi käyttää")]
    public void An_unusable_file_shows_above_the_page(string culture, string problem) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var page = new ApisPage();
        var store = new FailingApiSourceStore { ListError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json: bad JSON.") };
        var vm = page.Create(store);
        vm.LoadAsync().GetAwaiter().GetResult();

        var rendered = PageRendering.Layout(new ApisView(vm), 980);

        Assert.Contains(PageRendering.Texts(rendered), t => t.StartsWith(problem, StringComparison.Ordinal) && t.EndsWith("bad JSON.", StringComparison.Ordinal));
        PageRendering.Screenshot(rendered, $"apis-problem-{culture}");
    });

    [Fact]
    public void Without_the_api_services_the_page_says_it_is_unavailable() => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture("en-US");
        var feature = new ApisFeature();
        var services = new ServiceCollection();
        services.AddSingleton<ISecretStore>(new LocalMcp.Testing.InMemorySecretStore());
        feature.ConfigureServices(services);
        using var provider = services.BuildServiceProvider();

        var view = feature.CreateView(provider);

        var text = Assert.IsType<TextBlock>(view).Text;
        Assert.StartsWith("The APIs page is not available: ", text, StringComparison.Ordinal);
    });

    [Fact]
    public void With_the_api_services_the_page_opens() => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture("en-US");
        var page = new ApisPage();
        var feature = new ApisFeature();
        var services = new ServiceCollection();
        services.AddSingleton<ISecretStore>(page.Secrets);
        services.AddSingleton<IApiSourceStore>(page.Store);
        services.AddSingleton<IApiClient>(page.Client);
        feature.ConfigureServices(services);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        Assert.IsType<ApisView>(feature.CreateView(provider));
    });
}
