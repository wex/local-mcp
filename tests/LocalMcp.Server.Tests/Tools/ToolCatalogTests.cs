using System.ComponentModel;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tests.Tools;

public sealed class ToolCatalogTests
{
    [Fact]
    public void Server_assembly_tools_are_discovered_in_name_order()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var catalog = new ToolCatalog(services);

        Assert.Equal(
            ["api_describe", "api_get", "api_request", "db_describe", "db_exec", "db_query", "db_schema", "db_tables", "graphql", "list_apis", "list_profiles", "list_saved_scripts",
             "list_saved_workspaces", "list_shared_files", "list_shared_folders", "run_js", "run_python", "run_saved_script", "workspace_export", "workspace_import", "workspace_load", "workspace_open", "workspace_query", "workspace_save", "workspace_tables"],
            catalog.Names);
        Assert.All(catalog.Tools, t => Assert.IsType<ToolErrorGuard>(t));
    }

    [Fact]
    public void Instance_tool_classes_are_supported_and_injected_parameters_stay_out_of_the_schema()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ClientSession>();
        services.AddSingleton<CatalogTestDependency>();
        using var provider = services.BuildServiceProvider();

        var catalog = new ToolCatalog(provider, [typeof(ToolCatalogTests).Assembly]);

        var tool = Assert.Single(catalog.Tools);
        Assert.Equal("catalog_test_tool", tool.ProtocolTool.Name);
        var properties = tool.ProtocolTool.InputSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("text", out _));
        Assert.False(properties.TryGetProperty("session", out _));
        Assert.Single(properties.EnumerateObject());
    }
}

internal sealed class CatalogTestDependency;

[McpServerToolType]
internal sealed class CatalogTestTool(CatalogTestDependency dependency)
{
    [McpServerTool(Name = "catalog_test_tool", ReadOnly = true)]
    [Description("Test tool.")]
    public string Run(ClientSession session, [Description("Text.")] string text) =>
        $"{dependency.GetHashCode()} {session.SessionId} {text}";
}
