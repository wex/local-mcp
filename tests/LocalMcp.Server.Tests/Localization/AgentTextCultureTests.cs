using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Tests.Policy;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Localization;

/// <summary>Tests that switch the process's culture run alone.</summary>
[CollectionDefinition(nameof(ProcessCulture), DisableParallelization = true)]
public sealed class ProcessCulture;

/// <summary>
/// What agents read stays English whatever the UI language (PLAN 7e): tool calls under
/// <c>fi-FI</c>, through the real server and the real Core services (profiles, workspaces,
/// saved workspaces, scripts, shared folders, client policies), fail on any message with
/// Finnish in it. Server instructions and tool descriptions are checked the same way.
/// </summary>
[Collection(nameof(ProcessCulture))]
public sealed class AgentTextCultureTests
{
    private static readonly Guid RemotePrincipal = Guid.Parse("7d7d7d7d-0000-4000-8000-000000000001");

    [Fact]
    public async Task Tool_errors_stay_English_under_a_Finnish_ui()
    {
        var ct = TestContext.Current.CancellationToken;
        using var finnish = FinnishCulture.Use();
        var paths = AppPaths.ForTemp();
        try
        {
            await using var server = await StartAsync(paths);
            var profiles = server.Services.GetRequiredService<IProfileStore>();
            await profiles.SaveAsync(TestProfiles.Sqlite("local"), ct);
            await profiles.SaveAsync(TestProfiles.Sqlite("hidden"), ct);
            Directory.CreateDirectory(paths.SavedWorkspacesDirectory);
            await File.WriteAllTextAsync(Path.Combine(paths.SavedWorkspacesDirectory, "broken.duckdb"), "not a database", ct);
            await server.Services.GetRequiredService<IClientPolicyStore>().SaveAsync(RemotePrincipal, new ClientPolicy { AllowedProfiles = ["local"], AllowedApis = ["gqlapi"] }, ct);

            // API sources (PLAN 7g) in the real store; nothing listens on port 1, so a call fails to connect.
            var apis = server.Services.GetRequiredService<IApiSourceStore>();
            await apis.SaveAsync(new ApiSource { Name = "shopapi", Kind = ApiKind.Rest, BaseUrl = "http://127.0.0.1:1/api" }, ct);
            await apis.SaveAsync(new ApiSource { Name = "gqlapi", Kind = ApiKind.GraphQl, BaseUrl = "http://127.0.0.1:1/graphql" }, ct);

            var client = await server.ConnectAsync(ct: ct);
            var messages = new List<(string Call, string Text)>();

            async Task Fail(McpClient on, string tool, params (string Name, object? Value)[] args)
            {
                var result = await on.CallToolAsync(tool, Args(args), cancellationToken: ct);
                Assert.True(result.IsError, $"{tool} was expected to fail.");
                var error = Structured(result).GetProperty("error");
                messages.Add(($"{tool} ({error.GetProperty("code").GetString()})", error.GetProperty("message").GetString()!));
            }

            await Fail(client, "db_query", ("profile", "nope"), ("sql", "SELECT 1"));
            await Fail(client, "db_query", ("profile", "local"), ("sql", "SELECT 1; SELECT 2"));
            await Fail(client, "db_query", ("profile", "local"), ("sql", "SELECT * FROM no_such_table"));
            await Fail(client, "db_query", ("profile", "local"));
            await Fail(client, "db_query", ("profile", "local"), ("sql", "SELECT ?"), ("params", "not an array"));
            await Fail(client, "db_exec", ("profile", "local"), ("sql", "CREATE TABLE t (a INTEGER)"));
            await Fail(client, "db_describe", ("profile", "local"), ("table", "no_such_table"));
            await Fail(client, "workspace_query", ("sql", "SELECT * FROM no_such_table"));
            await Fail(client, "workspace_open", ("name", "nope"));
            await Fail(client, "workspace_open", ("name", "broken"));
            await Fail(client, "workspace_save", ("name", "not a valid name!"));
            await Fail(client, "workspace_import", ("path", "nowhere/data.csv"), ("table", "t"));
            await Fail(client, "workspace_export", ("sql", "SELECT 1"), ("path", "nowhere/out.csv"));
            await Fail(client, "list_shared_files", ("path", "nowhere"));
            await Fail(client, "run_saved_script", ("name", "nope"));
            await Fail(client, "api_get", ("api", "nope"), ("path", "v1"));
            await Fail(client, "api_get", ("api", "local"), ("path", "v1"));
            await Fail(client, "api_get", ("api", "shopapi"), ("path", "../admin"));
            await Fail(client, "api_get", ("api", "shopapi"), ("path", "v1/orders"));
            await Fail(client, "api_get", ("api", "shopapi"), ("path", "v1"), ("headers", JsonDocument.Parse("""{"Cookie": "a"}""").RootElement));
            await Fail(client, "api_request", ("api", "shopapi"), ("method", "POST"), ("path", "v1/orders"));
            await Fail(client, "api_describe", ("api", "shopapi"));
            await Fail(client, "graphql", ("api", "gqlapi"), ("query", "subscription { a }"));
            await Fail(client, "graphql", ("api", "gqlapi"), ("query", "query { a "));
            await Fail(client, "graphql", ("api", "gqlapi"), ("query", "mutation { a }"));
            await Fail(client, "workspace_load", ("api", "nope"), ("path", "v1"), ("table", "t"));
            await Fail(client, "workspace_load", ("api", "shopapi"), ("path", "v1"), ("paginate", JsonDocument.Parse("""{"style": "cursor"}""").RootElement), ("table", "t"));
            await Fail(client, "workspace_load", ("profile", "shopapi"), ("sql", "SELECT 1"), ("table", "t"));

            // A saved workspace that cannot be read is listed with a problem, in English.
            var listing = Success(await client.CallToolAsync("list_saved_workspaces", Args(), cancellationToken: ct));
            var broken = listing.GetProperty("workspaces").EnumerateArray().Single(w => w.GetProperty("name").GetString() == "broken");
            messages.Add(("list_saved_workspaces (problem)", broken.GetProperty("problem").GetString()!));

            // A remote client: a profile outside its policy, shared folders and saved workspaces it may not use.
            await using (var remote = await RemoteSession.ConnectAsync(server, RemotePrincipal, "cloud-agent", ct))
            {
                await Fail(remote.Client, "db_query", ("profile", "hidden"), ("sql", "SELECT 1"));
                await Fail(remote.Client, "db_describe", ("profile", "hidden"), ("table", "t"));
                await Fail(remote.Client, "workspace_save", ("path", "exports/out.duckdb"));
                await Fail(remote.Client, "workspace_open", ("name", "broken"));
                await Fail(remote.Client, "api_get", ("api", "shopapi"), ("path", "v1"));
                await Fail(remote.Client, "graphql", ("api", "gqlapi"), ("query", "mutation { a }"));
            }

            // Paused.
            var pause = server.Services.GetRequiredService<IPauseState>();
            pause.Pause();
            await Fail(client, "db_query", ("profile", "local"), ("sql", "SELECT 1"));
            pause.Resume();

            foreach (var (call, text) in messages)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"{call}: {text}");
            }

