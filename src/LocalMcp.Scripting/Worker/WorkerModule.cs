using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Scripting.Worker;

/// <summary>Registers the worker-based <see cref="IScriptRunner"/>, the app's script runner.</summary>
internal sealed class WorkerModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(new WorkerOptions());
        services.TryAddSingleton<IScriptRunner, WorkerScriptRunner>();
    }
}
