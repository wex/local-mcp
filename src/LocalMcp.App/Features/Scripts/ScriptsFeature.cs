using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Scripts;

/// <summary>The Scripts page (WP 3A-2, SPEC 9.5). Between Shared folders (250) and Clients (300).</summary>
internal sealed class ScriptsFeature : IFeatureModule
{
    internal const string UnavailableMessage =
        "The Scripts page is not available: the script library is not part of this build.";

    public string Title => "Scripts";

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

        var viewModel = CreateViewModel(library, services.GetRequiredService<IConfirmationPrompt>(), drafts);
        var view = new ScriptsView(viewModel);
        _ = viewModel.LoadAsync();
        return view;
    }

    /// <summary>Creates the page's view model and opens a draft handed over by another page.</summary>
    internal static ScriptsViewModel CreateViewModel(IScriptLibrary library, IConfirmationPrompt confirm, IScriptDraftHandoff? drafts)
    {
        var viewModel = new ScriptsViewModel(library, confirm);
        if (drafts?.TakePending() is { } draft)
        {
            viewModel.StartDraft(draft);
        }

        return viewModel;
    }
}
