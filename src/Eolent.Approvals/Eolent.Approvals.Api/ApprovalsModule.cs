using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Approvals.Application;
using Eolent.Approvals.Contracts;
using Eolent.Approvals.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Approvals.Api;

/// <summary>
/// The Approvals module. Add it with <c>builder.AddModule(new ApprovalsModule())</c>; the application's context must be given the module's model (<c>IModuleModel</c>), which this registers.
/// Map the operations with <c>endpoints.MapEolentApprovals()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class ApprovalsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, ApprovalRequestModel>());
        services.TryAddScoped<IApprovalRequestStore, EfApprovalRequestStore>();
        services.TryAddScoped<ApprovalRequestService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IApprovalRequestLookup>(static provider => provider.GetRequiredService<ApprovalRequestService>());
    }
}
