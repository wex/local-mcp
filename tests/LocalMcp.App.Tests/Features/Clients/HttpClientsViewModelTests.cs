using System.Text.Json.Nodes;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class HttpClientsViewModelTests
{
    private readonly FakeSettings _settings = new();
    private readonly FakeTokens _tokens = new();
    private readonly ClientConfigTests.FakeClipboard _clipboard = new();
    private readonly FakeConfirm _confirm = new();

    private HttpClientsViewModel NewViewModel() => new(_settings, _tokens, new HttpTransportStatus(), _clipboard, _confirm);

    [Fact]
    public async Task Shows_the_defaults_off_on_port_47821_and_the_status()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        Assert.False(vm.IsEnabled);
        Assert.Equal("47821", vm.PortText);
        Assert.Equal("30", vm.IdleMinutesText);
        Assert.Equal(HttpTransportState.Off, vm.State);
        Assert.StartsWith("HTTP is off.", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1:47821/mcp", vm.EndpointUrl);
        Assert.False(vm.HasTokens);
        Assert.False(vm.HasNewToken);
    }

    [Fact]
    public async Task Save_turns_HTTP_on_with_the_port_and_rejects_bad_input()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        vm.IsEnabled = true;
        vm.PortText = "abc";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Equal(0, _settings.Saves);

        vm.PortText = "80";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("1024", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, _settings.Saves);

        vm.PortText = "50000";
        vm.IdleMinutesText = "10";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(new HttpTransportOptions { Enabled = true, Port = 50000, IdleTimeout = TimeSpan.FromMinutes(10) }, _settings.Current);
        Assert.Equal("http://127.0.0.1:50000/mcp", vm.EndpointUrl);
        Assert.Contains("http://127.0.0.1:50000/mcp", vm.GenericSnippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_created_token_is_shown_once_copied_and_listed_without_its_value()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        vm.NewTokenLabel = " vscode ";
        await vm.CreateTokenCommand.ExecuteAsync(null);

        Assert.True(vm.HasNewToken);
        Assert.Equal("vscode", vm.NewTokenFor);
        var value = vm.NewTokenValue!;
        Assert.Equal(_tokens.LastValue, value);
        Assert.Equal(string.Empty, vm.NewTokenLabel);
        var row = Assert.Single(vm.Tokens);
        Assert.Equal("vscode", row.Label);
        Assert.Equal("Never", row.LastUsed);

        vm.CopyNewTokenCommand.Execute(null);
        Assert.Equal(value, _clipboard.Text);

        vm.HideNewTokenCommand.Execute(null);
        Assert.False(vm.HasNewToken);
        Assert.Null(vm.NewTokenValue);

        // Nothing else on the page carries the value.
        Assert.DoesNotContain(value, vm.GenericSnippet, StringComparison.Ordinal);
        Assert.Equal("Bearer <token>", (string?)JsonNode.Parse(vm.GenericSnippet)!["mcpServers"]!["local-mcp"]!["headers"]!["Authorization"]);
        Assert.Equal("http", (string?)JsonNode.Parse(vm.GenericSnippet)!["mcpServers"]!["local-mcp"]!["type"]);
    }

    [Fact]
    public async Task An_invalid_name_shows_the_reason_and_creates_nothing()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        vm.NewTokenLabel = "VS Code";
        await vm.CreateTokenCommand.ExecuteAsync(null);

        Assert.True(vm.TokenMessageIsError);
        Assert.Contains("letters", vm.TokenMessage, StringComparison.Ordinal);
        Assert.False(vm.HasNewToken);
        Assert.Empty(vm.Tokens);
    }

    [Fact]
    public async Task Revoke_asks_first_and_removes_the_token()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();
        vm.NewTokenLabel = "agent";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.Tokens);

        _confirm.Answer = false;
        await vm.RevokeCommand.ExecuteAsync(row);
        Assert.Single(vm.Tokens);
        Assert.Contains("agent", _confirm.LastMessage, StringComparison.Ordinal);

        _confirm.Answer = true;
        await vm.RevokeCommand.ExecuteAsync(row);
        Assert.Empty(vm.Tokens);
        Assert.False(vm.HasNewToken);
        Assert.Contains("revoked", vm.TokenMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_store_change_elsewhere_refreshes_the_list()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        await _tokens.CreateAsync("other", TestContext.Current.CancellationToken);

        Assert.Equal("other", Assert.Single(vm.Tokens).Label);
    }

    [Fact]
    public async Task Remote_tokens_are_not_listed_in_the_HTTP_section()
    {
        using var vm = NewViewModel();
        await vm.LoadAsync();

        await _tokens.CreateAsync("claude-ai", ClientTokenKind.Remote, TestContext.Current.CancellationToken);
        await _tokens.CreateAsync("vscode", TestContext.Current.CancellationToken);

        Assert.Equal("vscode", Assert.Single(vm.Tokens).Label);
    }

    private sealed class FakeSettings : IHttpTransportSettings
    {
        public HttpTransportOptions Current { get; private set; } = new();

        public string? Problem => null;

        public int Saves { get; private set; }

        public event EventHandler? Changed;

        public Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default)
        {
            var errors = options.Check();
            if (errors.Count > 0)
            {
                throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
            }

            Saves++;
            Current = options;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTokens : IClientTokenStore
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
    }

    private sealed class FakeConfirm : IConfirmationPrompt
    {
        public bool Answer { get; set; }

        public string? LastMessage { get; private set; }

        public bool Confirm(string title, string message)
        {
            LastMessage = message;
            return Answer;
        }
    }
}
