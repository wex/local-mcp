using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace LocalMcp.Core.Runtime;

/// <summary>
/// Names one Windows account on one computer, for the machine-bound folder of a portable
/// project (PLAN 7j). It is a folder name, not a secret: what is inside is protected with
/// DPAPI, which is what really binds it to the account.
/// </summary>
public static class MachineIdentity
{
    /// <summary>The id of the current account on this computer: 16 lower-case hex characters.</summary>
    public static string Current() => From(CurrentUser(), Environment.MachineName);

    /// <summary>The id for a user (a SID, or a name where there are no SIDs) on a computer. Case is ignored.</summary>
    public static string From(string user, string machine)
    {
        ArgumentException.ThrowIfNullOrEmpty(user);
        ArgumentNullException.ThrowIfNull(machine);
        var text = user.ToUpperInvariant() + "|" + machine.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private static string CurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is { } sid)
            {
                return sid.Value;
            }
        }

        return Environment.UserDomainName + "\\" + Environment.UserName;
    }
}
