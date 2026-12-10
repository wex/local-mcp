using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

/// <summary>
/// Finds the MCP tools: every method marked <see cref="McpServerToolAttribute"/> on a type
/// marked <see cref="McpServerToolTypeAttribute"/> in the Server assembly (PLAN 1). Static
/// methods are called directly; for instance methods a new instance of the type is created
/// per call with constructor injection from the session's services.
/// </summary>
/// <remarks>
/// Tool parameters whose type is registered in DI (for example <see cref="Sessions.ClientSession"/>,
/// <see cref="ToolExecutor"/>, <see cref="Core.Contracts.IQueryRunner"/>) are injected from the
/// connection's scope and do not appear in the tool's input schema. The tools are built once
/// and shared by all sessions.
/// </remarks>
internal sealed class ToolCatalog
{
    private readonly Lazy<IReadOnlyList<McpServerTool>> _tools;

    public ToolCatalog(IServiceProvider services)
        : this(services, [typeof(ServerAssembly).Assembly])
    {
    }

    internal ToolCatalog(IServiceProvider services, IReadOnlyList<Assembly> assemblies)
    {
        _tools = new Lazy<IReadOnlyList<McpServerTool>>(() => Discover(services, assemblies));
    }

    public IReadOnlyList<McpServerTool> Tools => _tools.Value;

    public IReadOnlyList<string> Names => Tools.Select(t => t.ProtocolTool.Name).ToList();

    /// <summary>A fresh collection for one session's server options, holding the shared tool instances.</summary>
    /// <param name="include">Which tools (by name) the session gets; all when null.</param>
    public McpServerPrimitiveCollection<McpServerTool> CreateCollection(Func<string, bool>? include = null)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in Tools.Where(t => include is null || include(t.ProtocolTool.Name)))
        {
            collection.Add(tool);
        }

        return collection;
    }

    private static List<McpServerTool> Discover(IServiceProvider services, IReadOnlyList<Assembly> assemblies)
    {
        var tools = new List<McpServerTool>();
        var types = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var type in types)
        {
            var methods = type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
                .OrderBy(m => m.Name, StringComparer.Ordinal);

            foreach (var method in methods)
            {
                var options = new McpServerToolCreateOptions { Services = services };
                var tool = method.IsStatic
                    ? McpServerTool.Create(method, target: null, options)
                    : McpServerTool.Create(method, ctx => ActivatorUtilities.CreateInstance(ctx.Services!, type), options);
                tools.Add(new ToolErrorGuard(tool));
            }
        }

        var duplicate = tools.GroupBy(t => t.ProtocolTool.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Two MCP tools are named '{duplicate.Key}'.");
        }

        return tools.OrderBy(t => t.ProtocolTool.Name, StringComparer.Ordinal).ToList();
    }
}
