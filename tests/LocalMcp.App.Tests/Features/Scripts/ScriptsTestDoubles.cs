using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Scripts;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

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

/// <summary>
/// A <see cref="FakePythonRuntime"/> whose install, repair, cache clearing and <c>Inspect</c> can
/// fail or wait (PLAN 7h, WP 10C): <see cref="Failure"/> is thrown (after the state turns to
/// Failed with its message), and <see cref="Gate"/>, when set, holds each action until completed.
/// </summary>
internal sealed class ScriptablePythonRuntime : IPythonRuntime
{
    public FakePythonRuntime Inner { get; } = new();

    public LocalMcpException? Failure { get; set; }

    public LocalMcpException? InspectFailure { get; set; }

    public TaskCompletionSource? Gate { get; set; }

    public List<string> Calls { get; } = [];

    public PythonRuntimeStatus Status
    {
        get => Inner.Status;
        set => Inner.Status = value;
    }

    public event EventHandler? StatusChanged
    {
        add => Inner.StatusChanged += value;
        remove => Inner.StatusChanged -= value;
    }

    public Task InstallAsync(CancellationToken cancellationToken) => ActAsync("install", () => Inner.InstallAsync(cancellationToken));

    public Task RepairAsync(CancellationToken cancellationToken) => ActAsync("repair", () => Inner.RepairAsync(cancellationToken));

    public Task ClearCacheAsync(CancellationToken cancellationToken) => ActAsync("clear", () => Inner.ClearCacheAsync(cancellationToken));

    public PythonScriptInfo Inspect(string source) => InspectFailure is { } failure ? throw failure : Inner.Inspect(source);

    public Task<PythonRunResult> RunAsync(PythonRunRequest request, IScriptHost host, CancellationToken cancellationToken) =>
        Inner.RunAsync(request, host, cancellationToken);

    private async Task ActAsync(string name, Func<Task> action)
    {
        Calls.Add(name);
        if (Gate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        if (Failure is { } failure)
        {
            Inner.Status = Inner.Status with { State = PythonRuntimeState.Failed, Problem = failure.Message };
            throw failure;
        }

        await action().ConfigureAwait(false);
    }
}
