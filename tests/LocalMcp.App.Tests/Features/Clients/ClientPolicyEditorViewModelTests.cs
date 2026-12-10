using LocalMcp.App.Features.Clients;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class ClientPolicyEditorViewModelTests
{
    [Fact]
    public void The_remote_default_allows_nothing_and_keeps_the_25_second_cap()
    {
        var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, ["shop", "crm"]);

        Assert.Equal(["crm", "shop"], editor.Profiles.Select(p => p.Name));
        Assert.All(editor.Profiles, p => Assert.False(p.IsAllowed));
        Assert.True(editor.HasProfiles);

        var policy = editor.TryBuild(out var error);
        Assert.Null(error);
        Assert.Empty(policy!.AllowedProfiles);
        Assert.False(policy.AllowWrites);
        Assert.False(policy.ReadSharedFolders);
        Assert.Null(policy.MaxRows);
        Assert.Null(policy.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(25), policy.Timeout);
    }

    [Fact]
    public void A_profile_the_policy_names_but_the_store_lacks_stays_visible_and_is_kept()
    {
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowedProfiles = ["Shop", "gone"] }, ["shop"]);

        var shop = editor.Profiles.Single(p => p.Name == "shop");
        Assert.True(shop.IsAllowed);
        var gone = editor.Profiles.Single(p => p.Name == "gone");
        Assert.False(gone.Exists);
        Assert.Contains("no such profile", gone.DisplayName, StringComparison.Ordinal);

        Assert.Equal(["shop", "gone"], editor.TryBuild(out _)!.AllowedProfiles);

        gone.IsAllowed = false;
        Assert.Equal(["shop"], editor.TryBuild(out _)!.AllowedProfiles);
    }

    [Fact]
    public void Writes_are_off_by_default_and_the_switch_is_saved()
    {
        var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, ["shop"]);
        Assert.False(editor.AllowWrites);
        Assert.False(editor.TryBuild(out _)!.AllowWrites);

        editor.AllowWrites = true;

        Assert.True(editor.TryBuild(out _)!.AllowWrites);
    }

    [Fact]
    public void A_stored_policy_with_writes_shows_the_switch_on_and_keeps_it()
    {
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowWrites = true }, []);

        Assert.True(editor.AllowWrites);
        Assert.True(editor.TryBuild(out _)!.AllowWrites);
        Assert.False(editor.HasProfiles);

        editor.AllowWrites = false;
        Assert.False(editor.TryBuild(out _)!.AllowWrites);
    }

    [Fact]
    public void The_writes_warning_says_the_user_must_approve_at_the_desktop_and_the_change_comes_from_the_cloud()
    {
        Assert.Contains("at the desktop", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
        Assert.Contains("vendor's cloud", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);

        using var _ = LocalMcp.App.Tests.Shell.UiCulture.Use("fi-FI");
        Assert.Contains("koneen ääressä", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
        Assert.Contains("palveluntarjoajan pilvessä", ClientPolicyEditorViewModel.WritesWarning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", "", "", "rows")]
    [InlineData("1.5", "", "", "rows")]
    [InlineData("", "-1", "", "bytes")]
    [InlineData("", "", "3601", "seconds")]
    public void Caps_must_be_positive_whole_numbers(string rows, string bytes, string seconds, string expected)
    {
        var editor = new ClientPolicyEditorViewModel(ClientPolicy.RemoteDefault, [])
        {
            MaxRowsText = rows,
            MaxBytesText = bytes,
            TimeoutSecondsText = seconds,
        };

        Assert.Null(editor.TryBuild(out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_caps_keep_the_profile_caps()
    {
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { MaxRows = 10, MaxBytes = 20 }, [])
        {
            MaxRowsText = " ",
            MaxBytesText = string.Empty,
            TimeoutSecondsText = string.Empty,
        };

        var policy = editor.TryBuild(out _)!;
        Assert.Null(policy.MaxRows);
        Assert.Null(policy.MaxBytes);
        Assert.Null(policy.Timeout);
    }
}
