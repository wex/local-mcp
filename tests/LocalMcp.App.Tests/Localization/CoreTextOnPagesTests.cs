using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Server.Transport.Http;

namespace LocalMcp.App.Tests.Localization;

/// <summary>
/// Pages show text from Core in the UI language (PLAN 7e): the Core string is English for
/// agents and logs, and the page shows its copy through <see cref="CoreText.ForUser(string?)"/>.
/// </summary>
public sealed class CoreTextOnPagesTests
{
    [Fact]
    public void A_saved_workspace_problem_shows_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var item = new SavedWorkspaceItem(new SavedWorkspaceInfo("broken", 14, [], DateTimeOffset.UnixEpoch, CoreText.Message("DuckDbFile.NotDuckDb", "broken")));

        Assert.Equal("'broken' ei ole DuckDB-tietokantatiedosto.", item.TablesText);
    }

    [Fact]
    public void A_settings_file_problem_shows_in_finnish_on_the_clients_page()
    {
        using var _ = UiCulture.Use("fi-FI");
        var settings = new BrokenHttpSettings(CoreText.Message("Http.FileProblem", @"C:\s\http-transport.json", CoreText.Message("SettingsFile.Empty")));

        var text = HttpClientsViewModel.DescribeStatus(new HttpTransportStatus(), settings);

        Assert.Equal(
            @"HTTP-asetustiedostoa 'C:\s\http-transport.json' ei voi käyttää, joten HTTP on pois päältä: se on tyhjä. Tiedostoa ei ole muutettu; korjaa tai siirrä se ja tallenna sitten uudelleen.",
            text);
    }

    [Fact]
    public void A_contract_rule_the_page_does_not_know_shows_in_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");

        var errors = RemoteAccessViewModel.Check(new RemoteAccessOptions { MaxFailedAuth = 1 });

        Assert.Equal(["Epäonnistuneiden kirjautumisten määrän ennen lukitusta on oltava väliltä 3–1000."], errors);
    }

    [Fact]
    public void English_stays_english()
    {
        var item = new SavedWorkspaceItem(new SavedWorkspaceInfo("broken", 14, [], DateTimeOffset.UnixEpoch, CoreText.Message("DuckDbFile.NotDuckDb", "broken")));

        Assert.Equal("'broken' is not a DuckDB database file.", item.TablesText);
    }

    private sealed class BrokenHttpSettings(string problem) : IHttpTransportSettings
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public HttpTransportOptions Current { get; } = new();

        public string? Problem { get; } = problem;

        public Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
