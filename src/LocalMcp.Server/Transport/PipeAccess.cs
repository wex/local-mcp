using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LocalMcp.Server.Transport;

/// <summary>
/// Who may use the pipe (SPEC 4.1). Replaces <see cref="PipeOptions.CurrentUserOnly"/>, which
/// compares the pipe's owner with the token's <em>owner</em>: that is the Administrators group
/// in an elevated process, so an elevated app and a normal bridge (or the reverse) never
/// matched. The rules here use the user's SID, which is the same elevated or not.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Owner: the user's SID. Another account cannot create a pipe owned by it without
/// SeRestorePrivilege, which is what the bridge relies on when it checks the owner.</item>
/// <item>DACL, protected (nothing inherited): read, write and new instances for the user's
/// SID only, and every access denied to the NETWORK logon SID, so the pipe cannot be
/// opened over SMB even with the user's credentials.</item>
/// <item>Each connected client's user is checked by impersonating it at identification
/// level (<see cref="ClientIsCurrentUser"/>) before the handshake is read.</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class PipeAccess
{
    public static SecurityIdentifier CurrentUser =>
        WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current process has no user SID.");

    public static PipeSecurity ForCurrentUser()
    {
        var user = CurrentUser;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return security;
    }

    public static NamedPipeServerStream CreateServer(string pipeName, bool firstInstance) =>
        NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 0,
            outBufferSize: 0,
            ForCurrentUser());

    /// <summary>
    /// Whether the connected client runs as the same user as this process, read from the
    /// client's token by impersonating it (the bridge connects at identification level, which
    /// allows reading its identity but not acting as it). Any failure counts as "no".
    /// </summary>
    public static bool ClientIsCurrentUser(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        SecurityIdentifier? client = null;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                client = identity.User;
            });
        }
#pragma warning disable CA1031 // An unreadable client identity is a refused client, whatever the reason.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }

        return client is not null && client == CurrentUser;
    }
}
