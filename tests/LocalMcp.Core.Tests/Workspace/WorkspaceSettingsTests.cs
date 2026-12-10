using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>The JSON workspace settings store: round trip, validation, unusable files.</summary>
public sealed class WorkspaceSettingsTests : IDisposable
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024 * MiB;

    /// <summary>A computer with 8 GiB and 8 logical processors.</summary>
    private static readonly WorkspaceSettingsRules Rules = new(8 * GiB, 8);

    private readonly AppPaths _paths = AppPaths.ForTemp();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_paths.SettingsDirectory, JsonWorkspaceSettings.FileName);

    private static WorkspaceOptions Custom => new()
    {
        MemoryLimitBytes = 2 * GiB,
        Threads = 3,
        MaxBytesPerWorkspace = 500 * MiB,
        QueryLimits = new QueryLimits(1000, 64 * 1024, TimeSpan.FromSeconds(45)),
        FileTimeout = TimeSpan.FromMinutes(5),
    };

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.SettingsDirectory)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was written.
        }
    }

    [Fact]
    public void Without_a_file_the_defaults_are_current()
    {
        using var store = new JsonWorkspaceSettings(_paths, Rules);

        Assert.Equal(new WorkspaceOptions(), store.Current);
        Assert.Null(store.Problem);
        Assert.Null(store.Adjustment);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Save_round_trips_through_the_file_and_raises_Changed()
    {
        using var store = new JsonWorkspaceSettings(_paths, Rules);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        await store.SaveAsync(Custom, Ct);

        Assert.Equal(1, changed);
        Assert.Equal(Custom, store.Current);
        Assert.Equal(FilePath, store.FilePath);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(FilePath, Ct))!;
        Assert.Equal(1, json["schemaVersion"]!.GetValue<int>());
        Assert.Equal(2 * GiB, json["memoryLimitBytes"]!.GetValue<long>());
        Assert.Equal(1000, json["queryLimits"]!["maxRows"]!.GetValue<int>());

        using var reopened = new JsonWorkspaceSettings(_paths, Rules);
        Assert.Equal(Custom, reopened.Current);
        Assert.Null(reopened.Problem);
        Assert.Empty(Directory.GetFiles(_paths.SettingsDirectory, "*.tmp"));
    }

    [Fact]
    public async Task Missing_values_in_the_file_take_the_defaults()
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, """{ "schemaVersion": 1, "threads": 2, "queryLimits": { "maxRows": 10 } }""", Ct);

        using var store = new JsonWorkspaceSettings(_paths, Rules);

        var expected = new WorkspaceOptions { Threads = 2, QueryLimits = QueryLimits.Default with { MaxRows = 10 } };
        Assert.Equal(expected, store.Current);
        Assert.Null(store.Problem);
    }

    public static TheoryData<string, string> InvalidOptions => new()
    {
        { "memory-low", "memory limit" },
        { "memory-high", "memory limit" },
        { "threads-zero", "Threads" },
        { "threads-high", "Threads" },
        { "cap-low", "size cap" },
        { "rows", "row limit" },
        { "bytes", "size limit" },
        { "timeout", "workspace_query timeout" },
        { "file-timeout", "import and export timeout" },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public async Task Invalid_values_fail_with_USAGE_and_change_nothing(string which, string message)
    {
        using var store = new JsonWorkspaceSettings(_paths, Rules);
        var changed = 0;
        store.Changed += (_, _) => changed++;
        var options = which switch
        {
            "memory-low" => Custom with { MemoryLimitBytes = 63 * MiB },
            "memory-high" => Custom with { MemoryLimitBytes = (8 * GiB) + 1 },
            "threads-zero" => Custom with { Threads = 0 },
            "threads-high" => Custom with { Threads = 9 },
            "cap-low" => Custom with { MaxBytesPerWorkspace = (100 * MiB) - 1 },
            "rows" => Custom with { QueryLimits = Custom.QueryLimits with { MaxRows = 0 } },
            "bytes" => Custom with { QueryLimits = Custom.QueryLimits with { MaxBytes = -1 } },
            "timeout" => Custom with { QueryLimits = Custom.QueryLimits with { Timeout = TimeSpan.Zero } },
            "file-timeout" => Custom with { FileTimeout = TimeSpan.FromSeconds(-1) },
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(options, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, changed);
        Assert.Equal(new WorkspaceOptions(), store.Current);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task The_boundaries_are_valid()
    {
        using var store = new JsonWorkspaceSettings(_paths, Rules);
        var options = new WorkspaceOptions
        {
            MemoryLimitBytes = 64 * MiB,
            Threads = 8,
            MaxBytesPerWorkspace = 100 * MiB,
            QueryLimits = new QueryLimits(1, 1, TimeSpan.FromMilliseconds(1)),
            FileTimeout = TimeSpan.FromMilliseconds(1),
        };

        await store.SaveAsync(options, Ct);
        await store.SaveAsync(options with { MemoryLimitBytes = 8 * GiB, Threads = 1 }, Ct);

        Assert.Equal(8 * GiB, store.Current.MemoryLimitBytes);
    }

    [Fact]
    public void Several_invalid_values_are_all_named()
    {
        var errors = Rules.Check(new WorkspaceOptions { Threads = 0, MaxBytesPerWorkspace = 1 });
        Assert.Equal(2, errors.Count);
    }

    public static TheoryData<string, string> UnusableFiles => new()
    {
        { "{ not json", "is not valid JSON" },
        { "null", "is empty" },
        { """{ "threads": 2 }""", "has no schemaVersion" },
        { """{ "schemaVersion": 2, "threads": 2 }""", "newer version of local-mcp (schema version 2" },
        { """{ "schemaVersion": 1, "threads": 0 }""", "holds invalid values: Threads" },
        { """{ "schemaVersion": 1, "queryLimits": { "maxRows": -5 } }""", "holds invalid values: The workspace_query row limit" },
    };

    [Theory]
    [MemberData(nameof(UnusableFiles))]
    public async Task An_unusable_file_means_defaults_and_is_never_overwritten(string content, string problem)
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, content, Ct);
        using var store = new JsonWorkspaceSettings(_paths, Rules);

        Assert.Equal(new WorkspaceOptions(), store.Current);
        Assert.NotNull(store.Problem);
        Assert.Contains(problem, store.Problem, StringComparison.Ordinal);
        Assert.Contains(FilePath, store.Problem, StringComparison.Ordinal);
        Assert.Contains("defaults are in use", store.Problem, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => store.SaveAsync(Custom, Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("left unchanged", ex.Message, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllTextAsync(FilePath, Ct));
        Assert.Equal(new WorkspaceOptions(), store.Current);
    }

    [Fact]
    public async Task Once_the_unusable_file_is_moved_away_saving_works()
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, """{ "schemaVersion": 99 }""", Ct);
        using var store = new JsonWorkspaceSettings(_paths, Rules);
        Assert.NotNull(store.Problem);

        File.Move(FilePath, FilePath + ".bak");
        await store.SaveAsync(Custom, Ct);

        Assert.Null(store.Problem);
        Assert.Equal(Custom, store.Current);
        Assert.Equal(Custom, new JsonWorkspaceSettings(_paths, Rules).Current);
    }

    [Fact]
    public async Task Values_above_this_computer_are_lowered_and_reported()
    {
        // Written on a bigger computer (settings roam with the profile).
        Directory.CreateDirectory(_paths.SettingsDirectory);
        await File.WriteAllTextAsync(FilePath, $$"""{ "schemaVersion": 1, "memoryLimitBytes": {{32 * GiB}}, "threads": 16, "maxBytesPerWorkspace": {{200 * MiB}} }""", Ct);

        using var store = new JsonWorkspaceSettings(_paths, Rules);

        Assert.Null(store.Problem);
        Assert.Equal(8 * GiB, store.Current.MemoryLimitBytes);
        Assert.Equal(8, store.Current.Threads);
        Assert.Equal(200 * MiB, store.Current.MaxBytesPerWorkspace);
        Assert.Equal("Some stored values were higher than this computer allows and are lowered here: memory limit 8 GiB, threads 8.", store.Adjustment);
    }

    [Fact]
    public void Defaults_fit_a_small_computer()
    {
        var small = new WorkspaceSettingsRules(512 * MiB, 1);
        var defaults = small.Defaults();

        Assert.Equal(512 * MiB, defaults.MemoryLimitBytes);
        Assert.Equal(1, defaults.Threads);
        Assert.Empty(small.Check(defaults));
    }

    [Fact]
    public void This_machine_has_memory_and_processors()
    {
        var rules = WorkspaceSettingsRules.ForThisMachine();
        Assert.True(rules.PhysicalMemoryBytes >= WorkspaceSettingsRules.MinMemoryLimitBytes);
        Assert.Equal(Environment.ProcessorCount, rules.ProcessorCount);
        Assert.Empty(rules.Check(rules.Defaults()));
    }

    [Theory]
    [InlineData(64L * 1024 * 1024, "64 MiB")]
    [InlineData(1024L * 1024 * 1024, "1 GiB")]
    [InlineData(17_000_000_000L, "15.8 GiB")]
    [InlineData(2048L, "2 KiB")]
    [InlineData(10L, "10 bytes")]
    public void Bytes_are_formatted_for_people(long bytes, string expected) =>
        Assert.Equal(expected, WorkspaceSettingsRules.FormatBytes(bytes));
}
