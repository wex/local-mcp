using System.Globalization;
using System.Runtime.CompilerServices;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// Tests assert the English UI text (PLAN 7d), so the test process runs with an English UI
/// culture whatever Windows' display language is. Regional formats (<see cref="CultureInfo.CurrentCulture"/>)
/// stay the machine's, as in the app. A test that needs Finnish sets
/// <see cref="CultureInfo.CurrentUICulture"/> itself (see <see cref="UiCulture.Use"/>).
/// </summary>
internal static class EnglishUiCulture
{
#pragma warning disable CA2255 // A test assembly, not a library: the whole process must start in English.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentUICulture = english;
    }
}

/// <summary>Switches the UI culture for a block of a test: <c>using var _ = UiCulture.Use("fi-FI");</c>.</summary>
internal static class UiCulture
{
    public static IDisposable Use(string name)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
        return new Restore(before);
    }

    private sealed class Restore(CultureInfo before) : IDisposable
    {
        public void Dispose() => CultureInfo.CurrentUICulture = before;
    }
}
