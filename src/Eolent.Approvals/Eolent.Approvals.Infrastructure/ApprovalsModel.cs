using System;
using Eolent.Approvals.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Approvals.Infrastructure;

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class ApprovalsModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<ApprovalRequest>(e =>
        {
            e.ToTable("approvals_requests");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Flow).HasMaxLength(100).IsRequired();
            e.Property(static x => x.FlowSnapshot).IsRequired();
            e.Property(static x => x.SubjectModule).HasMaxLength(100).IsRequired();
            e.Property(static x => x.SubjectEntityType).HasMaxLength(100).IsRequired();
            e.Property(static x => x.SubjectEntityId).HasMaxLength(128).IsRequired();
            e.Property(static x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(static x => x.Link).HasMaxLength(500);
            e.Property(static x => x.IdempotencyKey).HasMaxLength(255);
            e.Property(static x => x.State).HasMaxLength(20).IsRequired();
            e.Property(static x => x.PendingMarker).HasMaxLength(600).IsRequired();
            e.Property(static x => x.CancelReason).HasMaxLength(100);
            e.HasIndex(static x => new { x.TenantId, x.PendingMarker }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.SubjectModule, x.SubjectEntityType, x.SubjectEntityId });
            e.HasIndex(static x => new { x.TenantId, x.State, x.CreatedAt });
            e.HasIndex(static x => new { x.TenantId, x.RequestedBy, x.CreatedAt });
        });
        modelBuilder.Entity<ApprovalStep>(e =>
        {
            e.ToTable("approvals_steps");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.State).HasMaxLength(20).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.RequestId, x.Index }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.State, x.NextReminderAt });
        });
        modelBuilder.Entity<ApprovalAssignment>(e =>
        {
            e.ToTable("approvals_assignments");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Source).HasMaxLength(20).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.RequestId, x.StepIndex, x.PrincipalId }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.PrincipalId });
        });
        modelBuilder.Entity<ApprovalDecision>(e =>
        {
            e.ToTable("approvals_decisions");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Outcome).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Comment).HasMaxLength(2000);
            e.HasIndex(static x => new { x.TenantId, x.RequestId, x.StepIndex, x.DecidedBy }).IsUnique();
        });
        modelBuilder.Entity<ApprovalDelegation>(e =>
        {
            e.ToTable("approvals_delegations");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Flows).HasMaxLength(1000);
            e.HasIndex(static x => new { x.TenantId, x.DelegateId, x.ToDate });
            e.HasIndex(static x => new { x.TenantId, x.DelegatorId, x.ToDate });
        });
    }
}
