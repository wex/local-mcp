using System.Globalization;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.About;
using LocalMcp.App.Shell;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.About;

/// <summary>"Language / Kieli" on the About page (PLAN 7d).</summary>
public sealed class LanguageSelectorViewModelTests : IDisposable
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private static readonly CultureInfo Finnish = CultureInfo.GetCultureInfo("fi-FI");

    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void Follow_windows_names_the_language_windows_gives()
    {
        var finnishWindows = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), Finnish, English);
        var swedishWindows = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), CultureInfo.GetCultureInfo("sv-SE"), English);

        Assert.Equal(["Follow Windows (Suomi)", "English", "Suomi"], finnishWindows.Options.Select(o => o.Label));
        Assert.Equal([null, "en", "fi"], finnishWindows.Options.Select(o => o.Code));
        Assert.Equal("Follow Windows (English)", swedishWindows.Options[0].Label);
    }

    [Fact]
    public void The_labels_follow_the_ui_language_but_the_languages_keep_their_own_names()
    {
        using var _ = UiCulture.Use("fi-FI");
        var vm = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), English, Finnish);

        Assert.Equal(["Seuraa Windowsia (English)", "English", "Suomi"], vm.Options.Select(o => o.Label));
    }

    [Fact]
    public void With_nothing_stored_the_selector_follows_windows()
    {
        var vm = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), English, English);

        Assert.Null(vm.Selected.Code);
        Assert.False(vm.RestartNeeded);
    }

    [Theory]
    [InlineData("fi", "fi")]
    [InlineData("FI", "fi")]
    [InlineData("en", "en")]
    [InlineData("de", null)]
    public void The_stored_choice_is_selected(string stored, string? expected)
    {
        var store = ShellTestSupport.NewSettingsStore(_paths);
        store.Update(s => s with { Language = stored });

        var vm = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), English, English);

        Assert.Equal(expected, vm.Selected.Code);
    }

    [Fact]
    public void Choosing_a_language_saves_it_for_the_next_start()
    {
        var vm = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), English, English);

        vm.Selected = vm.Options.Single(o => o.Code == "fi");

        Assert.Equal("fi", ShellTestSupport.NewSettingsStore(_paths).Load().Language);
        Assert.Equal("fi", ShellSettingsStore.ReadLanguage(_paths));

        vm.Selected = vm.Options[0];

        Assert.Null(ShellTestSupport.NewSettingsStore(_paths).Load().Language);
        Assert.Null(ShellSettingsStore.ReadLanguage(_paths));
    }

    [Fact]
    public void The_restart_note_shows_only_while_the_choice_differs_from_the_running_language()
    {
        // Runs in English; Windows is Finnish.
        var vm = new LanguageSelectorViewModel(ShellTestSupport.NewSettingsStore(_paths), Finnish, English);
        vm.Selected = vm.Options.Single(o => o.Code == "en");
        Assert.False(vm.RestartNeeded);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.Selected = vm.Options[0]; // Follow Windows: Finnish
        Assert.True(vm.RestartNeeded);
        Assert.Contains(nameof(LanguageSelectorViewModel.RestartNeeded), changed);

        vm.Selected = vm.Options.Single(o => o.Code == "fi");
        Assert.True(vm.RestartNeeded);

        vm.Selected = vm.Options.Single(o => o.Code == "en");
        Assert.False(vm.RestartNeeded);
    }

    [Fact]
    public void The_about_page_offers_the_selector_from_the_app_host() => ShellTestSupport.RunOnSta(() =>
    {
        using var host = AppComposition.BuildHost([], s => s.AddSingleton(_paths));

        var vm = host.Services.GetRequiredService<AboutViewModel>();

        Assert.NotNull(vm.Language);
        Assert.Equal(3, vm.Language.Options.Count);
    });
}
