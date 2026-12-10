using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Shell;

/// <summary>
/// The pause switch (SPEC 4.2) as shown in the main window header and the tray menu. Follows
/// <see cref="IPauseState"/>, so a change made anywhere shows everywhere.
/// </summary>
public sealed partial class PauseSwitchViewModel : ObservableObject, IDisposable
{
    private readonly IPauseState _pause;
    private readonly SynchronizationContext? _context;

    public PauseSwitchViewModel(IPauseState pause)
    {
        ArgumentNullException.ThrowIfNull(pause);
        _pause = pause;

        // Created on the UI thread in the app; state changes from other threads are posted there.
        _context = SynchronizationContext.Current;
        _pause.Changed += OnPauseChanged;
    }

    public bool IsPaused => _pause.IsPaused;

    /// <summary>"Running" or "Paused".</summary>
    public string StatusText => T.Get(IsPaused ? "Shell.Paused" : "Shell.Running");

    /// <summary>One line on what the state means for agents.</summary>
    public string StatusDetail => T.Get(IsPaused ? "Shell.PausedDetail" : "Shell.RunningDetail");

    /// <summary>Label of the switch: the action it performs.</summary>
    public string ToggleText => T.Get(IsPaused ? "Shell.Resume" : "Shell.Pause");

    [RelayCommand]
    private void Toggle()
    {
        if (_pause.IsPaused)
        {
            _pause.Resume();
        }
        else
        {
            _pause.Pause();
        }
    }

    public void Dispose() => _pause.Changed -= OnPauseChanged;

    private void OnPauseChanged(object? sender, EventArgs e)
    {
        if (_context is null || SynchronizationContext.Current == _context)
        {
            RaiseStateChanged();
        }
        else
        {
            _context.Post(_ => RaiseStateChanged(), null);
        }
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(ToggleText));
    }
}
