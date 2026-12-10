using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Features.About;

/// <summary>A choice in the language selector. A null code follows Windows.</summary>
/// <param name="Code">The stored value of <see cref="ShellSettings.Language"/>.</param>
/// <param name="Label">What the selector shows.</param>
internal sealed record LanguageOption(string? Code, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// "Language / Kieli" on the About page (PLAN 7d): Follow Windows (naming the language that
/// is), English or Suomi. The choice is saved in <see cref="ShellSettings.Language"/> at once
/// and applied when the app starts again (<see cref="UiLanguage.Apply"/>); the page says so
/// while the choice differs from the language the app runs in.
/// </summary>
internal sealed class LanguageSelectorViewModel : ObservableObject
{
    private readonly ShellSettingsStore _settings;
    private readonly CultureInfo _windows;
    private readonly CultureInfo _running;
    private LanguageOption _selected;

    /// <param name="settings">Where the choice is stored.</param>
    /// <param name="windows">Windows' display language as <see cref="UiLanguage.Apply"/> reads it; defaults to <see cref="CultureInfo.InstalledUICulture"/>.</param>
    /// <param name="running">The UI culture the app runs in; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    public LanguageSelectorViewModel(ShellSettingsStore settings, CultureInfo? windows = null, CultureInfo? running = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _windows = windows ?? CultureInfo.InstalledUICulture;
        _running = running ?? CultureInfo.CurrentUICulture;

        Options =
        [
            new(null, T.Format("About.LanguageFollowWindows", LanguageName(UiLanguage.Resolve(null, _windows)))),
            new("en", T.Get("About.LanguageEnglish")),
            new("fi", T.Get("About.LanguageFinnish")),
        ];

        var stored = settings.Load().Language;
        _selected = Options.FirstOrDefault(o => string.Equals(o.Code, stored, StringComparison.OrdinalIgnoreCase)) ?? Options[0];
    }

    public IReadOnlyList<LanguageOption> Options { get; }

    /// <summary>The chosen language. Setting it saves the choice.</summary>
    public LanguageOption Selected
    {
        get => _selected;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (SetProperty(ref _selected, value))
            {
                _settings.Update(s => s with { Language = value.Code });
                OnPropertyChanged(nameof(RestartNeeded));
            }
        }
    }

    /// <summary>The chosen language is not the one the app runs in: it takes effect at the next start.</summary>
    public bool RestartNeeded =>
        !string.Equals(UiLanguage.Resolve(Selected.Code, _windows).Name, _running.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The language's own name, as the selector lists it.</summary>
    private static string LanguageName(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName == "fi" ? T.Get("About.LanguageFinnish") : T.Get("About.LanguageEnglish");
}
