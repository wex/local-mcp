using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Python;

public sealed class JsonPythonSettingsTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose()
    {
        var root = Path.GetDirectoryName(_paths.SettingsDirectory)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private string FilePath => Path.Combine(_paths.SettingsDirectory, JsonPythonSettings.FileName);

    [Fact]
    public void A_missing_file_means_the_defaults_with_Python_off()
    {
        using var store = new JsonPythonSettings(_paths);

        Assert.Equal(new PythonSettings().Enabled, store.Current.Enabled);
        Assert.False(store.Current.Enabled);
        Assert.Equal(PythonSettings.DefaultTimeout, store.Current.Timeout);
        Assert.Equal(PythonSettings.DefaultMemoryLimitBytes, store.Current.MemoryLimitBytes);
        Assert.Empty(store.Current.AllowedPackages);
        Assert.Null(store.Problem);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Round_trips_and_normalises_package_names()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new JsonPythonSettings(_paths);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        await store.SaveAsync(
            new PythonSettings
            {
                Enabled = true,
                Timeout = TimeSpan.FromMinutes(5),
                MemoryLimitBytes = 2L * 1024 * 1024 * 1024,
                AllowedPackages = ["PySerial", " paho_mqtt ", "Zope.Interface", "pyserial"],
            },
            ct);

        Assert.Equal(1, changed);
        Assert.Equal(["pyserial", "paho-mqtt", "zope-interface"], store.Current.AllowedPackages);

        using var again = new JsonPythonSettings(_paths);
        Assert.True(again.Current.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(5), again.Current.Timeout);
        Assert.Equal(2L * 1024 * 1024 * 1024, again.Current.MemoryLimitBytes);
        Assert.Equal(["pyserial", "paho-mqtt", "zope-interface"], again.Current.AllowedPackages);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(FilePath, ct))!;
        Assert.Equal(1, (int)json["schemaVersion"]!);
        Assert.Empty(Directory.GetFiles(_paths.SettingsDirectory, "*.tmp"));
    }

    [Theory]
    [InlineData(0, PythonSettings.DefaultMemoryLimitBytes, "time limit")]
    [InlineData(31 * 60, PythonSettings.DefaultMemoryLimitBytes, "time limit")]
    [InlineData(60, 1024L * 1024, "memory limit")]
    [InlineData(60, 128L * 1024 * 1024 * 1024, "memory limit")]
    public async Task Invalid_values_are_refused_with_USAGE(int seconds, long memory, string expected)
    {
        using var store = new JsonPythonSettings(_paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(
            new PythonSettings { Timeout = TimeSpan.FromSeconds(seconds), MemoryLimitBytes = memory },
            TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("requests==2.0")]
    [InlineData("-bad")]
    [InlineData("")]
    [InlineData("a b")]
    public async Task Invalid_package_names_are_refused(string name)
    {
        using var store = new JsonPythonSettings(_paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(
            new PythonSettings { AllowedPackages = ["ok", name] },
            TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("not valid package names", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Too_many_packages_are_refused()
    {
        using var store = new JsonPythonSettings(_paths);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(
            new PythonSettings { AllowedPackages = [.. Enumerable.Range(0, PythonSettings.MaxAllowedPackages + 1).Select(i => $"p{i}")] },
            TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{ \"enabled\": true }")] // no schema version
    [InlineData("{ \"schemaVersion\": 99, \"enabled\": true }")]
    [InlineData("{ \"schemaVersion\": 1, \"enabled\": true, \"timeout\": \"02:00:00\" }")]
    [InlineData("{ \"schemaVersion\": 1, \"enabled\": true, \"allowedPackages\": [\"a b\"] }")]
    [InlineData("null")]
    public async Task An_unusable_file_keeps_Python_off_and_is_never_overwritten(string content)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, ct);
        using var store = new JsonPythonSettings(_paths);

        Assert.False(store.Current.Enabled);
        Assert.NotNull(store.Problem);
        Assert.Contains(FilePath, store.Problem, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(new PythonSettings { Enabled = true }, ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, ct));

        // Once the user moves the file away, saving works again.
        File.Delete(FilePath);
        await store.SaveAsync(new PythonSettings { Enabled = true }, ct);
        Assert.True(store.Current.Enabled);
        Assert.Null(store.Problem);
    }

    [Fact]
    public async Task Missing_values_take_the_defaults()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, "{ \"schemaVersion\": 1, \"enabled\": true, \"allowedPackages\": [\"Py_Serial\"] }", ct);
        using var store = new JsonPythonSettings(_paths);

        Assert.True(store.Current.Enabled);
        Assert.Equal(PythonSettings.DefaultTimeout, store.Current.Timeout);
        Assert.Equal(["py-serial"], store.Current.AllowedPackages);
        Assert.Null(store.Problem);
    }
}
