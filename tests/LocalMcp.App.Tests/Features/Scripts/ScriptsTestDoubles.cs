using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Scripts;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Scripts;

/// <summary>Answers every confirmation with <see cref="Answer"/> and records the questions.</summary>
internal sealed class RecordingConfirmation : IConfirmationPrompt
{
    public bool Answer { get; set; } = true;

    public List<(string Title, string Message)> Questions { get; } = [];

    public bool Confirm(string title, string message)
    {
        Questions.Add((title, message));
        return Answer;
    }
}

/// <summary>
/// Stands in for the shell: "showing" the Scripts page creates its view model the way
/// <see cref="ScriptsFeature.CreateView"/> does, so a handed-over draft is taken.
/// </summary>
internal sealed class FakeScriptsPage(IScriptLibrary library, IConfirmationPrompt confirm) : IScriptsPageNavigator
{
    public IScriptDraftHandoff? Handoff { get; set; }

    public bool Available { get; set; } = true;

    public int Shown { get; private set; }

    public ScriptsViewModel? Page { get; private set; }

    public bool ShowScriptsPage()
    {
        if (!Available)
        {
            return false;
        }

        Shown++;
        Page = ScriptsFeature.CreateViewModel(library, confirm, Handoff);
        return true;
    }
}

/// <summary>An <see cref="IScriptLibrary"/> whose every call fails with <see cref="Error"/>.</summary>
internal sealed class FailingScriptLibrary(LocalMcpException error) : IScriptLibrary
{
    public LocalMcpException Error { get; } = error;

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default) => throw Error;

    public Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default) => throw Error;

    public Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default) => throw Error;

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw Error;
}
