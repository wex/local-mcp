using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Contracts;

/// <summary>
/// Registration convention that removes shared registration files (PLAN 1). Every work
/// package adds one non-abstract class implementing this interface in a folder it owns;
/// the app discovers all of them by scanning the LocalMcp.* assemblies
/// (<see cref="Runtime.ServiceModules"/>). The class needs a public or internal parameterless
/// constructor.
/// </summary>
/// <example>
/// <code>
/// internal sealed class PostgresModule : IServiceModule
/// {
///     public void Register(IServiceCollection services) =>
///         services.AddSingleton&lt;IDatabaseDriver, PostgresDriver&gt;();
/// }
/// </code>
/// </example>
public interface IServiceModule
{
    void Register(IServiceCollection services);
}
