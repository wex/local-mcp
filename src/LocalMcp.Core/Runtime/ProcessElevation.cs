using System.Security.Principal;

namespace LocalMcp.Core.Runtime;

/// <summary>Whether this process runs elevated (as administrator under UAC).</summary>
public static class ProcessElevation
{
    /// <summary>
    /// True when the token is in the Administrators group with that group enabled, which under
    /// UAC means "Run as administrator" (a normal admin's token has the group for deny only).
    /// Always false off Windows.
    /// </summary>
    public static bool IsElevated { get; } = Compute();

    private static bool Compute()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
