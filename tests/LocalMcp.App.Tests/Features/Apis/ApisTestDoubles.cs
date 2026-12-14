using System.Text.Json.Nodes;
using LocalMcp.App.Features.Apis;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Apis;

internal static class TestApis
{
    public static ApiSource Rest(string name = "shop-api", ApiAuth? auth = null) => new()
    {
        Name = name,
        Kind = ApiKind.Rest,
        BaseUrl = "https://api.example.com/v1",
        Auth = auth ?? new ApiAuth { Kind = ApiAuthKind.Bearer },
    };

    public static ApiSource GraphQl(string name = "gql") => new()
    {
        Name = name,
        Kind = ApiKind.GraphQl,
        BaseUrl = "https://api.example.com/graphql",
    };
}

/// <summary>The page with in-memory stores and a scripted client.</summary>
internal sealed class ApisPage
{
    public InMemoryApiSourceStore Store { get; } = new();

    public InMemorySecretStore Secrets { get; } = new();

    public FakeApiClient Client { get; } = new();

    /// <summary>The client the page gets: <see cref="Client"/>, with the options of every call recorded.</summary>
    public OptionsRecordingApiClient Recorder => _recorder ??= new OptionsRecordingApiClient(Client);

    public ScriptedConfirmation Confirm { get; } = new();

    private OptionsRecordingApiClient? _recorder;

    public ApisViewModel Create(IApiSourceStore? store = null) => new(store ?? Store, Secrets, Recorder, Confirm);

    /// <summary>A page with <paramref name="source"/> selected and its editor open.</summary>
    public async Task<(ApisViewModel Page, ApiSourceEditorViewModel Editor)> OpenAsync(ApiSource source)
    {
        var vm = Create();
        await vm.LoadAsync();
        vm.SelectedSource = vm.Sources.Single(s => s.Id == source.Id);
        await vm.EditorLoading;
        return (vm, vm.Editor!);
    }
}

internal sealed class ScriptedConfirmation : IConfirmationPrompt
{
    public bool Answer { get; set; } = true;

    public List<(string Title, string Message)> Asked { get; } = [];

    public bool Confirm(string title, string message)
    {
        Asked.Add((title, message));
        return Answer;
    }
}

/// <summary>
/// An <see cref="IApiSourceStore"/> whose members fail as told: an unusable file
/// (<see cref="ErrorCode.Internal"/>) or a validation refusal built in the current UI culture.
/// </summary>
internal sealed class FailingApiSourceStore : IApiSourceStore
{
    private readonly InMemoryApiSourceStore _inner = new();

    public Func<LocalMcpException>? ListError { get; set; }

    public Func<LocalMcpException>? SaveError { get; set; }

    public event EventHandler? Changed { add { } remove { } }

    public Task<IReadOnlyList<ApiSource>> ListAsync(CancellationToken cancellationToken = default) =>
        ListError is { } error ? throw error() : _inner.ListAsync(cancellationToken);

    public Task<ApiSource?> FindAsync(string name, CancellationToken cancellationToken = default) => _inner.FindAsync(name, cancellationToken);

    public Task SaveAsync(ApiSource source, CancellationToken cancellationToken = default) =>
        SaveError is { } error ? throw error() : _inner.SaveAsync(source, cancellationToken);

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) =>
        ListError is { } error ? throw error() : _inner.RemoveAsync(id, cancellationToken);
}

/// <summary>
/// Passes every call to a <see cref="FakeApiClient"/> and records the <see cref="ApiCallOptions"/>
/// each one carried (the shared fake records requests only), for the secret override (PLAN 7i).
/// </summary>
internal sealed class OptionsRecordingApiClient(FakeApiClient inner) : IApiClient
{
    private readonly List<ApiCallOptions> _options = [];

    public IReadOnlyList<ApiCallOptions> Options => _options;

    public ApiOperation Classify(ApiSource source, ApiRequest request) => inner.Classify(source, request);

    public GraphQlOperationType ParseOperation(GraphQlRequest request) => inner.ParseOperation(request);

    public string DisplayUrl(ApiSource source, ApiRequest request) => inner.DisplayUrl(source, request);

    public void Check(ApiSource source, ApiRequest request) => inner.Check(source, request);

    public Task<ApiResponse> SendAsync(ApiSource source, ApiRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        _options.Add(options);
        return inner.SendAsync(source, request, options, cancellationToken);
    }

    public Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken)
    {
        _options.Add(options);
        return inner.GraphQlAsync(source, request, options, cancellationToken);
    }

    public Task<JsonNode> DescribeAsync(ApiSource source, string? detail, ApiCallOptions options, CancellationToken cancellationToken)
    {
        _options.Add(options);
        return inner.DescribeAsync(source, detail, options, cancellationToken);
    }
}
