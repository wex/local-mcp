using LocalMcp.App.Features.Project;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Project;

/// <summary>The first-use window, played by the test: <see cref="OnShow"/> is what the user does before it closes.</summary>
internal sealed class FakeFirstUseDialog : IFirstUseDialog
{
    /// <summary>Null: the user closes the window without answering.</summary>
    public Func<FirstUseViewModel, Task>? OnShow { get; set; }

    public List<FirstUseViewModel> Shown { get; } = [];

    public List<string> Errors { get; } = [];

    /// <summary>How often the view model asked the window to close while it was shown.</summary>
    public int CloseRequests { get; private set; }

    public async Task ShowAsync(FirstUseViewModel viewModel)
    {
        Shown.Add(viewModel);
        viewModel.CloseRequested += (_, _) => CloseRequests++;
        if (OnShow is { } act)
        {
            await act(viewModel);
        }
    }

    public void ShowError(string message) => Errors.Add(message);
}

/// <summary>An <see cref="IFirstUse"/> whose project cannot be read at all.</summary>
internal sealed class UnreadableFirstUse(Exception failure) : IFirstUse
{
    public Task<FirstUseSummary?> GetPendingAsync(CancellationToken cancellationToken = default) => Task.FromException<FirstUseSummary?>(failure);

    public Task UseAsIsAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Not asked.");

    public Task ReviewFirstAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Not asked.");
}

internal static class FirstUseSamples
{
    /// <summary>A project in which nothing acts without asking and nothing points outside it.</summary>
    public static FirstUseSummary Quiet => new()
    {
        ProjectName = "Sales 2026",
        Profiles = 1,
        JavaScriptScripts = 2,
        SharedFolders = 1,
    };

    /// <summary>A project with something of every kind in the dialog.</summary>
    public static FirstUseSummary Loud => new()
    {
        ProjectName = "Sales 2026",
        Profiles = 5,
        Apis = 3,
        JavaScriptScripts = 2,
        PythonScripts = 1200,
        SavedWorkspaces = 1,
        SharedFolders = 2,
        WritesWithoutAsking = ["warehouse", "crm"],
        ScriptsWithoutAsking = ["runner", "writer"],
        PythonOn = true,
        AbsoluteFolders = ["documents"],
        AbsoluteSqliteProfiles = ["elsewhere"],
        SecretsToEnter = 4,
    };
}
