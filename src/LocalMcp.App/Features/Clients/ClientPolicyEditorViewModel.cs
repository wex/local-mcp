using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalMcp.App.Localization;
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

    public string DisplayName => Exists ? Name : T.Format("Clients.NoSuchProfileNow", Name);

    [ObservableProperty]
    public partial bool IsAllowed { get; set; }
}

/// <summary>One API source a remote client may be allowed to use (PLAN 7g).</summary>
internal sealed partial class ApiChoice : ObservableObject
{
    public ApiChoice(string name, bool isAllowed, bool exists = true)
    {
        Name = name;
        IsAllowed = isAllowed;
        Exists = exists;
    }

    public string Name { get; }

    /// <summary>False for a name the policy lists but the API source store no longer has.</summary>
    public bool Exists { get; }

    public string DisplayName => Exists ? Name : T.Format("Clients.NoSuchApiNow", Name);

    [ObservableProperty]
    public partial bool IsAllowed { get; set; }
}

/// <summary>
/// Edits one remote client's <see cref="ClientPolicy"/> (decision 0001, 4.6): allowed
/// profiles and API sources (PLAN 7g), writes, reading shared folders and the result caps. Writes are off by default;
/// when on, each write asks the user at the desktop (PLAN 7e), which <see cref="WritesWarning"/>
/// says. Used on the Clients page and in the consent dialog.
/// </summary>
internal sealed partial class ClientPolicyEditorViewModel : ObservableObject
{
    /// <summary>The policy's allowed APIs while the API sources cannot be listed; null when they are listed.</summary>
    private readonly IReadOnlyList<string>? _keptApis;

    /// <summary>Shown where a remote client is set up: what a cloud client means for the data.</summary>
    public static string DataLeavesNotice => T.Get("Clients.DataLeavesNotice");

    /// <summary>Shown while <see cref="AllowWrites"/> is on: the user must approve at the desktop, and the change is made from the vendor's cloud.</summary>
    public static string WritesWarning => T.Get("Clients.PolicyWritesOnWarning");

    /// <param name="policy">The stored policy, or the remote default for a new client.</param>
    /// <param name="profileNames">The profiles to offer.</param>
    /// <param name="apis">
    /// The API sources to offer (<see cref="ClientPolicyApiNames.LoadAsync"/>); null when there is
    /// no API source store. When they cannot be listed, none are offered, <see cref="ApisProblem"/>
    /// says why, and the policy's allowed APIs are kept as they are.
    /// </param>
    public ClientPolicyEditorViewModel(ClientPolicy policy, IEnumerable<string> profileNames, ClientPolicyApiNames? apis = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(profileNames);
        apis ??= ClientPolicyApiNames.Unavailable;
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

        ApisProblem = apis.Problem;
        if (ApisProblem is null)
        {
            var apiNames = apis.Names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var name in apiNames)
            {
                Apis.Add(new ApiChoice(name, policy.AllowsApi(name)));
            }

            // Like profiles: an API the policy names but the store no longer has stays visible.
            foreach (var missing in policy.AllowedApis.Where(a => !apiNames.Contains(a, StringComparer.OrdinalIgnoreCase)))
            {
                Apis.Add(new ApiChoice(missing, isAllowed: true, exists: false));
            }
        }
        else
        {
            // Not listed, so the user cannot change them: saving keeps them.
            _keptApis = policy.AllowedApis;
        }

        AllowWrites = policy.AllowWrites;
        ReadSharedFolders = policy.ReadSharedFolders;
        MaxRowsText = policy.MaxRows?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        MaxBytesText = policy.MaxBytes?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        TimeoutSecondsText = policy.Timeout is { } t ? ((int)Math.Ceiling(t.TotalSeconds)).ToString(CultureInfo.CurrentCulture) : string.Empty;
    }

    public ObservableCollection<ProfileChoice> Profiles { get; } = [];

    public bool HasProfiles => Profiles.Count > 0;

    /// <summary>The API sources the client may be allowed to use (PLAN 7g); empty when they cannot be listed.</summary>
    public ObservableCollection<ApiChoice> Apis { get; } = [];

    public bool HasApis => Apis.Count > 0;

    /// <summary>Why the API sources cannot be listed (no store, an unusable file), or null.</summary>
    public string? ApisProblem { get; }

    public bool HasApisProblem => ApisProblem is not null;

    /// <summary>The APIs are listed and there are none: "no APIs yet" is shown.</summary>
    public bool ShowNoApisYet => !HasApis && !HasApisProblem;

    /// <summary>"Allow writes (each one asks)": <c>db_exec</c> and writing scripts, each write approved by the user.</summary>
    [ObservableProperty]
    public partial bool AllowWrites { get; set; }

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
        if (!TryParse(MaxRowsText, int.MaxValue, "Clients.CapRowsError", out var rows, ref error)
            || !TryParse(MaxBytesText, long.MaxValue, "Clients.CapBytesError", out var bytes, ref error)
            || !TryParse(TimeoutSecondsText, 3600, "Clients.CapSecondsError", out var seconds, ref error))
        {
            return null;
        }

        return new ClientPolicy
        {
            AllowedProfiles = [.. Profiles.Where(p => p.IsAllowed).Select(p => p.Name)],
            AllowedApis = _keptApis ?? [.. Apis.Where(a => a.IsAllowed).Select(a => a.Name)],
            AllowWrites = AllowWrites,
            ReadSharedFolders = ReadSharedFolders,
            MaxRows = rows is { } r ? (int)r : null,
            MaxBytes = bytes,
            Timeout = seconds is { } s ? TimeSpan.FromSeconds(s) : null,
        };
    }

    // errorKey: the message for an invalid value, with the maximum as {0}.
    private static bool TryParse(string text, long max, string errorKey, out long? value, ref string? error)
    {
        value = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.CurrentCulture, out var parsed) || parsed < 1 || parsed > max)
        {
            error = T.Format(errorKey, max.ToString("N0", CultureInfo.CurrentCulture));
            return false;
        }

        value = parsed;
        return true;
    }
}
