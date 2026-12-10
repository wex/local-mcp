using System.Globalization;
using System.Net;
using LocalMcp.Server.Tests.Transport.Remote.OAuth;

namespace LocalMcp.Server.Tests.Localization;

/// <summary>
/// The pages the authorization endpoint shows in the user's browser are in the UI language
/// (PLAN 7e); the app log keeps English.
/// </summary>
[Collection(nameof(ProcessCulture))]
public sealed class OAuthPagesCultureTests
{
    [Theory]
    [InlineData("fi-FI", "fi", "Uusia yhteyksiä ei oteta vastaan", "local-mcp yhdistää uuden asiakkaan vain, kun sen paritusikkuna on auki.")]
    [InlineData("en-US", "en", "Not accepting new connections", "local-mcp connects a new client only while its pairing window is open.")]
    public async Task A_refusal_page_is_in_the_ui_language(string culture, string lang, string title, string text)
    {
        using var ui = UiLanguage(culture);
        await using var host = await OAuthTestHost.StartAsync();

        var page = await host.OpenAuthorizeAsync(OAuthTestHost.AuthorizeQuery(OAuthTestHost.ChatGptClientId, OAuthTestHost.ChatGptRedirect, "challenge"));

        var html = WebUtility.HtmlDecode(page.Html);
        Assert.Equal(HttpStatusCode.Forbidden, page.Status);
        Assert.Contains($"<html lang=\"{lang}\">", html, StringComparison.Ordinal);
        Assert.Contains($"<h1>{title}</h1>", html, StringComparison.Ordinal);
        Assert.Contains(text, html, StringComparison.Ordinal);
        Assert.Contains(host.Log.Lines, l => l.Contains("pairing window closed", StringComparison.Ordinal));
    }

    private static IDisposable UiLanguage(string name)
    {
        if (name == "fi-FI")
        {
            return FinnishCulture.Use();
        }

        var before = (CultureInfo.CurrentUICulture, CultureInfo.DefaultThreadCurrentUICulture);
        var culture = CultureInfo.GetCultureInfo(name);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        return new Restore(before);
    }

    private sealed class Restore((CultureInfo UiCulture, CultureInfo? DefaultUiCulture) before) : IDisposable
    {
        public void Dispose()
        {
            CultureInfo.CurrentUICulture = before.UiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = before.DefaultUiCulture;
        }
    }
}
