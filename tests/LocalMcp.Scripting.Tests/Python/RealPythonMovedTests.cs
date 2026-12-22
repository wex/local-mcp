using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Python;
using LocalMcp.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// The real uv and CPython in a data folder that moves, as a portable project's does (PLAN 7j).
/// Opt-in like <see cref="RealPythonTests"/> (<c>LOCALMCP_PYTHON_TESTS=1</c>); it makes an
/// install of its own, because the move would pull the folder from under the other tests.
/// </summary>
public sealed class RealPythonMovedTests
{
    /// <summary>A pure-Python package and one with a compiled module, which names no path of its own.</summary>
    private const string Script = """
        # /// script
        # dependencies = ["six==1.17.0", "markupsafe==3.0.3"]
        # ///
        import sys
        import six
        import markupsafe
        from markupsafe import _speedups
        import localmcp
        localmcp.output({
            "six": six.__version__,
            "escaped": str(markupsafe.escape("<b>")),
            "speedups": _speedups.__file__,
            "executable": sys.executable,
            "base": sys.base_prefix,
        })
        """;

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task A_script_with_packages_runs_after_the_data_folder_moves_and_no_link_is_left()
    {
        Assert.SkipUnless(RealPythonFixture.Enabled, $"Set {RealPythonFixture.OptIn}=1 to download uv and CPython and run real Python.");
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "first place");
        var second = Path.Combine(root, "second place");

        // The bridge's module stays put: in the app it is in the program's folder, not in the data.
        var module = Path.Combine(root, "fake-module");
        FakeBridgeFactory.WriteModule(module);
        var bridges = new FakeBridgeFactory { ModuleDirectory = module };
        var settings = new InMemoryPythonSettings(new PythonSettings { Enabled = true, Timeout = TimeSpan.FromMinutes(5) });
        var request = new PythonRunRequest(Script, [], TimeSpan.FromMinutes(5));
        try
        {
            using (var runtime = Create(settings, Paths(root, first), bridges, PythonEnvironment.SystemProxy))
            {
                await runtime.InstallAsync(ct);
                Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
                RealPythonFixture.Log("after install, in cpython: " + string.Join(", ", Directory.GetFileSystemEntries(runtime.Folders.CPython).Select(Path.GetFileName)));
                Assert.Empty(LinksUnder(runtime.Folders.CPython));
                Assert.Equal(PythonPlace.Of(runtime.Folders, MachineIdentity.Current()), PythonInstallation.Read(runtime.Folders).Place);

                var before = await runtime.RunAsync(request, new FakeScriptHost(), ct);
                Assert.True(before.PackagesInstalled, before.Console);
                Assert.Equal("1.17.0", (string?)before.Output!["six"]);
                Assert.StartsWith(first, (string?)before.Output["speedups"], StringComparison.OrdinalIgnoreCase);

                // A run does not use the minor-version link, and uv does not make it again.
                Assert.Empty(LinksUnder(runtime.Folders.CPython));
            }

            Move(first, second);

            // A proxy that refuses every connection: the packages must come from the cache that moved.
            // It works because uv fetched PyPI's index pages a moment ago and trusts its copies for
            // 10 minutes. After that uv asks PyPI again, so this is not a run on a computer without
            // a network (docs/python-runtime.md, "Without a network").
            using (var runtime = Create(settings, Paths(root, second), bridges, () => new Uri("http://127.0.0.1:9/")))
            {
                var folders = runtime.Folders;
                Assert.StartsWith(second, folders.Root, StringComparison.OrdinalIgnoreCase);
                Assert.True(runtime.Status.State == PythonRuntimeState.Ready, runtime.Status.Problem);
                Assert.Equal(PythonPlace.Of(folders, MachineIdentity.Current()), PythonInstallation.Read(folders).Place);
                Assert.False(Directory.Exists(Path.Combine(folders.Cache, PythonRuntime.EnvironmentsFolder)));

                var after = await runtime.RunAsync(request, new FakeScriptHost(), ct);
                RealPythonFixture.Log($"after the move: {after.ElapsedMs} ms\n{after.Console}");

                Assert.Equal(0, after.ExitCode);
                Assert.False(after.PackagesInstalled, after.Console);
                var output = Assert.IsType<JsonObject>(after.Output);
                Assert.Equal("1.17.0", (string?)output["six"]);
                Assert.Equal("&lt;b&gt;", (string?)output["escaped"]);
                Assert.StartsWith(folders.Cache, (string?)output["speedups"], StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith(folders.Cache, (string?)output["executable"], StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith(folders.CPython, (string?)output["base"], StringComparison.OrdinalIgnoreCase);

                Assert.Empty(LinksUnder(folders.CPython));
                var links = LinksUnder(folders.Root, recursive: true);
                RealPythonFixture.Log("links anywhere under python\\ after the move and a run: " + (links.Length == 0 ? "none" : string.Join(", ", links)));
                Assert.Empty(Directory.GetDirectories(folders.Runs));
            }

            Assert.False(Directory.Exists(first));
        }
        finally
        {
            Delete(root);
        }
    }

    private static AppPaths Paths(string root, string place) => new(Path.Combine(root, "settings"), Path.Combine(place, "project"));

    [SupportedOSPlatform("windows")]
    private static PythonRuntime Create(IPythonSettings settings, AppPaths paths, FakeBridgeFactory bridges, Func<Uri?> proxy) =>
        new(settings, paths, UvDownloader.CreateDefault(), () => bridges, new JobProcessRunner(TimeProvider.System), proxy, NullLogger<PythonRuntime>.Instance);

    /// <summary>Reparse points of any kind, by path relative to <paramref name="folder"/>; a link is never entered.</summary>
    private static string[] LinksUnder(string folder, bool recursive = false)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.None, IgnoreInaccessible = false };
        return [.. new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options)
            .Where(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(entry => Path.GetRelativePath(folder, entry.FullName))];
    }

    /// <summary>A virus scanner may still hold a file of the fresh install for a moment.</summary>
    private static void Move(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void Delete(string root)
    {
        for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }
}
