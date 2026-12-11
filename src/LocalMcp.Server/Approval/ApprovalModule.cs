using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Approval;

/// <summary>
/// Registers the write gate, the registry of remote writes that wait for a retry, and the
/// per-session approvals of Python runs (PLAN 7h), which forget a session when it ends.
/// <see cref="IApprovalService"/> itself comes from the app (WP 1K).
/// </summary>
internal sealed class ApprovalModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<PendingWriteApprovals>();
        services.TryAddSingleton<WriteGate>();
        services.TryAddSingleton<SessionApprovals>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISessionObserver, SessionApprovals>(sp => sp.GetRequiredService<SessionApprovals>()));
    }
}
