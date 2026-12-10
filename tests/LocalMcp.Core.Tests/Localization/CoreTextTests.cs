using System.Globalization;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Tests.Localization;

public sealed class CoreTextTests
{
    [Fact]
    public void Reads_English_and_Finnish()
    {
        Assert.Equal("English", CoreText.InCulture("LanguageName", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("suomi", CoreText.InCulture("LanguageName", CultureInfo.GetCultureInfo("fi-FI")));
    }

    [Fact]
    public void Invariant_is_English_whatever_the_UI_culture()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fi-FI");
            Assert.Equal("suomi", CoreText.Get("LanguageName"));
            Assert.Equal("English", CoreText.Invariant("LanguageName"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void A_missing_name_is_marked()
    {
        Assert.Equal("[[NoSuchName]]", CoreText.Get("NoSuchName"));
    }
}
