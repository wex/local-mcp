using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Approval;

/// <summary>Registers the write gate. <see cref="IApprovalService"/> itself comes from the app (WP 1K).</summary>
internal sealed class ApprovalModule : IServiceModule
{
    public void Register(IServiceCollection services) => services.TryAddSingleton<WriteGate>();
}
