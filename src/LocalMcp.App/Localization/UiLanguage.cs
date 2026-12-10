using System.Globalization;
using System.Windows;
using System.Windows.Markup;

namespace LocalMcp.App.Localization;

/// <summary>
/// The UI language (PLAN 7d): Windows' display language when it is supported, otherwise
/// English, unless the user chose one in the settings. Text agents see stays English: only
/// the app's own UI is translated.
/// </summary>
public static class UiLanguage
{
    /// <summary>Languages the UI has resources for. English is the neutral language.</summary>
    public static IReadOnlyList<string> Supported { get; } = ["en", "fi"];

    /// <summary>
    /// Sets the UI culture for the whole process. Call once, before the first window:
    /// <paramref name="setting"/> is the stored choice (null follows Windows). Formatting of
    /// dates and numbers keeps the user's regional settings, also inside WPF bindings.
    /// </summary>
    public static void Apply(string? setting)
    {
        var culture = Resolve(setting, CultureInfo.InstalledUICulture);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;

        // WPF formats bindings with the element's Language (en-US unless set), not the
        // thread culture; use the regional format the user chose in Windows.
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));
    }

    /// <summary>The UI culture for <paramref name="setting"/>, given Windows' display language.</summary>
    public static CultureInfo Resolve(string? setting, CultureInfo windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        var wanted = Supported.Contains(setting, StringComparer.OrdinalIgnoreCase)
            ? setting!.ToLowerInvariant()
            : windows.TwoLetterISOLanguageName;
        return wanted switch
        {
            "fi" => CultureInfo.GetCultureInfo("fi-FI"),
            _ => CultureInfo.GetCultureInfo("en-US"),
        };
    }
}
