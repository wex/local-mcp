using System.Windows;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The app's <see cref="IConsentService"/> (decision 0001, 4.4): a topmost dialog per request,
/// like the approval prompt. The authorization server cancels the token when the pairing
/// window closes or the browser gives up; the dialog then closes and
/// <see cref="OperationCanceledException"/> is thrown.
/// </summary>
internal sealed class ConsentService : IConsentService
{
    private readonly IConsentPresenter _presenter;
    private readonly TimeProvider _time;
    private readonly IProfileStore? _profiles;
    private readonly IApiSourceStore? _apis;
    private readonly Lock _gate = new();
    private readonly List<ConsentPromptViewModel> _pending = [];

    public ConsentService(IConsentPresenter presenter, TimeProvider time, IProfileStore? profiles = null, IApiSourceStore? apis = null)
    {
        _presenter = presenter;
        _time = time;
        _profiles = profiles;
        _apis = apis;
    }

    /// <summary>Dialogs waiting for an answer, oldest first.</summary>
    public IReadOnlyList<ConsentPromptViewModel> Pending
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending];
            }
        }
    }

    public async Task<ConsentDecision> RequestAsync(ConsentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> names = [];
        if (_profiles is not null)
        {
            try
            {
                names = [.. (await _profiles.ListAsync(cancellationToken).ConfigureAwait(false)).Select(p => p.Name)];
            }
            catch (LocalMcpException)
            {
                // The dialog still opens; the user can deny, or approve without profiles.
            }
        }

        // The API sources (PLAN 7g); a missing or unusable store gives none, with the reason.
        var apis = await ClientPolicyApiNames.LoadAsync(_apis, cancellationToken).ConfigureAwait(false);
        var prompt = new ConsentPromptViewModel(request, names, _time.GetUtcNow(), apis);
        lock (_gate)
        {
            _pending.Add(prompt);
        }

        try
        {
            await _presenter.ShowAsync(prompt).ConfigureAwait(false);
            return await prompt.Decision.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(prompt);
            }

            await _presenter.CloseAsync(prompt).ConfigureAwait(false);
        }
    }
}

/// <summary>Shows and closes consent dialogs; may be called from any thread. Tests substitute a fake.</summary>
internal interface IConsentPresenter
{
    Task ShowAsync(ConsentPromptViewModel prompt);

    /// <summary>Calls <see cref="ConsentPromptViewModel.Expire"/> and closes the dialog if it is still open. Safe to call more than once.</summary>
    Task CloseAsync(ConsentPromptViewModel prompt);
}

/// <summary>Shows each consent in its own modeless, topmost <see cref="ConsentWindow"/>, brought to the front.</summary>
internal sealed class WindowConsentPresenter : IConsentPresenter
{
    // Touched only on the UI thread.
    private readonly Dictionary<ConsentPromptViewModel, ConsentWindow> _windows = [];

    public Task ShowAsync(ConsentPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            throw new LocalMcpException(ErrorCode.Internal, "The consent dialog cannot be shown because the app is shutting down.");
        }

        return dispatcher.InvokeAsync(() => Show(prompt)).Task;
    }

    public Task CloseAsync(ConsentPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(() =>
        {
            prompt.Expire();
            if (_windows.Remove(prompt, out var window))
            {
                window.Close();
            }
        }).Task;
    }

    private void Show(ConsentPromptViewModel prompt)
    {
        if (prompt.IsClosed)
        {
            return;
        }

        var window = new ConsentWindow(prompt) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        window.Closed += (_, _) =>
        {
            _windows.Remove(prompt);

            // Closing the dialog without answering counts as Deny; a no-op once answered.
            prompt.Deny();
        };

        _windows[prompt] = window;
        window.Show();
        window.Activate();
    }
}

/// <summary>Registers the consent dialog as the app's <see cref="IConsentService"/> (WP 5D).</summary>
internal sealed class ConsentModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IConsentPresenter, WindowConsentPresenter>();
        services.TryAddSingleton<ConsentService>();
        services.TryAddSingleton<IConsentService>(sp => sp.GetRequiredService<ConsentService>());
    }
}
