using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>One profile a remote client may be allowed to use.</summary>
internal sealed partial class ProfileChoice : ObservableObject
{
    public ProfileChoice(string name, bool isAllowed, bool exists = true)
    {
        Name = name;
        IsAllowed = isAllowed;
        Exists = exists;
    }

    public string Name { get; }

    /// <summary>False for a name the policy lists but the profile store no longer has.</summary>
    public bool Exists { get; }

    public string DisplayName => Exists ? Name : $"{Name} (no such profile now)";

    [ObservableProperty]
    public partial bool IsAllowed { get; set; }
}

/// <summary>
/// Edits one remote client's <see cref="ClientPolicy"/> (decision 0001, 4.6): allowed
/// profiles, reading shared folders and the result caps. Writes are not offered in v1: the
/// policy it builds is always read-only. Used on the Clients page and in the consent dialog.
/// </summary>
internal sealed partial class ClientPolicyEditorViewModel : ObservableObject
{
    /// <summary>Shown where a remote client is set up: what a cloud client means for the data.</summary>
    public const string DataLeavesNotice =
        "Query results go to the vendor's cloud (Anthropic, OpenAI or Microsoft) and leave this computer. "
        + "Allow only the profiles this client needs; the cloud agent may also browse, send mail or use other connectors.";

    public const string ReadOnlyText = "Read-only. Remote clients cannot write in this version: db_exec and writing scripts are hidden from them.";

    public const string CapsHint = "Empty keeps the profile's own cap. The stricter value wins. Keep the time under 30 seconds: cloud clients and tunnels give up sooner than local ones.";

    public ClientPolicyEditorViewModel(ClientPolicy policy, IEnumerable<string> profileNames)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profileNames);
        var names = profileNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var name in names)
        {
            Profiles.Add(new ProfileChoice(name, policy.AllowsProfile(name)));
        }

        // A profile the policy names but the store no longer has stays visible, so saving
        // does not drop it without the user seeing it.
        foreach (var missing in policy.AllowedProfiles.Where(p => !names.Contains(p, StringComparer.OrdinalIgnoreCase)))
        {
            Profiles.Add(new ProfileChoice(missing, isAllowed: true, exists: false));
        }

        ReadSharedFolders = policy.ReadSharedFolders;
        MaxRowsText = policy.MaxRows?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        MaxBytesText = policy.MaxBytes?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        TimeoutSecondsText = policy.Timeout is { } t ? ((int)Math.Ceiling(t.TotalSeconds)).ToString(CultureInfo.CurrentCulture) : string.Empty;
    }

    public ObservableCollection<ProfileChoice> Profiles { get; } = [];

    public bool HasProfiles => Profiles.Count > 0;

    [ObservableProperty]
    public partial bool ReadSharedFolders { get; set; }

    [ObservableProperty]
    public partial string MaxRowsText { get; set; }

    [ObservableProperty]
    public partial string MaxBytesText { get; set; }

    [ObservableProperty]
    public partial string TimeoutSecondsText { get; set; }

    /// <summary>Builds the policy, or returns null with the reason in <paramref name="error"/>.</summary>
    public ClientPolicy? TryBuild(out string? error)
    {
        error = null;
        if (!TryParse(MaxRowsText, int.MaxValue, "rows", out var rows, ref error)
            || !TryParse(MaxBytesText, long.MaxValue, "bytes", out var bytes, ref error)
            || !TryParse(TimeoutSecondsText, 3600, "seconds", out var seconds, ref error))
        {
            return null;
        }

        return new ClientPolicy
        {
            AllowedProfiles = [.. Profiles.Where(p => p.IsAllowed).Select(p => p.Name)],
            AllowWrites = false,
            ReadSharedFolders = ReadSharedFolders,
            MaxRows = rows is { } r ? (int)r : null,
            MaxBytes = bytes,
            Timeout = seconds is { } s ? TimeSpan.FromSeconds(s) : null,
        };
    }

    private static bool TryParse(string text, long max, string what, out long? value, ref string? error)
    {
        value = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.CurrentCulture, out var parsed) || parsed < 1 || parsed > max)
        {
            error = $"The cap on {what} must be a whole number from 1 to {max.ToString("N0", CultureInfo.CurrentCulture)}, or empty.";
            return false;
        }

        value = parsed;
        return true;
    }
}
