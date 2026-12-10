using System.ComponentModel;
using System.Windows;

namespace LocalMcp.App.Features.Clients;

/// <summary>Modeless consent dialog. Closes itself once the prompt is answered or expired.</summary>
internal partial class ConsentWindow : Window
{
    private readonly ConsentPromptViewModel _prompt;

    public ConsentWindow(ConsentPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        _prompt = prompt;
        InitializeComponent();
        DataContext = prompt;
        prompt.PropertyChanged += OnPromptPropertyChanged;
        Closed += (_, _) => prompt.PropertyChanged -= OnPromptPropertyChanged;
    }

    private void OnPromptPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConsentPromptViewModel.IsClosed) && _prompt.IsClosed && IsLoaded)
        {
            Close();
        }
    }
}
