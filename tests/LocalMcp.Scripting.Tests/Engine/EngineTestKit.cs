using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Testing;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>Runs scripts through <see cref="InProcessScriptRunner"/> (the engine on its own big-stack thread).</summary>
internal static class EngineTestKit
{
    /// <summary>Small limits so hostile scripts fail fast.</summary>
    public static ScriptLimits FastLimits { get; } = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxMemoryBytes = 64L * 1024 * 1024,
        MaxAllocatedBytes = 64L * 1024 * 1024,
        MaxRecursionDepth = 64,
        MaxStatements = 5_000_000,
        MaxConsoleBytes = 1024,
        MaxOutputBytes = 4 * 1024,
    };

    public static Task<ScriptResult> RunAsync(
        string source,
        FakeScriptHost? host = null,
        ScriptLimits? limits = null,
        IReadOnlyList<JsonNode?>? args = null) =>
        RunWithTokenAsync(source, TestContext.Current.CancellationToken, host, limits, args);

    public static Task<ScriptResult> RunWithTokenAsync(
        string source,
        CancellationToken cancellationToken,
        FakeScriptHost? host = null,
        ScriptLimits? limits = null,
        IReadOnlyList<JsonNode?>? args = null) =>
        new InProcessScriptRunner().RunAsync(
            new ScriptRequest(source, args ?? [], limits ?? FastLimits),
            host ?? new FakeScriptHost(),
            cancellationToken);

    /// <summary>Runs a script that must fail and returns the error.</summary>
    public static async Task<LocalMcpException> FailAsync(
        string source,
        FakeScriptHost? host = null,
        ScriptLimits? limits = null)
    {
        var e = await Assert.ThrowsAsync<LocalMcpException>(() => RunAsync(source, host, limits));
        return e;
    }

    /// <summary>The output of a script as compact JSON text.</summary>
    public static async Task<string?> OutputAsync(string source, FakeScriptHost? host = null, IReadOnlyList<JsonNode?>? args = null)
    {
        var result = await RunAsync(source, host, args: args);
        return Json(result.Output);
    }

    /// <summary>Compact JSON without escaping quotes and non-ASCII, for readable expectations.</summary>
    public static string? Json(JsonNode? node) => node?.ToJsonString(Relaxed);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static QueryResult Rows(params JsonObject[] rows) =>
        new(
            rows.Length == 0 ? [] : rows[0].Select(p => new ColumnInfo(p.Key, "TEXT")).ToList(),
            rows,
            rows.Length,
            Truncated: false,
            ElapsedMs: 1);
}
