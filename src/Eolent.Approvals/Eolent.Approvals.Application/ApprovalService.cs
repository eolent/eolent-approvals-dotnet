using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Contracts;
using Eolent.Approvals.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Approvals.Application;

/// <summary>What a person decides (PRD D1).</summary>
/// <param name="Step">The index of the step the person means (PRD D2).</param>
/// <param name="Outcome"><c>approve</c> or <c>reject</c>.</param>
/// <param name="Comment">Up to 2000 characters; required for <c>reject</c>.</param>
public sealed record DecideRequest(int Step, string Outcome, string? Comment);

/// <summary>The use cases of the module: submit, decide, withdraw, cancel, delegation, and the reminders and escalations of the job.</summary>
public sealed class ApprovalService(
    IApprovalStore store,
    FlowRegistry flows,
    ApproverResolver resolver,
    ApprovalNotifier notifier,
    IPrincipalDirectory directory,
    ISettings settings,
    ITenantContext tenants,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time,
    ApprovalsOptions options,
    IEnumerable<IDecisionPolicy> policies) : IApprovals
{
    /// <summary>The longest comment (PRD D1).</summary>
    public const int MaxComment = 2000;

    private const string Module = "approvals";
    private const string RequestEntity = "ApprovalRequest";

    // ----- submitting

    /// <inheritdoc />
    public async Task<ApprovalRequestView> SubmitAsync(SubmitApproval request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (requestedBy, agent) = Requester();
        var flow = flows.Find(request.Flow) ?? throw EolentException.Of(ApprovalErrors.UnknownFlow, 422, ("flow", request.Flow));
        Validate(request);
        var subject = request.Subject;
        var marker = ApprovalRequest.MarkerFor(flow.Name, subject.Module, subject.EntityType, subject.EntityId);
        if (await store.FindPendingAsync(marker, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            if (request.IdempotencyKey is not null && existing.IdempotencyKey == request.IdempotencyKey)
            {
                return await ViewAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            throw EolentException.Of(ApprovalErrors.AlreadyPending, 409, ("requestId", existing.Id));
        }

        var now = time.GetUtcNow();
        var snapshot = FlowRegistry.Snapshot(flow);
        var entity = new ApprovalRequest
        {
            Id = ids.NewId(),
            Flow = flow.Name,
            FlowVersion = flow.Version,
            FlowSnapshot = FlowRegistry.Write(snapshot),
            SubjectModule = subject.Module,
            SubjectEntityType = subject.EntityType,
            SubjectEntityId = subject.EntityId,
            Title = subject.Title,
            Link = subject.Link,
            DataJson = request.Data is { ValueKind: JsonValueKind.Object } data ? data.GetRawText() : null,
            RequestedBy = requestedBy,
            SubmittedByAgent = agent,
            IdempotencyKey = request.IdempotencyKey,
            State = RequestStates.Pending,
            PendingMarker = marker,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(entity);
        var steps = new List<ApprovalStep>();
        var skipData = request.Data is { ValueKind: JsonValueKind.Object } d ? d : JsonDocument.Parse("{}").RootElement;
        for (var i = 0; i < flow.Steps.Count; i++)
        {
            var step = new ApprovalStep { Id = ids.NewId(), RequestId = entity.Id, Index = i, Name = flow.Steps[i].Name, State = flow.Steps[i].SkipWhen?.Invoke(skipData) == true ? StepStates.Skipped : StepStates.Waiting };
            steps.Add(step);
            store.Add(step);
        }

        audit.RecordAction(Module, RequestEntity, entity.Id.ToString(), "submit");
        var first = steps.FindIndex(static s => s.State == StepStates.Waiting);
        if (first < 0)
        {
            // Every step was skipped: the request is approved at once, with no decision (PRD S3).
            Finish(entity, steps, RequestStates.Approved, now);
            PublishSubmitted(entity, null, 0);
            outbox.Publish(ApprovalEvents.RequestApproved, new RequestApprovedData(entity.Id, entity.Flow, entity.FlowVersion, EventSubject(entity), entity.RequestedBy, now), entity.Id.ToString());
            await notifier.SendAsync(MailKind.Approved, entity, null, 0, 0, [entity.RequestedBy], null, null, cancellationToken).ConfigureAwait(false);
            return await ViewAsync(entity, cancellationToken).ConfigureAwait(false);
        }

        var assignees = await ActivateAsync(entity, steps, snapshot, first, now, cancellationToken).ConfigureAwait(false);
        PublishSubmitted(entity, steps[first], assignees.Count);
        await notifier.SendAsync(MailKind.StepStarted, entity, steps[first].Name, first, 0, assignees, null, steps[first].DueAt, cancellationToken).ConfigureAwait(false);
        return await ViewAsync(entity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Submits and commits (the endpoint's version: a race on the one-pending-request index becomes <c>409 AlreadyPending</c>).</summary>
    public async Task<ApprovalRequestView> SubmitAndCommitAsync(SubmitApproval request, CancellationToken cancellationToken)
    {
        var view = await SubmitAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // The race lost: say which request won when it can be read, and leave the id out rather than invent one.
            Guid? winner = null;
            try
            {
                var subject = request.Subject;
                winner = (await store.FindPendingAsync(ApprovalRequest.MarkerFor(request.Flow, subject.Module, subject.EntityType, subject.EntityId), cancellationToken).ConfigureAwait(false))?.Id;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The context may be unusable after the failed save; the 409 stands without the id.
            }

            throw winner is { } id
                ? EolentException.Of(ApprovalErrors.AlreadyPending, 409, ("requestId", id))
                : EolentException.Of(ApprovalErrors.AlreadyPending, 409);
        }

        return view;
    }

    // ----- deciding

    /// <summary>Records a decision of the calling person and moves the request on (PRD D1 to D8). Commits.</summary>
    public async Task<ApprovalRequestView> DecideAsync(Guid requestId, DecideRequest decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        if (caller.Kind == PrincipalKind.Agent)
        {
            // Only a person decides (ADR 0008, PRD D6), whatever the agent is granted.
            throw EolentException.Of(ApprovalErrors.AgentsCannotDecide, 403);
        }

        if (caller.Kind != PrincipalKind.User)
        {
            throw EolentException.Forbidden();
        }

        var request = await store.GetRequestAsync(requestId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.Forbidden();
        var steps = await store.GetStepsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var assignments = await store.GetAssignmentsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(cancellationToken).ConfigureAwait(false);
        var delegations = await store.GetActiveDelegationsToAsync(caller.Id, today, cancellationToken).ConfigureAwait(false);
        var delegators = delegations.Where(d => d.Covers(today, request.Flow)).Select(static d => d.DelegatorId).ToHashSet();

        var participant = request.RequestedBy == caller.Id
            || assignments.Any(a => a.PrincipalId == caller.Id || delegators.Contains(a.PrincipalId));
        if (!participant)
        {
            throw EolentException.Forbidden();
        }

        if (request.State != RequestStates.Pending || request.CurrentStep is not { } current)
        {
            throw EolentException.Of(ApprovalErrors.NotPending, 409);
        }

        if (decision.Step != current)
        {
            throw EolentException.Of(ApprovalErrors.StepChanged, 409);
        }

        var outcome = decision.Outcome;
        var comment = string.IsNullOrWhiteSpace(decision.Comment) ? null : decision.Comment.Trim();
        var problems = new List<ValidationItem>();
        if (outcome is not ("approve" or "reject"))
        {
            problems.Add(ValidationItem.Invalid("/outcome"));
        }

        if (comment is { Length: > MaxComment })
        {
            problems.Add(new ValidationItem("Eolent.Validation.TooLong", "/comment"));
        }

        if (outcome == "reject" && comment is null)
        {
            problems.Add(ValidationItem.Required("/comment"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        var stepAssignments = assignments.Where(a => a.StepIndex == current).ToList();
        var own = stepAssignments.FirstOrDefault(a => a.PrincipalId == caller.Id);
        ApprovalAssignment? actingFor = null;
        if (own is null)
        {
            actingFor = stepAssignments.FirstOrDefault(a => delegators.Contains(a.PrincipalId) && !a.Approved) ?? stepAssignments.FirstOrDefault(a => delegators.Contains(a.PrincipalId));
            if (actingFor is null)
            {
                throw EolentException.Forbidden();
            }
        }

        if (request.RequestedBy == caller.Id && !await SelfApprovalAllowedAsync(request.Flow, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(ApprovalErrors.OwnRequest, 403);
        }

        var decisions = await store.GetDecisionsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        if (decisions.Any(d => d.StepIndex == current && d.DecidedBy == caller.Id) || (actingFor is not null && actingFor.Approved) || (own is not null && own.Approved))
        {
            throw EolentException.Of(ApprovalErrors.AlreadyDecided, 409);
        }

        var onBehalfOf = actingFor?.PrincipalId;
        var view = await ViewAsync(request, cancellationToken).ConfigureAwait(false);
        foreach (var policy in policies)
        {
            if (await policy.CheckAsync(new DecisionContext(view, current, caller.Id, onBehalfOf, outcome, comment), cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw EolentException.Of(refusal, 403);
            }
        }

        var now = time.GetUtcNow();
        var record = new ApprovalDecision
        {
            Id = ids.NewId(),
            RequestId = request.Id,
            StepIndex = current,
            DecidedBy = caller.Id,
            OnBehalfOf = onBehalfOf,
            Outcome = outcome,
            Comment = comment,
            DecidedAt = now,
        };
        store.Add(record);
        var step = steps[current];
        outbox.Publish(ApprovalEvents.StepDecided, new StepDecidedData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, step.Name, record.Id, caller.Id, onBehalfOf, outcome, comment), request.Id.ToString());
        request.UpdatedAt = now;
        var snapshot = FlowRegistry.Read(request.FlowSnapshot);
        if (outcome == "reject")
        {
            step.State = StepStates.Rejected;
            Finish(request, steps, RequestStates.Rejected, now);
            outbox.Publish(ApprovalEvents.RequestRejected, new RequestRejectedData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, now, step.Name, caller.Id, comment), request.Id.ToString());
            await notifier.SendAsync(MailKind.Rejected, request, step.Name, current, 0, [request.RequestedBy], comment, null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            (actingFor ?? own)!.Approved = true;
            if (StepRules.IsApproved(snapshot.Steps[current].Rule, stepAssignments))
            {
                step.State = StepStates.Approved;
                var next = steps.FindIndex(current + 1, static s => s.State == StepStates.Waiting);
                if (next >= 0)
                {
                    var assignees = await ActivateAsync(request, steps, snapshot, next, now, cancellationToken).ConfigureAwait(false);
                    await notifier.SendAsync(MailKind.StepStarted, request, steps[next].Name, next, 0, assignees, null, steps[next].DueAt, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    Finish(request, steps, RequestStates.Approved, now);
                    outbox.Publish(ApprovalEvents.RequestApproved, new RequestApprovedData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, now), request.Id.ToString());
                    await notifier.SendAsync(MailKind.Approved, request, null, current, 0, [request.RequestedBy], null, null, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Another decision moved the request in the meantime (PRD X2).
            throw EolentException.Of(ApprovalErrors.StepChanged, 409);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(ApprovalErrors.AlreadyDecided, 409);
        }

        return await ViewAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // ----- withdrawing and cancelling

    /// <inheritdoc />
    public async Task WithdrawAsync(Guid requestId, CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var request = await store.GetRequestAsync(requestId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var isRequester = request.RequestedBy == caller.Id || (caller.Kind == PrincipalKind.Agent && caller.OnBehalfOf == request.RequestedBy);
        if (!isRequester)
        {
            throw EolentException.Forbidden();
        }

        if (request.State == RequestStates.Withdrawn)
        {
            return;
        }

        if (request.State != RequestStates.Pending)
        {
            throw EolentException.Of(ApprovalErrors.NotPending, 409);
        }

        var now = time.GetUtcNow();
        var steps = await store.GetStepsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        Finish(request, steps, RequestStates.Withdrawn, now);
        audit.RecordAction(Module, RequestEntity, request.Id.ToString(), "withdraw");
        outbox.Publish(ApprovalEvents.RequestWithdrawn, new RequestWithdrawnData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, caller.Id), request.Id.ToString());
        await notifier.SendAsync(MailKind.Withdrawn, request, null, 0, 0, [request.RequestedBy], null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Withdraws and commits (the endpoint's version).</summary>
    public async Task WithdrawAndCommitAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await WithdrawAsync(requestId, cancellationToken).ConfigureAwait(false);
        await CommitMappedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> CancelAsync(ApprovalSubjectKey subject, string reasonCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (string.IsNullOrEmpty(reasonCode) || reasonCode.Length > 100 || !reasonCode.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/reasonCode")]);
        }

        var now = time.GetUtcNow();
        var cancelled = 0;
        foreach (var request in (await store.FindBySubjectAsync(subject.Module, subject.EntityType, subject.EntityId, cancellationToken).ConfigureAwait(false)).Where(static r => r.State == RequestStates.Pending))
        {
            var steps = await store.GetStepsAsync(request.Id, cancellationToken).ConfigureAwait(false);
            Finish(request, steps, RequestStates.Cancelled, now);
            request.CancelReason = reasonCode;
            audit.RecordAction(Module, RequestEntity, request.Id.ToString(), "cancel");
            outbox.Publish(ApprovalEvents.RequestCancelled, new RequestCancelledData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, reasonCode), request.Id.ToString());
            await notifier.SendAsync(MailKind.Cancelled, request, null, 0, 0, [request.RequestedBy], null, null, cancellationToken).ConfigureAwait(false);
            cancelled++;
        }

        return cancelled;
    }

    // ----- reading

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalRequestView>> GetForSubjectAsync(ApprovalSubjectKey subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var result = new List<ApprovalRequestView>();
        foreach (var request in await store.FindBySubjectAsync(subject.Module, subject.EntityType, subject.EntityId, cancellationToken).ConfigureAwait(false))
        {
            result.Add(await ViewAsync(request, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>One request; <c>403</c> unless the caller is the requester, an assignee of it, a delegate of an assignee, or may read every request.</summary>
    public async Task<ApprovalRequestView> GetAsync(Guid id, bool mayReadAll, CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var request = await store.GetRequestAsync(id, cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            throw mayReadAll ? EolentException.NotFound() : EolentException.Forbidden();
        }

        if (!mayReadAll && !await IsParticipantAsync(request, caller.Id, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }

        return await ViewAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Who sees which requests: with the read permission all of them, otherwise the ones the caller took part in: as the requester, as an assignee of any step, as a person who decided a step, or as the
    /// active delegate of an assignee (PRD: a requester and an assignee also read their own).
    /// </summary>
    private async Task<RequestFilter> VisibleAsync(RequestFilter filter, bool mayReadAll, CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        if (mayReadAll)
        {
            return filter;
        }

        var today = await TodayAsync(cancellationToken).ConfigureAwait(false);
        var delegations = await store.GetActiveDelegationsToAsync(caller.Id, today, cancellationToken).ConfigureAwait(false);

        // One scope per set of flows, so list visibility follows the same flow rule as the inbox and deciding (ApprovalDelegation.Covers).
        var scopes = delegations
            .GroupBy(static d => d.Flows is null ? string.Empty : string.Join(',', d.Flows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)))
            .Select(static g => new DelegationScope(g.Key.Length == 0 ? null : [.. g.Key.Split(',')], [.. g.Select(static d => d.DelegatorId).Distinct()]))
            .ToList();
        return filter with { ParticipantOf = caller.Id, ViaDelegations = scopes };
    }

    /// <summary>A page of requests. Without <paramref name="mayReadAll"/> the requests the caller took part in are listed.</summary>
    public async Task<(IReadOnlyList<ApprovalRequestView> Items, bool HasMore)> ListAsync(RequestFilter filter, bool mayReadAll, int limit, RequestPosition? after, CancellationToken cancellationToken)
    {
        var effective = await VisibleAsync(filter, mayReadAll, cancellationToken).ConfigureAwait(false);
        var page = await store.ListAsync(effective, limit, after, cancellationToken).ConfigureAwait(false);
        var items = new List<ApprovalRequestView>();
        foreach (var request in page.Items)
        {
            items.Add(await ViewAsync(request, cancellationToken).ConfigureAwait(false));
        }

        return (items, page.HasMore);
    }

    /// <summary>How many requests match (same visibility as <see cref="ListAsync"/>).</summary>
    public async Task<int> CountAsync(RequestFilter filter, bool mayReadAll, CancellationToken cancellationToken)
        => await store.CountAsync(await VisibleAsync(filter, mayReadAll, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>"My approvals": the requests that wait for the calling person, directly or as a delegate.</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxAsync(CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var today = await TodayAsync(cancellationToken).ConfigureAwait(false);
        var entries = await store.GetInboxAsync(caller.Id, today, cancellationToken).ConfigureAwait(false);
        return [.. entries.Select(static e => new InboxItem(e.Request.Id, e.Request.Flow, new ApprovalSubject(e.Request.SubjectModule, e.Request.SubjectEntityType, e.Request.SubjectEntityId, e.Request.Title, e.Request.Link), e.Request.RequestedBy, e.Step.Index, e.Step.Name, e.Step.DueAt, e.OnBehalfOf, e.Request.CreatedAt))];
    }

    // ----- delegation

    /// <summary>Makes a delegation from <paramref name="delegator"/> to <paramref name="delegateId"/> (PRD L1).</summary>
    public async Task<ApprovalDelegation> DelegateAsync(Guid delegator, Guid delegateId, DateOnly from, DateOnly to, IReadOnlyList<string>? flowNames, CancellationToken cancellationToken)
    {
        var problems = new List<ValidationItem>();
        if (to < from)
        {
            problems.Add(ValidationItem.Invalid("/to"));
        }

        if (to > from.AddDays(366))
        {
            problems.Add(ValidationItem.Invalid("/to"));
        }

        if (flowNames is { Count: > 0 } && flowNames.Any(f => flows.Find(f) is null))
        {
            problems.Add(ValidationItem.Invalid("/flows"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        if (delegateId == delegator || (await directory.GetContactsAsync([delegateId], cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw EolentException.Of(ApprovalErrors.InvalidDelegation, 422);
        }

        var entity = new ApprovalDelegation
        {
            Id = ids.NewId(),
            DelegatorId = delegator,
            DelegateId = delegateId,
            FromDate = from,
            ToDate = to,
            Flows = flowNames is { Count: > 0 } ? string.Join(',', flowNames.Distinct(StringComparer.Ordinal)) : null,
            CreatedAt = time.GetUtcNow(),
        };
        store.Add(entity);
        await CommitMappedAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    /// <summary>Removes a delegation; the caller must be its delegator or may manage others' (<paramref name="mayManageOthers"/>).</summary>
    public async Task RemoveDelegationAsync(Guid id, bool mayManageOthers, CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var entity = await store.GetDelegationAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (entity.DelegatorId != caller.Id && !mayManageOthers)
        {
            throw EolentException.NotFound();
        }

        store.Remove(entity);
        await CommitMappedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The delegations of <paramref name="delegator"/> (everyone's when null) that have not ended.</summary>
    public async Task<IReadOnlyList<ApprovalDelegation>> ListDelegationsAsync(Guid? delegator, CancellationToken cancellationToken)
        => await store.ListDelegationsAsync(delegator, await TodayAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>The registered flows, for the read-only page.</summary>
    public IReadOnlyCollection<ApprovalFlow> Flows => flows.Current;

    // ----- reminders and escalation (the job)

    /// <summary>
    /// Sends the reminders and adds the fallbacks that are due now (PRD W2 to W5). Each step is handled in a unit of work of its own, so one failure does not hold back the others, and a
    /// second run finds nothing left to do: the e-mails are keyed by request, step and number, and the escalation is marked on the step.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var handled = 0;
        foreach (var step in await store.GetDueStepsAsync(now, options.MaxStepsPerRun, cancellationToken).ConfigureAwait(false))
        {
            var request = await store.GetRequestAsync(step.RequestId, cancellationToken).ConfigureAwait(false);
            if (request is not { State: RequestStates.Pending } || request.CurrentStep != step.Index)
            {
                continue;
            }

            var snapshot = FlowRegistry.Read(request.FlowSnapshot).Steps[step.Index];
            var assignments = (await store.GetAssignmentsAsync(request.Id, cancellationToken).ConfigureAwait(false)).Where(a => a.StepIndex == step.Index).ToList();
            var changed = false;
            if (step.NextReminderAt is { } reminderAt && reminderAt <= now && step.RemindersSent < options.MaxRemindersPerStep)
            {
                var waiting = assignments.Where(static a => !a.Approved).Select(static a => a.PrincipalId).ToList();
                step.RemindersSent++;
                await notifier.SendAsync(MailKind.Reminder, request, step.Name, step.Index, step.RemindersSent, waiting, null, step.DueAt, cancellationToken).ConfigureAwait(false);
                step.NextReminderAt = snapshot.RemindEverySeconds is { } every && step.RemindersSent < options.MaxRemindersPerStep ? now + TimeSpan.FromSeconds(every) : null;
                changed = true;
            }

            if (step.EscalatedAt is null && snapshot.HasEscalation && step.DueAt is { } due && due <= now)
            {
                var fallback = await resolver.ResolveAsync(snapshot.EscalationRoles, snapshot.EscalationNamedUserSettings, cancellationToken).ConfigureAwait(false);
                var existing = assignments.Select(static a => a.PrincipalId).ToHashSet();
                var added = fallback.Where(id => !existing.Contains(id)).ToList();
                foreach (var id in added)
                {
                    store.Add(new ApprovalAssignment { Id = ids.NewId(), RequestId = request.Id, StepIndex = step.Index, PrincipalId = id, Source = AssigneeSources.Fallback });
                }

                step.EscalatedAt = now;
                audit.RecordAction(Module, RequestEntity, request.Id.ToString(), "escalate");
                outbox.Publish(ApprovalEvents.StepEscalated, new StepEscalatedData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, step.Name, due, added.Count), request.Id.ToString());
                await notifier.SendAsync(MailKind.Escalated, request, step.Name, step.Index, 0, added, null, due, cancellationToken).ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                request.UpdatedAt = now;
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                handled++;
            }
        }

        return handled;
    }

    // ----- helpers

    private (Guid RequestedBy, Guid? Agent) Requester()
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        return caller.Kind switch
        {
            PrincipalKind.User => (caller.Id, null),
            PrincipalKind.Agent when caller.OnBehalfOf is { } user => (user, caller.Id),
            _ => throw EolentException.Forbidden(),
        };
    }

    private void Validate(SubmitApproval request)
    {
        var problems = new List<ValidationItem>();
        var subject = request.Subject;
        if (subject is null)
        {
            throw new EolentValidationException([ValidationItem.Required("/subject")]);
        }

        static bool Bad(string? text, int max) => string.IsNullOrWhiteSpace(text) || text.Length > max;
        if (Bad(subject.Module, 100))
        {
            problems.Add(ValidationItem.Invalid("/subject/module"));
        }

        if (Bad(subject.EntityType, 100))
        {
            problems.Add(ValidationItem.Invalid("/subject/entityType"));
        }

        if (Bad(subject.EntityId, 128))
        {
            problems.Add(ValidationItem.Invalid("/subject/entityId"));
        }

        if (Bad(subject.Title, 200))
        {
            problems.Add(ValidationItem.Invalid("/subject/title"));
        }

        if (subject.Link is { Length: > 500 })
        {
            problems.Add(ValidationItem.Invalid("/subject/link"));
        }

        if (request.IdempotencyKey is { Length: > 255 })
        {
            problems.Add(ValidationItem.Invalid("/idempotencyKey"));
        }

        if (request.Data is { } data && (data.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(data.GetRawText()) > options.MaxDataBytes))
        {
            problems.Add(ValidationItem.Invalid("/data"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }
    }

    // Makes step <index> current: resolves and stores its approvers now (PRD S4), sets the deadline and the first reminder.
    private async Task<IReadOnlyList<Guid>> ActivateAsync(ApprovalRequest request, List<ApprovalStep> steps, FlowSnapshot snapshot, int index, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var definition = snapshot.Steps[index];
        var step = steps[index];
        var approvers = await resolver.ResolveAsync(definition.Roles, definition.NamedUserSettings, cancellationToken).ConfigureAwait(false);
        if (approvers.Count == 0)
        {
            throw EolentException.Of(ApprovalErrors.NoApprover, 422, ("step", step.Name));
        }

        var zone = Deadlines.Zone(await settings.GetAsync<string>(ApprovalsSettings.TimeZone, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false));
        step.State = StepStates.Current;
        step.StartedAt = now;
        step.DueAt = Deadlines.DueAt(now, definition.DeadlineWorkingDays, definition.Calendar, zone);
        step.NextReminderAt = step.DueAt is { } due && definition.RemindBeforeSeconds is { } before ? due - TimeSpan.FromSeconds(before) : null;
        request.CurrentStep = index;
        foreach (var id in approvers)
        {
            store.Add(new ApprovalAssignment { Id = ids.NewId(), RequestId = request.Id, StepIndex = index, PrincipalId = id, Source = AssigneeSources.Approver });
        }

        return approvers;
    }

    private static void Finish(ApprovalRequest request, List<ApprovalStep> steps, string state, DateTimeOffset now)
    {
        request.State = state;
        request.DecidedAt = now;
        request.UpdatedAt = now;
        request.CurrentStep = null;
        request.PendingMarker = ApprovalRequest.FinalMarker(request.Id);
        foreach (var step in steps.Where(static s => s.State is StepStates.Current or StepStates.Waiting))
        {
            step.State = StepStates.Cancelled;
            step.NextReminderAt = null;
        }
    }

    private void PublishSubmitted(ApprovalRequest request, ApprovalStep? current, int assigneeCount)
        => outbox.Publish(ApprovalEvents.RequestSubmitted, new RequestSubmittedData(request.Id, request.Flow, request.FlowVersion, EventSubject(request), request.RequestedBy, current?.Name, current?.Index, assigneeCount), request.Id.ToString());

    private static ApprovalEventSubject EventSubject(ApprovalRequest r) => new(r.SubjectModule, r.SubjectEntityType, r.SubjectEntityId, r.Title, r.Link);

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        var zone = Deadlines.Zone(await settings.GetAsync<string>(ApprovalsSettings.TimeZone, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false));
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
    }

    private async Task<bool> SelfApprovalAllowedAsync(string flow, CancellationToken cancellationToken)
    {
        var list = await settings.GetAsync<string>(ApprovalsSettings.AllowSelfApproval, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        return list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(flow, StringComparer.Ordinal);
    }

    private async Task<bool> IsParticipantAsync(ApprovalRequest request, Guid person, CancellationToken cancellationToken)
    {
        if (request.RequestedBy == person)
        {
            return true;
        }

        var assignments = await store.GetAssignmentsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        if (assignments.Any(a => a.PrincipalId == person) || (await store.GetDecisionsAsync(request.Id, cancellationToken).ConfigureAwait(false)).Any(d => d.DecidedBy == person))
        {
            return true;
        }

        var today = await TodayAsync(cancellationToken).ConfigureAwait(false);
        var delegators = (await store.GetActiveDelegationsToAsync(person, today, cancellationToken).ConfigureAwait(false)).Where(d => d.Covers(today, request.Flow)).Select(static d => d.DelegatorId).ToHashSet();
        return assignments.Any(a => delegators.Contains(a.PrincipalId));
    }

    private async Task CommitMappedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            throw EolentException.Of(ApprovalErrors.StepChanged, 409);
        }
    }

    private async Task<ApprovalRequestView> ViewAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        var steps = await store.GetStepsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var assignments = await store.GetAssignmentsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var decisions = await store.GetDecisionsAsync(request.Id, cancellationToken).ConfigureAwait(false);
        var rules = FlowRegistry.Read(request.FlowSnapshot).Steps;
        return new ApprovalRequestView(
            request.Id,
            request.Flow,
            request.FlowVersion,
            new ApprovalSubject(request.SubjectModule, request.SubjectEntityType, request.SubjectEntityId, request.Title, request.Link),
            request.State switch
            {
                RequestStates.Approved => ApprovalState.Approved,
                RequestStates.Rejected => ApprovalState.Rejected,
                RequestStates.Withdrawn => ApprovalState.Withdrawn,
                RequestStates.Cancelled => ApprovalState.Cancelled,
                _ => ApprovalState.Pending,
            },
            request.RequestedBy,
            request.CurrentStep,
            request.CreatedAt,
            request.DecidedAt,
            [.. steps.OrderBy(static s => s.Index).Select(s => new ApprovalStepView(s.Index, s.Name, rules[s.Index].Rule, s.State, s.DueAt, [.. assignments.Where(a => a.StepIndex == s.Index).Select(static a => a.PrincipalId).Order()]))],
            [.. decisions.OrderBy(static d => d.DecidedAt).ThenBy(static d => d.Id).Select(static d => new ApprovalDecisionView(d.Id, d.StepIndex, d.DecidedBy, d.OnBehalfOf, d.Outcome, d.Comment, d.DecidedAt))],
            request.Version);
    }
}

/// <summary>A row of "My approvals".</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Flow">Its flow.</param>
/// <param name="Subject">The record.</param>
/// <param name="RequestedBy">Who asked.</param>
/// <param name="StepIndex">The step that waits.</param>
/// <param name="StepName">Its name.</param>
/// <param name="DueAt">Its deadline, or null.</param>
/// <param name="OnBehalfOf">The person the caller decides for as a delegate, or null.</param>
/// <param name="CreatedAt">When the request started.</param>
public sealed record InboxItem(Guid RequestId, string Flow, ApprovalSubject Subject, Guid RequestedBy, int StepIndex, string StepName, DateTimeOffset? DueAt, Guid? OnBehalfOf, DateTimeOffset CreatedAt);

/// <summary>The job <c>Approvals.Reminders.Run</c> (per tenant, every 15 minutes): reminders and escalations (PRD W4).</summary>
public sealed class RemindersJob(ApprovalService service) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Approvals.Reminders.Run";

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.RunDueAsync(cancellationToken).ConfigureAwait(false);
}
