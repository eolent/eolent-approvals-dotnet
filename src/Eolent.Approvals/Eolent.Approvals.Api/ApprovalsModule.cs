using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Application;
using Eolent.Approvals.Contracts;
using Eolent.Approvals.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Approvals.Api;

/// <summary>
/// The Approvals module. Add it with <c>builder.AddModule(new ApprovalsModule())</c> after the identity and settings modules (and the mail module, which is optional: without it no e-mail is sent);
/// the application's context must be given the module's model (<c>IModuleModel</c>), which this registers. Flows are registered by the application with <c>services.AddSingleton(new ApprovalFlow(...))</c>.
/// Map the operations with <c>endpoints.MapEolentApprovals()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class ApprovalsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ApprovalsOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, ApprovalsModel>());
        services.TryAddSingleton(static provider => new FlowRegistry(provider.GetServices<ApprovalFlow>()));
        // A flow that breaks the rules (no steps, more than ten, a duplicate name) stops the application at start, not at the first submit.
        services.AddHostedService<FlowCheck>();
        services.TryAddScoped<IApprovalStore, EfApprovalStore>();
        services.TryAddScoped<ApproverResolver>();
        services.TryAddScoped<ApprovalNotifier>();
        services.TryAddScoped<ApprovalService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IApprovals>(static provider => provider.GetRequiredService<ApprovalService>());
        services.AddEolentJob<RemindersJob>(RemindersJob.Name);
    }
}

/// <summary>Builds the flow registry when the host starts, so an invalid flow fails the start-up.</summary>
internal sealed class FlowCheck(FlowRegistry registry) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = registry;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
