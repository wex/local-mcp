using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Sessions;

/// <summary>Registers what every transport's sessions share: their tool lists, kept up to date (PLAN 7i).</summary>
internal sealed class SessionsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<SessionToolLists>();
    }
}
