using System.Collections.Concurrent;
using System.Threading.Channels;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Shell.Tray;
using LocalMcp.App.Tests.Features.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class ConsentServiceTests
{
    private readonly FakePresenter _presenter = new();
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("shop"), TestProfiles.Sqlite("crm"));
    private readonly ConsentService _service;

    public ConsentServiceTests()
    {
        _service = new ConsentService(_presenter, new FakeTimeProvider(DateTimeOffset.UnixEpoch), _profiles);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ConsentRequest Request() =>
        new("ChatGPT", "https://chatgpt.com/oauth/client.json", "chatgpt.com", "K7Q-4M2");

    [Fact]
    public async Task The_dialog_shows_the_request_and_approve_returns_the_label_and_the_policy()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        Assert.Equal("ChatGPT", prompt.ClientName);
        Assert.Equal("https://chatgpt.com/oauth/client.json", prompt.ClientId);
        Assert.Equal("chatgpt.com", prompt.RedirectHost);
        Assert.Equal("K7Q-4M2", prompt.Code);
        Assert.Equal("chatgpt", prompt.Label);
        Assert.Contains("ChatGPT", prompt.Title, StringComparison.Ordinal);
        Assert.Equal(["crm", "shop"], prompt.Policy.Profiles.Select(p => p.Name));
        Assert.All(prompt.Policy.Profiles, p => Assert.False(p.IsAllowed));
        Assert.Single(_service.Pending);

        prompt.Label = "my-chatgpt";
        prompt.Policy.Profiles.Single(p => p.Name == "shop").IsAllowed = true;
        prompt.Policy.TimeoutSecondsText = "15";
        prompt.ApproveCommand.Execute(null);

        var decision = await task;
        Assert.True(decision.Approved);
        Assert.Equal("my-chatgpt", decision.Label);
        Assert.Equal(["shop"], decision.Policy!.AllowedProfiles);
        Assert.False(decision.Policy.AllowWrites);
        Assert.False(decision.Policy.ReadSharedFolders);
        Assert.Equal(TimeSpan.FromSeconds(15), decision.Policy.Timeout);
        Assert.Contains(prompt, _presenter.Closed);
        Assert.False(prompt.ApproveCommand.CanExecute(null));
        Assert.Empty(_service.Pending);
    }

    [Fact]
    public async Task An_invalid_label_or_cap_keeps_the_dialog_open_with_the_reason()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        prompt.Label = "Chat GPT";
        prompt.ApproveCommand.Execute(null);
        Assert.Contains("letters", prompt.ErrorMessage, StringComparison.Ordinal);
        Assert.False(prompt.IsClosed);
        Assert.False(task.IsCompleted);

        prompt.Label = "chatgpt";
        prompt.Policy.MaxRowsText = "lots";
        prompt.ApproveCommand.Execute(null);
        Assert.Contains("rows", prompt.ErrorMessage, StringComparison.Ordinal);
        Assert.False(task.IsCompleted);

        prompt.Policy.MaxRowsText = "100";
        prompt.ApproveCommand.Execute(null);
        Assert.Null(prompt.ErrorMessage);
        Assert.Equal(100, (await task).Policy!.MaxRows);
    }

    [Fact]
    public async Task Deny_returns_denied()
    {
        var task = _service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        prompt.DenyCommand.Execute(null);

        Assert.Same(ConsentDecision.Denied, await task);
        Assert.Contains(prompt, _presenter.Closed);
    }

    [Fact]
    public async Task Cancellation_closes_the_dialog_and_throws()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var task = _service.RequestAsync(Request(), cts.Token);
        var prompt = await _presenter.NextShownAsync();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Contains(prompt, _presenter.Closed);
        Assert.True(prompt.IsClosed);
        Assert.False(prompt.ApproveCommand.CanExecute(null));
        Assert.Empty(_service.Pending);
    }

    [Fact]
    public async Task An_already_cancelled_request_shows_nothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.RequestAsync(Request(), new CancellationToken(canceled: true)));
        Assert.Empty(_presenter.Shown);
    }

    [Theory]
    [InlineData("ChatGPT", "chatgpt")]
    [InlineData("Claude for Work", "claude-for-work")]
    [InlineData("  ", "cloud-client")]
    [InlineData("!!!", "cloud-client")]
    [InlineData("Ünïcode App", "n_code-app")]
    public void The_suggested_label_is_valid(string clientName, string expected)
    {
        var label = ConsentPromptViewModel.SuggestLabel(clientName);

        Assert.Equal(expected, label);
        Assert.Null(ClientTokenLabels.Check(label));
    }

    [Fact]
    public void The_app_registers_the_dialog_as_the_consent_service_and_composes_without_remote_stores()
    {
        var paths = AppPaths.ForTemp();
        using var host = AppComposition.BuildHost([], s => s.AddSingleton(paths));

        Assert.IsType<ConsentService>(host.Services.GetRequiredService<IConsentService>());
        Assert.IsType<ShellRemoteAccessPage>(host.Services.GetRequiredService<IRemoteAccessPage>());
        Assert.IsType<FileRemoteAccessNotice>(host.Services.GetRequiredService<IRemoteAccessNotice>());
        Assert.IsType<HttpReachabilityProbe>(host.Services.GetRequiredService<IReachabilityProbe>());
    }

    [Fact]
    public async Task The_dialog_offers_the_api_sources_and_approve_returns_the_allowed_ones()
    {
        var apis = new InMemoryApiSourceStore(TestApis.Rest("crm-api"), TestApis.GraphQl("gql"));
        var service = new ConsentService(_presenter, new FakeTimeProvider(DateTimeOffset.UnixEpoch), _profiles, apis);

        var task = service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        Assert.Equal(["crm-api", "gql"], prompt.Policy.Apis.Select(a => a.Name));
        Assert.All(prompt.Policy.Apis, a => Assert.False(a.IsAllowed));
        Assert.Null(prompt.Policy.ApisProblem);

        prompt.Policy.Apis.Single(a => a.Name == "gql").IsAllowed = true;
        prompt.ApproveCommand.Execute(null);

        var decision = await task;
        Assert.Equal(["gql"], decision.Policy!.AllowedApis);
        Assert.Empty(decision.Policy.AllowedProfiles);
    }

    [Fact]
    public async Task The_dialog_opens_without_apis_when_their_file_is_unusable()
    {
        var apis = new FailingApiSourceStore { ListError = () => new LocalMcpException(ErrorCode.Internal, "api-sources.json cannot be used.") };
        var service = new ConsentService(_presenter, new FakeTimeProvider(DateTimeOffset.UnixEpoch), _profiles, apis);

        var task = service.RequestAsync(Request(), Ct);
        var prompt = await _presenter.NextShownAsync();

        Assert.Empty(prompt.Policy.Apis);
        Assert.Contains("api-sources.json cannot be used.", prompt.Policy.ApisProblem, StringComparison.Ordinal);
        Assert.Equal(["crm", "shop"], prompt.Policy.Profiles.Select(p => p.Name));

        prompt.ApproveCommand.Execute(null);
        Assert.Empty((await task).Policy!.AllowedApis);
    }

    [Fact]
    public void The_data_notice_confirmation_is_remembered()
    {
        var paths = AppPaths.ForTemp();
        Assert.False(new FileRemoteAccessNotice(paths).IsAcknowledged);

        new FileRemoteAccessNotice(paths).Acknowledge();

        Assert.True(new FileRemoteAccessNotice(paths).IsAcknowledged);
    }

    private sealed class FakePresenter : IConsentPresenter
    {
        private readonly ConcurrentQueue<ConsentPromptViewModel> _shown = new();
        private readonly ConcurrentQueue<ConsentPromptViewModel> _closed = new();
        private readonly Channel<ConsentPromptViewModel> _unread = Channel.CreateUnbounded<ConsentPromptViewModel>();

        public ConsentPromptViewModel[] Shown => _shown.ToArray();

        public ConsentPromptViewModel[] Closed => _closed.ToArray();

        public Task ShowAsync(ConsentPromptViewModel prompt)
        {
            _shown.Enqueue(prompt);
            Assert.True(_unread.Writer.TryWrite(prompt));
            return Task.CompletedTask;
        }

        public Task CloseAsync(ConsentPromptViewModel prompt)
        {
            prompt.Expire();
            _closed.Enqueue(prompt);
            return Task.CompletedTask;
        }

        public async Task<ConsentPromptViewModel> NextShownAsync() =>
            await _unread.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
