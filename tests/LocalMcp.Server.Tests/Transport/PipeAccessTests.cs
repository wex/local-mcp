using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport;

namespace LocalMcp.Server.Tests.Transport;

#pragma warning disable CA1416 // Every test skips off Windows first.

/// <summary>The pipe's name, ACL and peer checks (PLAN 7b, 4D).</summary>
public sealed class PipeAccessTests
{
    private static string UniqueName() => $"local-mcp-acl-{Guid.NewGuid():N}";

    private static SecurityIdentifier User => WindowsIdentity.GetCurrent().User!;

    [Fact]
    public void The_pipe_name_uses_the_user_sid()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        Assert.Equal($"local-mcp.{User.Value}.v1", WellKnownNames.PipeNameForCurrentUser());
    }

    [Fact]
    public async Task The_pipe_is_owned_by_the_user_allows_only_the_user_and_denies_the_network()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        await using var server = PipeAccess.CreateServer(UniqueName(), firstInstance: true);

        var security = server.GetAccessControl();
        Assert.Equal(User, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var allow = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow);
        Assert.Equal(User, allow.IdentityReference);
        var deny = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), deny.IdentityReference);
        Assert.Equal(PipeAccessRights.FullControl, deny.PipeAccessRights & PipeAccessRights.FullControl);
    }

    [Fact]
    public async Task A_bridge_client_is_recognised_and_recognises_the_server()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var ct = TestContext.Current.CancellationToken;
        var name = UniqueName();
        await using var server = PipeAccess.CreateServer(name, firstInstance: true);
        var accept = server.WaitForConnectionAsync(ct);

        await using var client = BridgePipe.CreateClient(name);
        await client.ConnectAsync(ct);
        await accept;

        Assert.True(PipeAccess.ClientIsCurrentUser(server));
        Assert.True(BridgePipe.ServerIsCurrentUser(client));
    }

    [Fact]
    public async Task An_anonymous_client_is_not_recognised()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var ct = TestContext.Current.CancellationToken;
        var name = UniqueName();
        await using var server = PipeAccess.CreateServer(name, firstInstance: true);
        var accept = server.WaitForConnectionAsync(ct);

        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(ct);
        await accept;

        Assert.False(PipeAccess.ClientIsCurrentUser(server));
    }

    /// <summary>
    /// An elevated process's default owner is the Administrators group. A pipe created the old
    /// way (no explicit owner) is therefore not the user's, and the bridge must refuse it. Runs
    /// where the tests run elevated (GitHub's Windows runners).
    /// </summary>
    [Fact]
    public async Task The_bridge_refuses_a_pipe_the_user_does_not_own()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        using var identity = WindowsIdentity.GetCurrent();
        Assert.SkipUnless(identity.Owner is { } owner && owner != identity.User, "Needs a token whose default owner is not the user (an elevated process).");

        var ct = TestContext.Current.CancellationToken;
        var name = UniqueName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(ct);

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => BridgePipe.TryConnectAsync(name, TimeSpan.FromSeconds(5), ct));
        Assert.Contains("not owned by the current user", ex.Message, StringComparison.Ordinal);
        await accept;
    }
}
