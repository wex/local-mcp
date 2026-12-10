using System.Security.Principal;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Worker;

namespace LocalMcp.Scripting.Tests.Worker;

#pragma warning disable CA1416 // Skipped off Windows.

/// <summary>
/// The token the worker gets when the app runs elevated (PLAN 7b, 4D). Runs where the tests
/// run elevated, as on GitHub's Windows runners; every worker test there also goes through
/// this token.
/// </summary>
public sealed class NormalUserTokenTests
{
    [Fact]
    public void An_elevated_app_gives_the_worker_a_token_without_administrator_rights()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && ProcessElevation.IsElevated, "Needs an elevated test process.");

        using var token = WorkerProcess.NormalUserToken();
        using var identity = new WindowsIdentity(token.DangerousGetHandle());

        Assert.Equal(WindowsIdentity.GetCurrent().User, identity.User);
        Assert.False(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
    }
}
