using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Sessions;

/// <summary>
/// One session's DI scope and its <see cref="ClientSession"/>, from
/// <see cref="McpSessionRunner.OpenSession"/>. Disposing it disposes the session's scoped
/// services.
/// </summary>
internal sealed class SessionScope : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;

    public SessionScope(AsyncServiceScope scope, ClientSession session)
    {
        _scope = scope;
        Session = session;
    }

    public ClientSession Session { get; }

    /// <summary>The session's services; tools resolve <see cref="ClientSession"/> and other scoped services here.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    public ValueTask DisposeAsync() => _scope.DisposeAsync();
}
