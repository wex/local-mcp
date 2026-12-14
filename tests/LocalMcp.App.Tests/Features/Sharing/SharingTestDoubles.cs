using System.Globalization;
using LocalMcp.App.Features.Sharing;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Sharing;

/// <summary>Sets the UI culture and the formatting culture, and puts both back.</summary>
internal sealed class CultureScope : IDisposable
{
    private readonly CultureInfo _ui = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _format = CultureInfo.CurrentCulture;

    public CultureScope(string name)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _ui;
        CultureInfo.CurrentCulture = _format;
    }
}

internal sealed class FakeSharingDialogs : ISharingDialogs
{
    public string? SavePath { get; set; }

    public string? OpenPath { get; set; }

    public string? SuggestedName { get; private set; }

    public string? PickSaveFile(string suggestedName)
    {
        SuggestedName = suggestedName;
        return SavePath;
    }

    public string? PickOpenFile() => OpenPath;
}

internal sealed class FakePackages(PackagePreview preview) : IProjectPackageService
{
    public List<(PackageExportRequest Request, string Path)> Exports { get; } = [];

    public List<(Guid Id, PackageImportRequest Request)> Imports { get; } = [];

    public List<Guid> Closed { get; } = [];

    public PackagePreview NextPreview { get; set; } = preview;

    public LocalMcpException? ExportError { get; set; }

    public LocalMcpException? OpenError { get; set; }

    public Task<PackageExportResult> ExportAsync(PackageExportRequest request, string path, CancellationToken cancellationToken = default)
    {
        if (ExportError is { } error)
        {
            throw error;
        }

        Exports.Add((request, path));
        return Task.FromResult(new PackageExportResult(path, 1024, request.SavedWorkspace is null ? 0 : 1, request.Scripts.Count, request.Profiles.Count));
    }

    public Task<PackagePreview> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        OpenError is { } error ? throw error : Task.FromResult(NextPreview);

    public Task<PackageImportResult> ImportAsync(Guid packageId, PackageImportRequest request, CancellationToken cancellationToken = default)
    {
        Imports.Add((packageId, request));
        return Task.FromResult(new PackageImportResult(request.WorkspaceName, request.Scripts.Values.ToList(), request.Profiles.Values.ToList()) { Apis = request.Apis.Values.ToList() });
    }

    public void Close(Guid packageId) => Closed.Add(packageId);
}

/// <summary>API templates as a package's preview carries them (PLAN 7i).</summary>
internal static class SharingApis
{
    public static ApiTemplate Rest(string name, params (string Name, string Value)[] headers) => new(
        name,
        "Customers.",
        ApiKind.Rest,
        "https://api.example.test/v1",
        new ApiAuth { Kind = ApiAuthKind.Bearer },
        ["/customers"],
        [],
        headers.ToDictionary(h => h.Name, h => h.Value),
        [],
        null,
        ApiLimits.Default,
        LoadLimits.Default,
        60);

    public static ApiTemplate GraphQl(string name) => new(
        name,
        string.Empty,
        ApiKind.GraphQl,
        "https://api.example.test/graphql",
        new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" },
        [],
        [],
        new Dictionary<string, string>(),
        [],
        null,
        ApiLimits.Default,
        LoadLimits.Default,
        60);
}
