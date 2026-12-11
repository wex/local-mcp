using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Features.Scripts;

/// <summary>A new script to open in the Scripts page editor, e.g. the source of a <c>run_js</c> or <c>run_python</c> call.</summary>
internal sealed record ScriptDraft(string Source, ScriptLanguage Language = ScriptLanguage.JavaScript);

/// <summary>
/// Hands a draft from another page to the Scripts page and switches to it ("Save as script"
/// in the activity log, SPEC 9.5).
/// </summary>
internal interface IScriptDraftHandoff
{
    /// <summary>Shows the Scripts page with a new script pre-filled from <paramref name="draft"/>.</summary>
    /// <returns>False if the Scripts page could not be shown.</returns>
    bool Open(ScriptDraft draft);

    /// <summary>The draft waiting for the Scripts page, if any. Taking it removes it.</summary>
    ScriptDraft? TakePending();
}

/// <summary>Switches the main window to the Scripts page.</summary>
internal interface IScriptsPageNavigator
{
    /// <returns>False if the page could not be shown.</returns>
    bool ShowScriptsPage();
}

/// <summary>
/// Keeps the draft only while the Scripts page is being shown: the shell creates the page
/// synchronously when it navigates, and the page takes the draft as it is created. A draft the
/// page did not take is dropped, so it never shows up on a later visit.
/// </summary>
internal sealed class ScriptDraftHandoff(IScriptsPageNavigator navigator) : IScriptDraftHandoff
{
    private readonly Lock _gate = new();
    private ScriptDraft? _pending;

    public bool Open(ScriptDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (_gate)
        {
            _pending = draft;
        }

        try
        {
            return navigator.ShowScriptsPage();
        }
        finally
        {
            lock (_gate)
            {
                _pending = null;
            }
        }
    }

    public ScriptDraft? TakePending()
    {
        lock (_gate)
        {
            var draft = _pending;
            _pending = null;
            return draft;
        }
    }
}

/// <summary>Navigates through the main window's view model, resolved when needed.</summary>
internal sealed class ShellScriptsPageNavigator(IServiceProvider services) : IScriptsPageNavigator
{
    public bool ShowScriptsPage() =>
        services.GetService<MainWindowViewModel>()?.NavigateTo<ScriptsFeature>() == true;
}
