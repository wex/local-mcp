using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Files;

/// <summary>Registers the shared folders store and path resolver (WP 2B).</summary>
internal sealed class FilesModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddSingleton<ISharedFolders, JsonSharedFolders>();
}