            AgentText.AssertEnglish(messages);
        }
        finally
        {
            DeleteQuietly(paths);
        }
    }

    [Fact]
    public async Task Run_python_errors_stay_English_under_a_Finnish_ui()
    {
        var ct = TestContext.Current.CancellationToken;
        using var finnish = FinnishCulture.Use();
        var (server, runtime, settings) = await Tools.Python.PythonToolServer.StartAsync(allowedPackages: ["pyserial"]);
        await using var _ = server;
        await server.Library.SaveAsync(new SavedScript { Name = "py", Language = ScriptLanguage.Python, Source = "print(1)", Parameters = [new ScriptParameter("port", "Port.")] }, ct);
        var client = await server.ConnectAsync(ct: ct);
        var messages = new List<(string Call, string Text)>();

        async Task Fail(string tool, params (string Name, object? Value)[] args)
        {
            var result = await client.CallToolAsync(tool, Args(args), cancellationToken: ct);
            Assert.True(result.IsError, $"{tool} was expected to fail.");
            var error = Structured(result).GetProperty("error");
            messages.Add(($"{tool} ({error.GetProperty("code").GetString()})", error.GetProperty("message").GetString()!));
        }

        // The PEP 723 reader and the allow-list (Core's texts), then the prompt's answers.
        await Fail("run_python", ("source", "# /// script\n# dependencies = [\"a\"]\n"));
        await Fail("run_python", ("source", "# /// script\n# dependencies = [\"a\"]\n# ///\n# /// script\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# [tool.uv]\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# name = \"x\"\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# dependencies = [\"pkg @ https://example.com/p.whl\"]\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# dependencies = [\"not a package!\"]\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# requires-python = 3\n# ///\n"));
        await Fail("run_python", ("source", "# /// script\n# dependencies = [\"six\"]\n# ///\n"));
        await Fail("run_python", ("source", "print(1)"), ("timeout_seconds", 0));
        await Fail("run_saved_script", ("name", "py"));

        server.Approvals.Decision = ApprovalDecision.Deny;
        await Fail("run_python", ("source", "print(1)"));
        await Fail("run_saved_script", ("name", "py"), ("args", JsonDocument.Parse("[\"COM3\"]").RootElement));

        server.Approvals.Decision = ApprovalDecision.Allow;
        server.Approvals.Hang = true;
        var waiting = client.CallToolAsync("run_python", Args(("source", "print(2)")), cancellationToken: ct).AsTask();
        await WaitUntilAsync(() => server.Approvals.Requests.Count == 3, ct);
        server.Time.Advance(Server.Approval.WriteGate.ApprovalTimeout);
        var timedOut = Structured(await waiting).GetProperty("error");
        messages.Add(("run_python (timeout)", timedOut.GetProperty("message").GetString()!));
        server.Approvals.Hang = false;

        // Off, then not ready.
        await settings.SaveAsync(settings.Current with { Enabled = false }, ct);
        await Fail("run_python", ("source", "print(1)"));
        await Fail("run_saved_script", ("name", "py"), ("args", JsonDocument.Parse("[\"COM3\"]").RootElement));
        await settings.SaveAsync(settings.Current with { Enabled = true }, ct);
        foreach (var state in new[] { PythonRuntimeState.NotInstalled, PythonRuntimeState.Installing, PythonRuntimeState.Failed, PythonRuntimeState.UpdateNeeded })
        {
            runtime.Status = runtime.Status with { State = state };
            await Fail("run_python", ("source", "print(1)"));
        }

        // Paused.
        server.Pause.Pause();
        await Fail("run_python", ("source", "print(1)"));
        server.Pause.Resume();

        foreach (var (call, text) in messages)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{call}: {text}");
        }

        Assert.Equal(20, messages.Count); // incl. the update-needed refusal (integration 11)
        Assert.Contains(messages, m => m.Text.Contains("PEP 723", StringComparison.Ordinal));
        AgentText.AssertEnglish(messages);
    }

    [Fact]
    public async Task Unusable_settings_files_are_reported_to_agents_in_English()
    {
        var ct = TestContext.Current.CancellationToken;
        using var finnish = FinnishCulture.Use();
        var paths = AppPaths.ForTemp();
        try
        {
            Directory.CreateDirectory(paths.SettingsDirectory);
            foreach (var file in new[] { "profiles.json", "scripts.json", "shared-folders.json", "api-sources.json" })
            {
                await File.WriteAllTextAsync(Path.Combine(paths.SettingsDirectory, file), "{ not json", ct);
            }

            await using var server = await StartAsync(paths);
            var client = await server.ConnectAsync(ct: ct);
            var messages = new List<(string Call, string Text)>();
            foreach (var (tool, args) in new (string, (string, object?)[])[]
            {
                ("list_profiles", []),
                ("db_query", [("profile", "local"), ("sql", "SELECT 1")]),
                ("list_saved_scripts", []),
                ("run_saved_script", [("name", "report")]),
                ("list_shared_folders", []),
                ("list_shared_files", [("path", "exports")]),
                ("list_apis", []),
                ("api_get", [("api", "shop"), ("path", "v1")]),
            })
            {
                var result = await client.CallToolAsync(tool, Args(args), cancellationToken: ct);
                Assert.True(result.IsError, $"{tool} was expected to fail.");
                messages.Add((tool, Structured(result).GetProperty("error").GetProperty("message").GetString()!));
            }

            foreach (var (call, text) in messages)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"{call}: {text}");
            }

            // The store's own message reached the agent (so the check below covers Core's text).
            Assert.Contains(messages, m => m.Text.Contains("The profiles file", StringComparison.Ordinal));
            AgentText.AssertEnglish(messages);
        }
        finally
        {
            DeleteQuietly(paths);
        }
    }

    [Fact]
    public async Task Server_instructions_and_tool_descriptions_stay_English_under_a_Finnish_ui()
    {
        var ct = TestContext.Current.CancellationToken;
        using var finnish = FinnishCulture.Use();
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync(ct: ct);

        var texts = new List<(string Call, string Text)> { ("instructions", client.ServerInstructions ?? string.Empty) };
        foreach (var tool in await client.ListToolsAsync(cancellationToken: ct))
        {
            texts.Add((tool.Name, tool.Description ?? string.Empty));
            texts.Add((tool.Name + " (input schema)", tool.JsonSchema.GetRawText()));
        }

        Assert.False(string.IsNullOrWhiteSpace(client.ServerInstructions));
        Assert.True(texts.Count > 20);
        AgentText.AssertEnglish(texts);
    }

    [Fact]
    public void The_check_finds_Finnish()
    {
        Assert.Throws<Xunit.Sdk.TrueException>(() => AgentText.AssertEnglish([("letters", "Profiilia ei löytynyt.")]));
        var finnishOnly = CoreText.InCulture("Folder.ChooseFolder", CultureInfo.GetCultureInfo("fi-FI"));
        Assert.Throws<Xunit.Sdk.TrueException>(() => AgentText.AssertEnglish([("resource", finnishOnly)]));
        AgentText.AssertEnglish([("english", CoreText.Invariant("Folder.ChooseFolder"))]);
    }

    /// <summary>The test server with the real Core services on <paramref name="paths"/>.</summary>
    private static Task<TestServer> StartAsync(AppPaths paths) =>
        TestServer.StartAsync(configure: services =>
        {
            services.AddSingleton(paths);
            services.AddServiceModules(typeof(CoreText).Assembly);
        });

    private static void DeleteQuietly(AppPaths paths)
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(paths.SettingsDirectory)!, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Checks that text an agent reads is English.</summary>
internal static class AgentText
{
    private static readonly Lazy<List<string>> FinnishOnly = new(ReadFinnishOnly);

