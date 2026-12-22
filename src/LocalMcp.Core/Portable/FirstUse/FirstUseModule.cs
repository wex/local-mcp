using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Portable.FirstUse;

/// <summary>Registers <see cref="IFirstUse"/> (WP 12F), asked by the app's first-use dialog before the host starts.</summary>
internal sealed class FirstUseModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IFirstUse, FirstUseService>();
    }
}
