using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Approvals.Contracts;

/// <summary>The record being approved: where it lives and how a person recognises it. The module never reads the record itself (ADR 0009).</summary>
/// <param name="Module">The module that owns the record (<c>purchasing</c>).</param>
/// <param name="EntityType">The record's entity (<c>PurchaseRequest</c>).</param>
/// <param name="EntityId">The record's id, as text.</param>
/// <param name="Title">What the approver sees (<c>Laptop for Ann, 1 200 EUR</c>). Shown in the inbox and in e-mails: no more than a person needs.</param>
/// <param name="Link">A path or URL of the record in the application, or null.</param>
public sealed record ApprovalSubject(string Module, string EntityType, string EntityId, string Title, string? Link = null);

/// <summary>How the approvers of a step decide.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApproverRule>))]
public enum ApproverRule
{
    /// <summary>The first decision of one approver settles the step.</summary>
    [JsonStringEnumMemberName("any")]
    Any,

    /// <summary>Every approver must approve; one rejection rejects.</summary>
    [JsonStringEnumMemberName("all")]
    All,
}

/// <summary>Who the approvers of a step (or its escalation fallback) are: everyone who holds a role in the tenant and the named users that a tenant setting lists.</summary>
/// <param name="Roles">Role names of the identity module.</param>
/// <param name="NamedUserSettings">Names of <c>string</c> settings of scope <c>tenant</c>, each holding comma-separated principal ids; declared in the manifest of the module that declares the flow.</param>
public sealed record StepApprovers(IReadOnlyList<string> Roles, IReadOnlyList<string> NamedUserSettings)
{
    /// <summary>The holders of these roles.</summary>
    public static StepApprovers OfRoles(params string[] roles) => new(roles, []);

    /// <summary>The users that these settings list.</summary>
    public static StepApprovers OfNamedUsers(params string[] settingNames) => new([], settingNames);

    /// <summary>These approvers and the users that these settings list too.</summary>
    public StepApprovers AndNamedUsers(params string[] settingNames) => this with { NamedUserSettings = [.. NamedUserSettings, .. settingNames] };

    /// <summary>These approvers and the holders of these roles too.</summary>
    public StepApprovers AndRoles(params string[] roles) => this with { Roles = [.. Roles, .. roles] };
}

/// <summary>One decision point of a flow.</summary>
/// <param name="Name">Unique in the flow; lower-case letters, digits and hyphens or spaces are fine, it is shown to people.</param>
/// <param name="Approvers">Who decides.</param>
/// <param name="Rule">How they decide.</param>
/// <param name="SkipWhen">Evaluated once, when the request is submitted, on the request's <c>data</c>: true skips the step. Null never skips.</param>
/// <param name="DeadlineWorkingDays">The deadline: this many working days after the day the step starts, in the tenant's time zone. Null for none.</param>
/// <param name="Calendar">A calendar of spec/jobs.md section 6: <c>workingDays</c>, <c>workingDays:CZ</c> or <c>workingDays:US</c>.</param>
/// <param name="RemindBefore">The first reminder is this long before the deadline; needs a deadline.</param>
/// <param name="RemindEvery">Further reminders follow at this interval (at most ten per step); null for just the first.</param>
/// <param name="Escalation">Added as approvers once when the deadline has passed and the step is still open; needs a deadline.</param>
public sealed record ApprovalStepDefinition(
    string Name,
    StepApprovers Approvers,
    ApproverRule Rule = ApproverRule.Any,
    Func<JsonElement, bool>? SkipWhen = null,
    int? DeadlineWorkingDays = null,
    string Calendar = "workingDays",
    TimeSpan? RemindBefore = null,
    TimeSpan? RemindEvery = null,
    StepApprovers? Escalation = null);

/// <summary>A named, versioned list of steps, declared in code and registered with <c>services.AddSingleton(flow)</c>. Raise <paramref name="Version"/> when the steps change: running requests finish on the version they started with.</summary>
/// <param name="Name">Lower-case, hyphenated, <c>&lt;module&gt;-&lt;flow&gt;</c> style (<c>purchase-request</c>).</param>
/// <param name="Version">1 or more.</param>
/// <param name="Steps">One to ten steps.</param>
public sealed record ApprovalFlow(string Name, int Version, IReadOnlyList<ApprovalStepDefinition> Steps);

/// <summary>Where a request is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApprovalState>))]
public enum ApprovalState
{
    /// <summary>Waiting for a decision.</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>Approved: the last step was approved, or every step was skipped.</summary>
    [JsonStringEnumMemberName("approved")]
    Approved,

    /// <summary>Rejected at a step.</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected,

    /// <summary>The requester took it back.</summary>
    [JsonStringEnumMemberName("withdrawn")]
    Withdrawn,

    /// <summary>The owning module ended it (for example, the record was deleted).</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,
}

/// <summary>What the owning module asks for.</summary>
/// <param name="Flow">The name of a registered flow.</param>
/// <param name="Subject">The record.</param>
/// <param name="Data">A small JSON object for skip conditions, e-mails and lists (at most 16 KiB; not a copy of the record), or null.</param>
/// <param name="IdempotencyKey">A repeat with the key of the pending request returns that request instead of <c>409 Approvals.Requests.AlreadyPending</c>.</param>
public sealed record SubmitApproval(string Flow, ApprovalSubject Subject, JsonElement? Data = null, string? IdempotencyKey = null);

