using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.App.Features.Apis;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Sharing;

/// <summary>A script, profile or API source the user can tick for export.</summary>
internal sealed partial class PackageItem(string name, string detail) : ObservableObject
{
    public string Name { get; } = name;

    public string Detail { get; } = detail;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>A saved workspace to export, or none.</summary>
internal sealed record WorkspaceChoice(string? Name, string Label);

/// <summary>A table of an opened package, as the preview lists it.</summary>
internal sealed record PackageTableRow(string Name, string RowsText, string SourcesText);

/// <summary>What kind of item an <see cref="ImportRow"/> is; decides its name rule.</summary>
internal enum ImportKind
{
    Workspace,
    Script,
    Profile,

    /// <summary>An API source (PLAN 7i); shares its names with profiles.</summary>
    Api,
}

/// <summary>Something in an opened package the user can tick for import, with the name it gets here.</summary>
internal sealed partial class ImportRow : ObservableObject
{
    public ImportRow(ImportKind kind, string name, string detail, bool nameTaken, string newName)
    {
        Kind = kind;
        Name = name;
        Detail = detail;
        NameTaken = nameTaken;
        IsSelected = true;
        NewName = newName;
    }

    public ImportKind Kind { get; }

    /// <summary>The name in the package.</summary>
    public string Name { get; }

    public string Detail { get; }

    /// <summary>Something here already has the package's name.</summary>
    public bool NameTaken { get; }

    public string? TakenNote => NameTaken ? T.Get("Sharing.NameTakenNote") : null;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>The name it gets here.</summary>
    [ObservableProperty]
    public partial string NewName { get; set; }

    /// <summary>Why <see cref="NewName"/> cannot be used, or null.</summary>
    [ObservableProperty]
    public partial string? Problem { get; set; }
}

/// <summary>Display texts of the Sharing page.</summary>
internal static class SharingTexts
{
    /// <summary>The longest header value the preview shows in full.</summary>
    internal const int MaxShownHeaderValue = 200;

    public static string Rows(long rows) =>
        rows == 1 ? T.Get("Sharing.OneRow") : T.Format("Sharing.Rows", rows.ToString("N0", CultureInfo.CurrentCulture));

    public static string Kind(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => "PostgreSQL",
        DatabaseKind.MySql => "MySQL/MariaDB",
        DatabaseKind.Sqlite => "SQLite",
        _ => kind.ToString(),
    };

    /// <summary>"PostgreSQL, db.example.com:5432, database crm".</summary>
    public static string Template(ProfileTemplate template)
    {
        var parts = new List<string> { Kind(template.Kind) };
        if (template.Host is { Length: > 0 } host)
        {
            parts.Add(template.Port is { } port ? host + ":" + port.ToString(CultureInfo.InvariantCulture) : host);
        }

        if (template.Database is { Length: > 0 } database)
        {
            parts.Add(T.Format("Sharing.DatabaseDetail", database));
        }

        if (template.Username is { Length: > 0 } user)
        {
            parts.Add(T.Format("Sharing.UserDetail", user));
        }

        return string.Join(", ", parts);
    }

    /// <summary>"REST, https://api.example.com/v1".</summary>
    public static string ApiSummary(ApiKind kind, string baseUrl) => ApiSourceEditorViewModel.KindLabel(kind) + ", " + baseUrl;

    /// <summary>The first line of a description that may have several.</summary>
    public static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end] + " ...";
    }

    /// <summary>
    /// What the preview shows of an API template: kind, base URL and authentication kind, then
    /// the default headers with their values (they may hold a tenant id or similar).
    /// </summary>
    public static string ApiDetail(ApiTemplate template)
    {
        var first = ApiSummary(template.Kind, template.BaseUrl) + ", " + T.Format("Sharing.ApiAuthDetail", ApiSourceEditorViewModel.AuthKindLabel(template.Auth.Kind));
        var headers = template.DefaultHeaders.Count == 0
            ? T.Get("Sharing.ApiNoHeaders")
            : T.Format("Sharing.ApiHeadersDetail", string.Join("; ", template.DefaultHeaders.Select(h => h.Key + ": " + Shorten(h.Value))));
        return first + Environment.NewLine + headers;
    }

    private static string Shorten(string value) =>
        value.Length <= MaxShownHeaderValue ? value : value[..MaxShownHeaderValue] + "...";
}
