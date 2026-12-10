using System.Windows.Controls;

namespace LocalMcp.App.Features.Clients;

/// <summary>The policy editor of a remote client; its DataContext is a <see cref="ClientPolicyEditorViewModel"/>.</summary>
internal partial class ClientPolicyEditorView : UserControl
{
    public ClientPolicyEditorView() => InitializeComponent();
}
