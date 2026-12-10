using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Approval;

/// <summary>
/// One pending approval (SPEC 7.2). The window binds to it; <see cref="Decision"/> completes
/// when the user answers. Closing the window without answering counts as Deny.
/// </summary>
internal sealed partial class ApprovalPromptViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly TaskCompletionSource<ApprovalDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ApprovalPromptViewModel(ApprovalRequest request, DateTimeOffset requestedAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        Request = request;
        RequestedAt = requestedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
        Parameters = FormatParameters(request.ParametersJson);
    }

    public ApprovalRequest Request { get; }

    public string Client => Request.Client;

    public string SessionId => Request.SessionId;

    public string Tool => Request.Tool;

    public string Profile => Request.Profile;

    public string Statement => Request.Statement;

    public string Parameters { get; }

    public bool HasParameters => Parameters.Length > 0;

    public string RequestedAt { get; }

    /// <summary>The request comes from a cloud client through the tunnel (decision 0001, 4.6).</summary>
    public bool IsRemote => Request.Origin == ClientOrigin.Remote;

    /// <summary>How the client reached the app, for the details.</summary>
    public string OriginText => Request.Origin switch
    {
        ClientOrigin.Remote => "Remote client (cloud, through the tunnel)",
        ClientOrigin.Http => "Local HTTP",
        _ => "Bridge (this computer)",
    };

    public string Title => IsRemote
        ? $"Allow a remote client to write to '{Profile}'?"
        : $"Allow a write to '{Profile}'?";

    public string WindowTitle => IsRemote ? "local-mcp: approve a write from a remote client" : "local-mcp: approve a write";

    public const string RemoteNotice =
        "This request comes from a remote client: an agent running in a vendor's cloud, through your tunnel. "
        + "Allow it only if you are using that client right now and expect this change.";

    /// <summary>Completes with the user's answer. Never faults.</summary>
    public Task<ApprovalDecision> Decision => _decision.Task;

    /// <summary>True once answered or expired; the buttons are disabled then.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllowCommand), nameof(DenyCommand))]
    public partial bool IsClosed { get; private set; }

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Allow() => Answer(ApprovalDecision.Allow);

    [RelayCommand(CanExecute = nameof(CanAnswer))]
    public void Deny() => Answer(ApprovalDecision.Deny);

    /// <summary>The server gave up waiting (timeout or cancellation). The decision task stays incomplete.</summary>
    public void Expire() => IsClosed = true;

    private bool CanAnswer() => !IsClosed;

    private void Answer(ApprovalDecision decision)
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _decision.TrySetResult(decision);
    }

    private static string FormatParameters(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(json);
            return node is JsonArray { Count: 0 } ? string.Empty : node?.ToJsonString(Indented) ?? json;
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
