using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tests.Tools.Library;

/// <summary>A library whose file cannot be used: every call fails like the JSON store does.</summary>
internal sealed class BrokenScriptLibrary : IScriptLibrary
{
    public const string Message = "The scripts file 'scripts.json' cannot be used: it is not valid JSON. It has been left unchanged; fix or move it, then try again.";

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public Task<IReadOnlyList<SavedScript>> ListAsync(CancellationToken cancellationToken = default) => throw Failure();

    public Task<SavedScript?> FindAsync(string name, CancellationToken cancellationToken = default) => throw Failure();

    public Task SaveAsync(SavedScript script, CancellationToken cancellationToken = default) => throw Failure();

    public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => throw Failure();

    private static LocalMcpException Failure() => new(ErrorCode.Internal, Message);
}
