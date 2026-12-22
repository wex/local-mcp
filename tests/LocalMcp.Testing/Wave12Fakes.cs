using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>
/// An <see cref="IProjectStore"/> in memory (PLAN 7j, step 12-0). Without a project it behaves
/// as in an installed copy.
/// </summary>
public sealed class FakeProjectStore : IProjectStore
{
    public FakeProjectStore(ProjectInfo? project = null) => Current = project;

    /// <summary>A store with a project named <paramref name="name"/>.</summary>
    public static FakeProjectStore Named(string name) => new(new ProjectInfo { Id = Guid.NewGuid(), Name = name });

    public ProjectInfo? Current { get; private set; }

    public event EventHandler? Changed;

    public void Rename(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > PortableLayout.MaxNameLength || trimmed.Any(char.IsControl))
        {
            throw new LocalMcpException(ErrorCode.Usage, "A project name has 1 to 100 characters and no control characters.");
        }

        Current = Require() with { Name = trimmed };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MarkOpened(string appVersion)
    {
        Current = Require() with { LastOpenedBy = appVersion };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private ProjectInfo Require() => Current ?? throw new InvalidOperationException("An installed copy has no project.");
}

/// <summary>An <see cref="IFirstUse"/> whose pending summary is set by the test; it records the answer.</summary>
public sealed class FakeFirstUse : IFirstUse
{
    public FirstUseSummary? Pending { get; set; }

    /// <summary>"as-is" or "review" once answered, else null.</summary>
    public string? Answer { get; private set; }

    /// <summary>Thrown by the next answer, to test a failing store.</summary>
    public Exception? FailWith { get; set; }

    public Task<FirstUseSummary?> GetPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Pending);

    public Task UseAsIsAsync(CancellationToken cancellationToken = default) => Record("as-is");

    public Task ReviewFirstAsync(CancellationToken cancellationToken = default) => Record("review");

    private Task Record(string answer)
    {
        if (FailWith is { } failure)
        {
            return Task.FromException(failure);
        }

        Answer = answer;
        Pending = null;
        return Task.CompletedTask;
    }
}

/// <summary>
/// An <see cref="IPortableCopyExporter"/> that writes nothing: it records the requests and
/// answers with <see cref="OnExport"/>.
/// </summary>
public sealed class FakePortableCopyExporter : IPortableCopyExporter
{
    private readonly List<(PortableCopyRequest Request, string Path, bool Overwrite)> _exports = [];

    public string? UnavailableReason { get; set; }

    public PortableCopyEstimate Estimate { get; set; } = new(100, 10, 0, 0);

    public IReadOnlyList<PortableCopyRequest> Estimated => _estimated;

    public IReadOnlyList<(PortableCopyRequest Request, string Path, bool Overwrite)> Exports => _exports;

    /// <summary>Answers an export; the default reports the request's counts and 1,000 bytes.</summary>
    public Func<PortableCopyRequest, string, CancellationToken, Task<PortableCopyResult>> OnExport { get; set; } =
        (request, path, _) => Task.FromResult(new PortableCopyResult(path, 1000)
        {
            Profiles = request.Profiles.Count,
            Apis = request.Apis.Count,
            Scripts = request.Scripts.Count,
            SavedWorkspaces = request.SavedWorkspaces.Count,
            SharedFolders = request.SharedFolders.Count,
            PythonRuntime = request.IncludePythonRuntime,
        });

    private readonly List<PortableCopyRequest> _estimated = [];

    public Task<PortableCopyEstimate> EstimateAsync(PortableCopyRequest request, CancellationToken cancellationToken = default)
    {
        _estimated.Add(request);
        return Task.FromResult(Estimate);
    }

    public Task<PortableCopyResult> ExportAsync(
        PortableCopyRequest request,
        string zipPath,
        bool overwrite,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _exports.Add((request, zipPath, overwrite));
        return OnExport(request, zipPath, cancellationToken);
    }
}
