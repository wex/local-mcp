using LocalMcp.App.Composition;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Project;

/// <summary>
/// Registers the first-use dialog of a portable project as a start-up step (WP 12F). The
/// feature has no page of its own, so it is an <see cref="IServiceModule"/> rather than a feature.
/// </summary>
internal sealed class ProjectModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IFirstUseDialog, WindowFirstUseDialog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, FirstUseStep>());
    }
}
