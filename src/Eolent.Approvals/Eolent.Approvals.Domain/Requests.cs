using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Approvals.Domain;

/// <summary>The state names stored in the tables (also what the API shows).</summary>
public static class RequestStates
{
    /// <summary>Waiting for a decision.</summary>
    public const string Pending = "pending";

    /// <summary>Approved.</summary>
    public const string Approved = "approved";

    /// <summary>Rejected.</summary>
    public const string Rejected = "rejected";

    /// <summary>Withdrawn by the requester.</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>Cancelled by the owning module.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Whether the state is final: a final request never changes (PRD D7).</summary>
    public static bool IsFinal(string state) => state != Pending;
}

/// <summary>The state names of a step.</summary>
public static class StepStates
{
    /// <summary>Not started.</summary>
    public const string Waiting = "waiting";

    /// <summary>Waiting for a decision now.</summary>
    public const string Current = "current";

    /// <summary>Approved.</summary>
    public const string Approved = "approved";

    /// <summary>Rejected.</summary>
    public const string Rejected = "rejected";

    /// <summary>Skipped by its condition.</summary>
    public const string Skipped = "skipped";

    /// <summary>The request ended before the step was decided.</summary>
    public const string Cancelled = "cancelled";
}

/// <summary>Where an assignee comes from.</summary>
public static class AssigneeSources
{
    /// <summary>The step's own approvers.</summary>
    public const string Approver = "approver";

    /// <summary>Added by escalation.</summary>
    public const string Fallback = "fallback";
}

/// <summary>One run of a flow for one subject. It keeps a snapshot of the steps it runs on (PRD F3).</summary>
public sealed class ApprovalRequest : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The flow's name.</summary>
    public string Flow { get; set; } = string.Empty;

    /// <summary>The flow's version when the request started.</summary>
    public int FlowVersion { get; set; }

    /// <summary>The steps the request runs on, as JSON (names, rules, deadlines, reminders, escalation approvers). No code, no data.</summary>
    [AuditIgnore]
    public string FlowSnapshot { get; set; } = "{}";

    /// <summary>The owning module.</summary>
    public string SubjectModule { get; set; } = string.Empty;

    /// <summary>The record's entity.</summary>
    public string SubjectEntityType { get; set; } = string.Empty;

    /// <summary>The record's id.</summary>
    public string SubjectEntityId { get; set; } = string.Empty;

    /// <summary>What the approvers see.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>A path or URL of the record, or null.</summary>
    public string? Link { get; set; }

    /// <summary>The small JSON object of the submit (skip conditions, e-mails); never shown by the API or put into an event.</summary>
    [AuditIgnore]
    public string? DataJson { get; set; }

    /// <summary>The person who asked (for an agent, the user it acts for).</summary>
    public Guid RequestedBy { get; set; }

    /// <summary>The agent that submitted it, or null.</summary>
    public Guid? SubmittedByAgent { get; set; }

    /// <summary>The key of the submit, so a repeat of it is the same request.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>One of <see cref="RequestStates"/>.</summary>
    public string State { get; set; } = RequestStates.Pending;

    /// <summary>Index of the current step, or null when the request is final.</summary>
    public int? CurrentStep { get; set; }

    /// <summary>
    /// What makes "one pending request per subject and flow" a unique index: the subject and flow while pending, <c>final:&lt;id&gt;</c> afterwards (which is unique by itself), so a final request
    /// never blocks a new one and no filtered index (which databases spell differently) is needed.
    /// </summary>
    [AuditIgnore]
    public string PendingMarker { get; set; } = string.Empty;

    /// <summary>The reason code of a cancellation, or null.</summary>
    public string? CancelReason { get; set; }

    /// <summary>When the request started.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it became final, or null.</summary>
    public DateTimeOffset? DecidedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The value of <see cref="PendingMarker"/> of a pending request.</summary>
    public static string MarkerFor(string flow, string module, string entityType, string entityId) => string.Join('|', flow, module, entityType, entityId);

    /// <summary>The value of <see cref="PendingMarker"/> of a final request.</summary>
    public static string FinalMarker(Guid id) => "final:" + id.ToString("N");
}

/// <summary>One step of a request, as it ran.</summary>
public sealed class ApprovalStep : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The request.</summary>
    public Guid RequestId { get; set; }

    /// <summary>Zero-based position.</summary>
    public int Index { get; set; }

    /// <summary>The step's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>One of <see cref="StepStates"/>.</summary>
    public string State { get; set; } = StepStates.Waiting;

    /// <summary>The deadline, or null.</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>When the step became current.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When the next reminder is due, or null when none is.</summary>
    public DateTimeOffset? NextReminderAt { get; set; }

    /// <summary>How many reminders were sent.</summary>
    public int RemindersSent { get; set; }

    /// <summary>When the fallback was added, or null.</summary>
    public DateTimeOffset? EscalatedAt { get; set; }
}

/// <summary>A person who may decide a step, resolved when the step became current (PRD S4).</summary>
public sealed class ApprovalAssignment : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The request.</summary>
    public Guid RequestId { get; set; }

    /// <summary>The step.</summary>
    public int StepIndex { get; set; }

    /// <summary>The person.</summary>
    public Guid PrincipalId { get; set; }

    /// <summary>One of <see cref="AssigneeSources"/>.</summary>
    public string Source { get; set; } = AssigneeSources.Approver;

    /// <summary>True once this person (or their delegate) approved.</summary>
    public bool Approved { get; set; }
}

/// <summary>One decision. Never changed or deleted (PRD D7).</summary>
public sealed class ApprovalDecision : ITenantScoped, IAppendOnly
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The request.</summary>
    public Guid RequestId { get; set; }

    /// <summary>The step.</summary>
    public int StepIndex { get; set; }

    /// <summary>The person who decided, in their own name.</summary>
    public Guid DecidedBy { get; set; }

    /// <summary>The assignee a delegate decided for, or null.</summary>
    public Guid? OnBehalfOf { get; set; }

    /// <summary><c>approve</c> or <c>reject</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>The comment, up to 2000 characters; required for a rejection.</summary>
    public string? Comment { get; set; }

    /// <summary>When.</summary>
    public DateTimeOffset DecidedAt { get; set; }
}

/// <summary>A person's authorisation of another to decide for them for a date range (PRD L1).</summary>
public sealed class ApprovalDelegation : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The person who is away.</summary>
    public Guid DelegatorId { get; set; }

    /// <summary>The person who decides for them.</summary>
    public Guid DelegateId { get; set; }

    /// <summary>The first day, inclusive, in the tenant's time zone.</summary>
    public DateOnly FromDate { get; set; }

    /// <summary>The last day, inclusive.</summary>
    public DateOnly ToDate { get; set; }

    /// <summary>Comma-separated flow names, or null for every flow.</summary>
    public string? Flows { get; set; }

    /// <summary>When it was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Whether it applies on <paramref name="day"/> to <paramref name="flow"/>.</summary>
    public bool Covers(DateOnly day, string flow)
        => day >= FromDate && day <= ToDate && (Flows is null || Array.Exists(Flows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), f => string.Equals(f, flow, StringComparison.Ordinal)));
}