/// <summary>One step of a request.</summary>
/// <param name="Index">Zero-based position.</param>
/// <param name="Name">The step's name.</param>
/// <param name="Rule"><c>any</c> or <c>all</c>.</param>
/// <param name="State"><c>waiting</c>, <c>current</c>, <c>approved</c>, <c>rejected</c>, <c>skipped</c> or <c>cancelled</c>.</param>
/// <param name="DueAt">The deadline, or null.</param>
/// <param name="Assignees">The people who may decide it now (resolved when it became current).</param>
public sealed record ApprovalStepView(int Index, string Name, string Rule, string State, DateTimeOffset? DueAt, IReadOnlyList<Guid> Assignees);

/// <summary>One person's decision on one step.</summary>
public sealed record ApprovalDecisionView(Guid Id, int Step, Guid DecidedBy, Guid? OnBehalfOf, string Outcome, string? Comment, DateTimeOffset DecidedAt);

/// <summary>A request with its steps and decisions.</summary>
public sealed record ApprovalRequestView(
    Guid Id,
    string Flow,
    int FlowVersion,
    ApprovalSubject Subject,
    ApprovalState State,
    Guid RequestedBy,
    int? CurrentStep,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    IReadOnlyList<ApprovalStepView> Steps,
    IReadOnlyList<ApprovalDecisionView> Decisions,
    string Version);

/// <summary>Finds a record's requests without the title and link.</summary>
/// <param name="Module">The owning module.</param>
/// <param name="EntityType">The entity.</param>
/// <param name="EntityId">The record's id as text.</param>
public sealed record ApprovalSubjectKey(string Module, string EntityType, string EntityId);

/// <summary>What other modules use of the Approvals module (ADR 0009). Safe to repeat: a withdrawal or cancellation of a request that is already final changes nothing.</summary>
public interface IApprovals
{
    /// <summary>
    /// Starts a request for the subject, in the caller's unit of work (it exists when that commits). The requester is the calling person (for an agent, the user it acts for).
    /// <c>409 Approvals.Requests.AlreadyPending</c> when the subject has a pending request of the flow; <c>422 Approvals.Requests.NoApprover</c> when a step has nobody to decide.
    /// </summary>
    Task<ApprovalRequestView> SubmitAsync(SubmitApproval request, CancellationToken cancellationToken);

    /// <summary>The requester withdraws a pending request. <c>403</c> for anyone else.</summary>
    Task WithdrawAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>The owning module ends every pending request of the subject, with its own reason code (lower-case letters, digits and hyphens).</summary>
    Task<int> CancelAsync(ApprovalSubjectKey subject, string reasonCode, CancellationToken cancellationToken);

    /// <summary>The requests of the subject, newest first.</summary>
    Task<IReadOnlyList<ApprovalRequestView>> GetForSubjectAsync(ApprovalSubjectKey subject, CancellationToken cancellationToken);
}

/// <summary>What the policy is asked before a decision is recorded.</summary>
public sealed record DecisionContext(ApprovalRequestView Request, int Step, Guid DecidedBy, Guid? OnBehalfOf, string Outcome, string? Comment);

/// <summary>An optional check inside the decide transaction (the extension point of <c>approvals-compliance</c>). None is registered by default.</summary>
public interface IDecisionPolicy
{
    /// <summary>Null to allow the decision, or an error code (<c>Module.Area.Name</c>) that refuses it with <c>403</c>.</summary>
    Task<string?> CheckAsync(DecisionContext context, CancellationToken cancellationToken);
}

/// <summary>The names of the events of the module (PRD section 7). Their data carries ids, titles and comments, never an e-mail address or the request's <c>data</c>.</summary>
public static class ApprovalEvents
{
    /// <summary>A request started.</summary>
    public const string RequestSubmitted = "approvals.request.submitted";

    /// <summary>One decision was recorded.</summary>
    public const string StepDecided = "approvals.step.decided";

    /// <summary>The fallback of a step was added.</summary>
    public const string StepEscalated = "approvals.step.escalated";

    /// <summary>A request ended approved.</summary>
    public const string RequestApproved = "approvals.request.approved";

    /// <summary>A request ended rejected.</summary>
    public const string RequestRejected = "approvals.request.rejected";

    /// <summary>The requester withdrew a request.</summary>
    public const string RequestWithdrawn = "approvals.request.withdrawn";

    /// <summary>The owning module cancelled a request.</summary>
    public const string RequestCancelled = "approvals.request.cancelled";
}

/// <summary>The part of the data of every event of the module that identifies the request.</summary>
public sealed record ApprovalEventSubject(string Module, string EntityType, string EntityId, string Title, string? Link);

/// <summary>The data of <c>approvals.request.submitted</c>.</summary>
public sealed record RequestSubmittedData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, string? CurrentStep, int? CurrentStepIndex, int AssigneeCount);

/// <summary>The data of <c>approvals.step.decided</c>.</summary>
public sealed record StepDecidedData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, string Step, Guid DecisionId, Guid DecidedBy, Guid? OnBehalfOf, string Outcome, string? Comment);

/// <summary>The data of <c>approvals.step.escalated</c>.</summary>
public sealed record StepEscalatedData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, string Step, DateTimeOffset DueAt, int AddedCount);

/// <summary>The data of <c>approvals.request.approved</c>.</summary>
public sealed record RequestApprovedData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, DateTimeOffset DecidedAt);

/// <summary>The data of <c>approvals.request.rejected</c>.</summary>
public sealed record RequestRejectedData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, DateTimeOffset DecidedAt, string Step, Guid DecidedBy, string? Comment);

/// <summary>The data of <c>approvals.request.withdrawn</c>.</summary>
public sealed record RequestWithdrawnData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, Guid WithdrawnBy);

/// <summary>The data of <c>approvals.request.cancelled</c>.</summary>
public sealed record RequestCancelledData(Guid RequestId, string Flow, int FlowVersion, ApprovalEventSubject Subject, Guid RequestedBy, string ReasonCode);
