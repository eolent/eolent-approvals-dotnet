using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Domain;

namespace Eolent.Approvals.Application;

/// <summary>Where the list of requests continues.</summary>
public sealed record RequestPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>What a list of requests is narrowed to; null means any.</summary>
public sealed record RequestFilter(string? State, string? Flow, string? SubjectModule, string? SubjectEntityType, string? SubjectEntityId, Guid? RequestedBy, Guid? ParticipantOf = null, IReadOnlyList<DelegationScope>? ViaDelegations = null);

/// <summary>The delegators whose assignments an active delegate may see, for the flows the delegation covers (all flows when <see cref="Flows"/> is null).</summary>
public sealed record DelegationScope(IReadOnlyList<string>? Flows, IReadOnlyList<Guid> Delegators);

/// <summary>A page of requests, newest first.</summary>
public sealed record RequestPage(IReadOnlyList<ApprovalRequest> Items, bool HasMore);

/// <summary>A request that waits for a person, with the step that waits.</summary>
/// <param name="Request">The request.</param>
/// <param name="Step">The current step.</param>
/// <param name="OnBehalfOf">The assignee the person may decide for as a delegate, or null when they are the assignee themselves.</param>
public sealed record InboxEntry(ApprovalRequest Request, ApprovalStep Step, Guid? OnBehalfOf);

/// <summary>Reads and writes the module's tables. Methods that return entities return tracked ones where a use case changes them.</summary>
public interface IApprovalStore
{
    /// <summary>One request of the tenant, tracked.</summary>
    Task<ApprovalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The pending request with this marker, or null.</summary>
    Task<ApprovalRequest?> FindPendingAsync(string marker, CancellationToken cancellationToken);

    /// <summary>Adds a request.</summary>
    void Add(ApprovalRequest request);

    /// <summary>Adds a step.</summary>
    void Add(ApprovalStep approvalStep);

    /// <summary>Adds an assignment.</summary>
    void Add(ApprovalAssignment assignment);

    /// <summary>Adds a decision.</summary>
    void Add(ApprovalDecision decision);

    /// <summary>Adds a delegation.</summary>
    void Add(ApprovalDelegation delegation);

    /// <summary>Removes a delegation.</summary>
    void Remove(ApprovalDelegation delegation);

    /// <summary>The steps of the request in order, tracked (including those added in this unit of work).</summary>
    Task<List<ApprovalStep>> GetStepsAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>The assignments of the request, tracked (including those added in this unit of work).</summary>
    Task<List<ApprovalAssignment>> GetAssignmentsAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>The decisions of the request in the order they were made.</summary>
    Task<List<ApprovalDecision>> GetDecisionsAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>The requests of a subject, newest first, tracked.</summary>
    Task<List<ApprovalRequest>> FindBySubjectAsync(string subjectModule, string entityType, string entityId, CancellationToken cancellationToken);

    /// <summary>A page of requests, newest first.</summary>
    Task<RequestPage> ListAsync(RequestFilter filter, int limit, RequestPosition? after, CancellationToken cancellationToken);

    /// <summary>How many requests match.</summary>
    Task<int> CountAsync(RequestFilter filter, CancellationToken cancellationToken);

    /// <summary>The requests whose current step waits for <paramref name="principal"/> (as an assignee who has not decided) or for a delegator whose delegation covers <paramref name="today"/> and the flow.</summary>
    Task<IReadOnlyList<InboxEntry>> GetInboxAsync(Guid principal, DateOnly today, CancellationToken cancellationToken);

    /// <summary>The delegations of the delegate that cover <paramref name="today"/>.</summary>
    Task<List<ApprovalDelegation>> GetActiveDelegationsToAsync(Guid delegateId, DateOnly today, CancellationToken cancellationToken);

    /// <summary>The delegations a person made, or all of them when <paramref name="delegator"/> is null; delegations that ended before <paramref name="since"/> are left out.</summary>
    Task<List<ApprovalDelegation>> ListDelegationsAsync(Guid? delegator, DateOnly since, CancellationToken cancellationToken);

    /// <summary>One delegation of the tenant, tracked.</summary>
    Task<ApprovalDelegation?> GetDelegationAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The current steps whose reminder or escalation is due at <paramref name="now"/>, tracked, oldest first, at most <paramref name="max"/>.</summary>
    Task<List<ApprovalStep>> GetDueStepsAsync(DateTimeOffset now, int max, CancellationToken cancellationToken);
}
