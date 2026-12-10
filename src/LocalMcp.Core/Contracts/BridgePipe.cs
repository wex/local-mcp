// This file is also compiled into LocalMcp.Bridge (linked, as an internal type there), so it
// must stay free of dependencies beyond the base class library and stay AOT safe.

using System.IO.Pipes;
using System.Security.Principal;

namespace LocalMcp.Core.Contracts;

/// <summary>
/// The client end of the app's pipe (SPEC 4.1), as the bridge (and tests) open it. Not
/// <see cref="PipeOptions.CurrentUserOnly"/>: that compares the pipe's owner with the
/// token's owner, which is the Administrators group in an elevated process, so an elevated
/// app and a normal bridge (or the reverse) would never connect. Instead the client checks
/// that the pipe is owned by its own user SID, which the app sets and which another account
/// cannot set without SeRestorePrivilege.
/// </summary>
#if LOCALMCP_BRIDGE
internal static class BridgePipe
#else
public static class BridgePipe
#endif
{
    /// <summary>
    /// A client stream for <paramref name="pipeName"/>, not yet connected. It connects at
    /// identification level: the app can read who the client is, but cannot act as it.
    /// </summary>
    public static NamedPipeClientStream CreateClient(string pipeName) =>
        OperatingSystem.IsWindows()
            ? new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification)
            : new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// Whether a connected pipe is owned by the current user's SID, i.e. was created by the
    /// local-mcp app of this user. Off Windows, <see cref="PipeOptions.CurrentUserOnly"/> has
    /// already checked this. Any failure counts as "no".
    /// </summary>
    public static bool ServerIsCurrentUser(NamedPipeClientStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            var user = WindowsIdentity.GetCurrent().User;
            return user is not null && owner is not null && owner.Equals(user);
        }
#pragma warning disable CA1031 // An unreadable owner is a refused pipe, whatever the reason.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>Connects and checks the owner; null when the pipe is missing, busy or not this user's.</summary>
    public static async Task<NamedPipeClientStream?> TryConnectAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var pipe = CreateClient(pipeName);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        if (!ServerIsCurrentUser(pipe))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new UnauthorizedAccessException($"The pipe '{pipeName}' is not owned by the current user; refusing to talk to it.");
        }

        return pipe;
    }
}
