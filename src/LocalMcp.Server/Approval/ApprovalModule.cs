using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Approval;

/// <summary>
/// Registers the write gate and the registry of remote writes that wait for a retry.
/// <see cref="IApprovalService"/> itself comes from the app (WP 1K).
/// </summary>
internal sealed class ApprovalModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<PendingWriteApprovals>();
        services.TryAddSingleton<WriteGate>();
    }
}