    /// <summary>
    /// Fails when a text has the letters ä, ö or å, equals one of Core's Finnish texts, or
    /// contains a Finnish text that differs from its English one (longer ones, so short shared
    /// words do not count).
    /// </summary>
    public static void AssertEnglish(IEnumerable<(string Call, string Text)> texts)
    {
        var problems = new List<string>();
        foreach (var (call, text) in texts)
        {
            if (text.IndexOfAny(['ä', 'ö', 'å', 'Ä', 'Ö', 'Å']) >= 0)
            {
                problems.Add($"{call}: has Finnish letters: {text}");
            }
            else if (FinnishOnly.Value.FirstOrDefault(fi => string.Equals(fi, text, StringComparison.Ordinal) || (fi.Length >= 12 && text.Contains(fi, StringComparison.Ordinal))) is { } match)
            {
                problems.Add($"{call}: has Core's Finnish text '{match}': {text}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Core's Finnish texts that are not the same as the English ones.</summary>
    private static List<string> ReadFinnishOnly()
    {
        var manager = new ResourceManager("LocalMcp.Core.Localization.Strings", typeof(CoreText).Assembly);
        var finnish = manager.GetResourceSet(CultureInfo.GetCultureInfo("fi"), createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException("Core's Finnish resources (fi/LocalMcp.Core.resources.dll) were not found.");
        var result = new List<string>();
        foreach (DictionaryEntry entry in finnish)
        {
            if (entry.Value is string text && text.Length > 0
                && !string.Equals(text, CoreText.InCulture((string)entry.Key, CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                result.Add(text);
            }
        }

        Assert.True(result.Count > 100, "Core's Finnish resources look empty.");
        return result;
    }
}

/// <summary>Runs a block with Finnish as the current and the default culture and UI culture, like the app on a Finnish Windows.</summary>
internal static class FinnishCulture
{
    public static IDisposable Use()
    {
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture, CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
        var finnish = CultureInfo.GetCultureInfo("fi-FI");
        CultureInfo.CurrentCulture = finnish;
        CultureInfo.CurrentUICulture = finnish;
        CultureInfo.DefaultThreadCurrentCulture = finnish;
        CultureInfo.DefaultThreadCurrentUICulture = finnish;
        return new Restore(before);
    }

    private sealed class Restore((CultureInfo Culture, CultureInfo UiCulture, CultureInfo? DefaultCulture, CultureInfo? DefaultUiCulture) before) : IDisposable
    {
        public void Dispose()
        {
            CultureInfo.CurrentCulture = before.Culture;
            CultureInfo.CurrentUICulture = before.UiCulture;
            CultureInfo.DefaultThreadCurrentCulture = before.DefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = before.DefaultUiCulture;
        }
    }
}
