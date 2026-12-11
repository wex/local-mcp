using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Scripts;

/// <summary>The Scripts page (WP 3A-2, SPEC 9.5). Between Shared folders (250) and Clients (300).</summary>
internal sealed class ScriptsFeature : IFeatureModule
{
    internal static string UnavailableMessage => T.Get("Scripts.Unavailable");

    public string Title => T.Get("Scripts.Title");

    public int Order => 280;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<IScriptsPageNavigator, ShellScriptsPageNavigator>();
        services.TryAddSingleton<IScriptDraftHandoff, ScriptDraftHandoff>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        var library = services.GetService<IScriptLibrary>();
        var drafts = services.GetService<IScriptDraftHandoff>();
        if (library is null)
        {
            // The store is not registered (a branch without WP 3A-1). Drop a draft handed over
            // meanwhile and say why the page is empty instead of failing.
            drafts?.TakePending();
            return new TextBlock { Text = UnavailableMessage, TextWrapping = TextWrapping.Wrap };
        }

        // The Python services (WP 10A) may be missing: the Python section then says so.
        var viewModel = CreateViewModel(
            library,
            services.GetRequiredService<IConfirmationPrompt>(),
            drafts,
            services.GetService<IPythonSettings>(),
            services.GetService<IPythonRuntime>());
        var view = new ScriptsView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }

    /// <summary>Creates the page's view model and opens a draft handed over by another page.</summary>
    internal static ScriptsViewModel CreateViewModel(
        IScriptLibrary library,
        IConfirmationPrompt confirm,
        IScriptDraftHandoff? drafts,
        IPythonSettings? pythonSettings = null,
        IPythonRuntime? pythonRuntime = null)
    {
        var viewModel = new ScriptsViewModel(library, confirm, pythonSettings, pythonRuntime);
        if (drafts?.TakePending() is { } draft)
        {
            viewModel.StartDraft(draft);
        }

        return viewModel;
    }
}
