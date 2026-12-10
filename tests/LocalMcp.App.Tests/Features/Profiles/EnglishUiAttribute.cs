using System.Globalization;
using System.Reflection;
using Xunit.v3;

namespace LocalMcp.App.Tests.Features.Profiles;

/// <summary>
/// Runs a test with the English UI (en-US UI culture), so tests that check the English text
/// pass on a Finnish Windows too. Formatting keeps the machine's regional culture.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class EnglishUiAttribute : BeforeAfterTestAttribute
{
    private CultureInfo? _before;

    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        _before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (_before is not null)
        {
            CultureInfo.CurrentUICulture = _before;
        }
    }
}
