using System.ComponentModel;
using System.Windows;

namespace LocalMcp.App.Features.Approval;

/// <summary>Modeless approval prompt. Closes itself once the prompt is answered or expired.</summary>
internal partial class ApprovalWindow : Window
{
    private readonly ApprovalPromptViewModel _prompt;

    public ApprovalWindow(ApprovalPromptViewModel prompt)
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
        if (e.PropertyName == nameof(ApprovalPromptViewModel.IsClosed) && _prompt.IsClosed && IsLoaded)
        {
            Close();
        }
    }
}
