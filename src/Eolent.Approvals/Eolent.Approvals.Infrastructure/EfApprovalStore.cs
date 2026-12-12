using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Application;
using Eolent.Approvals.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Approvals.Infrastructure;

/// <summary>The store over the application's context; the data layer's tenant filter decides what exists. Rows added in the current unit of work are visible to the reads (they are tracked).</summary>
public sealed class EfApprovalStore(EolentDbContext context) : IApprovalStore
{
    private DbSet<T> Set<T>()
        where T : class => context.Set<T>();

    /// <inheritdoc />
    public Task<ApprovalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken) => Set<ApprovalRequest>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalRequest?> FindPendingAsync(string marker, CancellationToken cancellationToken) => Set<ApprovalRequest>().SingleOrDefaultAsync(r => r.PendingMarker == marker, cancellationToken);

    /// <inheritdoc />
    public void Add(ApprovalRequest request) => Set<ApprovalRequest>().Add(request);

    /// <inheritdoc />
    public void Add(ApprovalStep approvalStep) => Set<ApprovalStep>().Add(approvalStep);

    /// <inheritdoc />
    public void Add(ApprovalAssignment assignment) => Set<ApprovalAssignment>().Add(assignment);

    /// <inheritdoc />
    public void Add(ApprovalDecision decision) => Set<ApprovalDecision>().Add(decision);

    /// <inheritdoc />
    public void Add(ApprovalDelegation delegation) => Set<ApprovalDelegation>().Add(delegation);

    /// <inheritdoc />
    public void Remove(ApprovalDelegation delegation) => Set<ApprovalDelegation>().Remove(delegation);

    /// <inheritdoc />
    public async Task<List<ApprovalStep>> GetStepsAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await Set<ApprovalStep>().Where(s => s.RequestId == requestId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Set<ApprovalStep>().Local.Where(s => s.RequestId == requestId).OrderBy(static s => s.Index)];
    }

    /// <inheritdoc />
    public async Task<List<ApprovalAssignment>> GetAssignmentsAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await Set<ApprovalAssignment>().Where(a => a.RequestId == requestId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Set<ApprovalAssignment>().Local.Where(a => a.RequestId == requestId)];
    }

    /// <inheritdoc />
    public async Task<List<ApprovalDecision>> GetDecisionsAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await Set<ApprovalDecision>().Where(d => d.RequestId == requestId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Set<ApprovalDecision>().Local.Where(d => d.RequestId == requestId).OrderBy(static d => d.DecidedAt).ThenBy(static d => d.Id)];
    }

    /// <inheritdoc />
    public Task<List<ApprovalRequest>> FindBySubjectAsync(string subjectModule, string entityType, string entityId, CancellationToken cancellationToken)
        => Set<ApprovalRequest>()
            .Where(r => r.SubjectModule == subjectModule && r.SubjectEntityType == entityType && r.SubjectEntityId == entityId)
            .OrderByDescending(static r => r.CreatedAt).ThenByDescending(static r => r.Id)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<RequestPage> ListAsync(RequestFilter filter, int limit, RequestPosition? after, CancellationToken cancellationToken)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(r => r.CreatedAt < at || (r.CreatedAt == at && r.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static r => r.CreatedAt).ThenByDescending(static r => r.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new RequestPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(RequestFilter filter, CancellationToken cancellationToken) => Filter(filter).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<InboxEntry>> GetInboxAsync(Guid principal, DateOnly today, CancellationToken cancellationToken)
    {
        var delegations = await Set<ApprovalDelegation>().AsNoTracking().Where(d => d.DelegateId == principal && d.FromDate <= today && d.ToDate >= today).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = delegations.Select(static d => d.DelegatorId).Append(principal).Distinct().ToList();
        var rows = await (
            from a in Set<ApprovalAssignment>().AsNoTracking()
            join r in Set<ApprovalRequest>().AsNoTracking() on a.RequestId equals r.Id
            join s in Set<ApprovalStep>().AsNoTracking() on new { a.RequestId, Index = a.StepIndex } equals new { s.RequestId, s.Index }
            where people.Contains(a.PrincipalId) && !a.Approved && r.State == RequestStates.Pending && r.CurrentStep == a.StepIndex
            orderby r.CreatedAt, r.Id
            select new { Assignment = a, Request = r, Step = s }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<InboxEntry>();
        foreach (var group in rows.GroupBy(static x => x.Request.Id))
        {
            var own = group.FirstOrDefault(x => x.Assignment.PrincipalId == principal);
            var first = group.First();
            if (own is not null)
            {
                result.Add(new InboxEntry(own.Request, own.Step, null));
                continue;
            }

            var through = group.FirstOrDefault(x => delegations.Any(d => d.DelegatorId == x.Assignment.PrincipalId && d.Covers(today, x.Request.Flow)));
            if (through is not null)
            {
                result.Add(new InboxEntry(through.Request, through.Step, through.Assignment.PrincipalId));
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task<List<ApprovalDelegation>> GetActiveDelegationsToAsync(Guid delegateId, DateOnly today, CancellationToken cancellationToken)
        => Set<ApprovalDelegation>().Where(d => d.DelegateId == delegateId && d.FromDate <= today && d.ToDate >= today).ToListAsync(cancellationToken);

    /// <inheritdoc />
    public Task<List<ApprovalDelegation>> ListDelegationsAsync(Guid? delegator, DateOnly since, CancellationToken cancellationToken)
        => Set<ApprovalDelegation>().AsNoTracking().Where(d => d.ToDate >= since && (delegator == null || d.DelegatorId == delegator)).OrderBy(static d => d.FromDate).ThenBy(static d => d.Id).Take(500).ToListAsync(cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalDelegation?> GetDelegationAsync(Guid id, CancellationToken cancellationToken) => Set<ApprovalDelegation>().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<List<ApprovalStep>> GetDueStepsAsync(DateTimeOffset now, int max, CancellationToken cancellationToken)
        => Set<ApprovalStep>()
            .Where(s => s.State == StepStates.Current
                && ((s.NextReminderAt != null && s.NextReminderAt <= now) || (s.EscalatedAt == null && s.DueAt != null && s.DueAt <= now)))
            .OrderBy(static s => s.DueAt).ThenBy(static s => s.Id)
            .Take(max)
            .ToListAsync(cancellationToken);

    private IQueryable<ApprovalRequest> Filter(RequestFilter f)
    {
        IQueryable<ApprovalRequest> q = Set<ApprovalRequest>();
        if (f.State is { } state)
        {
            q = q.Where(r => r.State == state);
        }

        if (f.Flow is { } flow)
        {
            q = q.Where(r => r.Flow == flow);
        }

        if (f.SubjectModule is { } module)
        {
            q = q.Where(r => r.SubjectModule == module);
        }

        if (f.SubjectEntityType is { } type)
        {
            q = q.Where(r => r.SubjectEntityType == type);
        }

        if (f.SubjectEntityId is { } entityId)
        {
            q = q.Where(r => r.SubjectEntityId == entityId);
        }

        if (f.RequestedBy is { } by)
        {
            q = q.Where(r => r.RequestedBy == by);
        }

        if (f.ParticipantOf is { } person)
        {
            var assignments = Set<ApprovalAssignment>();
            var decisions = Set<ApprovalDecision>();
            var all = q;
            var ids = all.Where(r => r.RequestedBy == person
                    || assignments.Any(a => a.RequestId == r.Id && a.PrincipalId == person)
                    || decisions.Any(d => d.RequestId == r.Id && d.DecidedBy == person))
                .Select(static r => r.Id);
            foreach (var scope in f.ViaDelegations ?? [])
            {
                var delegators = scope.Delegators;
                var flows = scope.Flows;
                var covered = flows is null ? all : all.Where(r => flows.Contains(r.Flow));
                ids = ids.Union(covered.Where(r => assignments.Any(a => a.RequestId == r.Id && delegators.Contains(a.PrincipalId))).Select(static r => r.Id));
            }

            q = q.Where(r => ids.Contains(r.Id));
        }

        return q;
    }
}
