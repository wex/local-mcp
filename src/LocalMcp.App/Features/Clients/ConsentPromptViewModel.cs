using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// One pending consent (decision 0001, 4.4): a cloud client asks to connect through OAuth.
/// The user names it, chooses its policy and approves, or denies. Closing the dialog without
/// answering counts as Deny.
/// </summary>
internal sealed partial class ConsentPromptViewModel : ObservableObject
{
    private const string FallbackLabel = "cloud-client";

    private readonly TaskCompletionSource<ConsentDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConsentPromptViewModel(ConsentRequest request, IEnumerable<string> profileNames, DateTimeOffset requestedAt, ClientPolicyApiNames? apis = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;
        RequestedAt = requestedAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
        Policy = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, profileNames, apis);
        Label = SuggestLabel(request.ClientName);
    }

    public ConsentRequest Request { get; }

    public string ClientName => Request.ClientName;

    public string ClientId => Request.ClientId;

    public string RedirectHost => Request.RedirectHost;

    /// <summary>
    /// Whether the client's redirect host is one the user added (a Microsoft host or an own one)
    /// rather than a built-in one (PLAN 7e): the dialog then says so.
    /// </summary>
    public bool IsExtraRedirectHost => !OAuthRedirectHosts.IsBuiltIn(RedirectHost);

    /// <summary>The notice shown when <see cref="IsExtraRedirectHost"/>.</summary>
    public string ExtraRedirectHostNotice => T.Format("Clients.RedirectHostsConsentNotice", RedirectHost);

    public string Code => Request.Code;

    public string RequestedAt { get; }

    public string Title => T.Format("Clients.ConsentTitle", ClientName);

    public ClientPolicyEditorViewModel Policy { get; }

    /// <summary>The name the activity log and approval prompts will show.</summary>
    [ObservableProperty]
    public partial string Label { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Completes with the user's answer. Never faults.</summary>
    public Task<ConsentDecision> Decision => _decision.Task;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand), nameof(DenyCommand))]
    public partial bool IsClosed { get; private set; }

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Approve()
    {
        if (IsClosed)
        {
            return;
        }

        var label = Label.Trim();
        if (ClientTokenLabels.Check(label) is { } problem)
        {
            ErrorMessage = CoreText.ForUser(problem);
            return;
        }

        var policy = Policy.TryBuild(out var error);
        if (policy is null)
        {
            ErrorMessage = error;
            return;
        }

        ErrorMessage = null;
        IsClosed = true;
        _decision.TrySetResult(new ConsentDecision(true, label, policy));
    }

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Deny()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _decision.TrySetResult(ConsentDecision.Denied);
    }

    /// <summary>The server gave up waiting (cancellation). The decision task stays incomplete.</summary>
    public void Expire() => IsClosed = true;

    /// <summary>A valid label from the registered name, e.g. "ChatGPT" gives "chatgpt".</summary>
    internal static string SuggestLabel(string? clientName)
    {
        var words = (clientName ?? string.Empty).Trim().ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var label = BridgeHandshake.SanitizeLabel(string.Join('-', words)).Trim('_', '-', '.');
        return ClientTokenLabels.Check(label) is null ? label : FallbackLabel;
    }

    private bool CanAnswer() => !IsClosed;
}
