using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Approval;

/// <summary>Modeless approval prompt. Closes itself once the prompt is answered or expired.</summary>
internal partial class ApprovalWindow : Window
{
    /// <summary>The height of a remote client's API write prompt; the others keep the XAML's.</summary>
    internal const double RemoteApiHeight = 660;

    /// <summary>The size of a Python run's prompt: the warning, the packages and the whole source.</summary>
    internal const double PythonWidth = 780;

    internal const double PythonHeight = 720;

    private readonly ApprovalPromptViewModel _prompt;

    public ApprovalWindow(ApprovalPromptViewModel prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        _prompt = prompt;
        InitializeComponent();

        // A remote client's API write has the remote notice, the retry note and a heading above
        // the request: taller, so the request and its body keep room to be read.
        if (prompt.IsApi && prompt.IsRemote)
        {
            Height = RemoteApiHeight;
        }

        // An HTTP request is one line (method and URL) and its body the larger part.
        if (prompt.Kind == ApprovalKind.Http)
        {
            StatementRow.Height = new GridLength(1, GridUnitType.Star);
            ParametersRow.Height = new GridLength(2, GridUnitType.Star);
        }

        // A Python run (PLAN 7h): room for the source, the arguments below it smaller. Enter denies:
        // no Allow button is ever the default, and Deny has the focus when the window opens.
        if (prompt.IsPython)
        {
            Width = PythonWidth;
            Height = PythonHeight;
            StatementRow.Height = new GridLength(3, GridUnitType.Star);
            ParametersRow.Height = new GridLength(1, GridUnitType.Star);
            DenyButton.IsDefault = true;
            FocusManager.SetFocusedElement(this, DenyButton);
        }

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
