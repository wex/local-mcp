using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>Client tokens in memory, both kinds; validates labels like the real store.</summary>
internal sealed class FakeTokenStore : IClientTokenStore
{
    private readonly List<ClientToken> _tokens = [];

    public event EventHandler? Changed;

    public string? LastValue { get; private set; }

    public Task<IReadOnlyList<ClientToken>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ClientToken>>(_tokens.ToList());

    public Task<NewClientToken> CreateAsync(string label, CancellationToken cancellationToken = default) =>
        CreateAsync(label, ClientTokenKind.Local, cancellationToken);

    public Task<NewClientToken> CreateAsync(string label, ClientTokenKind kind, CancellationToken cancellationToken = default)
    {
        if (ClientTokenLabels.Check(label) is { } problem)
        {
            throw new LocalMcpException(ErrorCode.Usage, problem);
        }

        if (_tokens.Any(t => string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A client named '{label}' already exists.");
        }

        var token = new ClientToken(Guid.NewGuid(), label, DateTimeOffset.UnixEpoch, null, kind);
        _tokens.Add(token);
        LastValue = "lmcp_" + Guid.NewGuid().ToString("N");
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(new NewClientToken(token, LastValue));
    }

    public Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _tokens.RemoveAll(t => t.Id == id);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<ClientToken?> VerifyAsync(string presented, CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientToken?>(null);

    /// <summary>Records a use, as a request through the tunnel would.</summary>
    public void Touch(Guid id, DateTimeOffset at)
    {
        var index = _tokens.FindIndex(t => t.Id == id);
        _tokens[index] = _tokens[index] with { LastUsedAt = at };
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

internal sealed class FakeConfirm : IConfirmationPrompt
{
    public bool Answer { get; set; }

    public int Asked { get; private set; }

    public string? LastTitle { get; private set; }

    public string? LastMessage { get; private set; }

    public bool Confirm(string title, string message)
    {
        Asked++;
        LastTitle = title;
        LastMessage = message;
        return Answer;
    }
}

internal sealed class FakeProbe : IReachabilityProbe
{
    public ReachabilityResult Result { get; set; } = new(ReachabilityOutcome.ReachedApp, "Reached local-mcp through the tunnel.");

    public List<Uri> Checked { get; } = [];

    public Task<ReachabilityResult> CheckAsync(Uri publicBaseUrl, CancellationToken cancellationToken = default)
    {
        Checked.Add(publicBaseUrl);
        return Task.FromResult(Result);
    }
}

internal sealed class FakeNotice : IRemoteAccessNotice
{
    public bool IsAcknowledged { get; set; }

    public void Acknowledge() => IsAcknowledged = true;
}
