using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Approval;

/// <summary>
/// Registers the windowed <see cref="IApprovalService"/> (WP 1K). Approval has no page of
/// its own, so it is an <see cref="IServiceModule"/> rather than a feature.
/// </summary>
internal sealed class ApprovalModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IApprovalPresenter, WindowApprovalPresenter>();
        services.TryAddSingleton<ApprovalService>();
        services.TryAddSingleton<IApprovalService>(sp => sp.GetRequiredService<ApprovalService>());
    }
}
