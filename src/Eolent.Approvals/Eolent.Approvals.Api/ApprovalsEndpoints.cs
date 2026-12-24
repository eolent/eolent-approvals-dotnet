using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Approvals.Application;
using Eolent.Approvals.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Approvals.Api;

/// <summary>Body of <c>approvalsRequestsSubmit</c>.</summary>
public sealed record SubmitRequestBody(string Flow, ApprovalSubject Subject, JsonElement? Data, string? IdempotencyKey);

/// <summary>Body of <c>approvalsDelegationsCreate</c>.</summary>
public sealed record CreateDelegationBody(Guid DelegateId, DateOnly From, DateOnly To, IReadOnlyList<string>? Flows, Guid? DelegatorId);

/// <summary>A delegation as the API shows it.</summary>
public sealed record DelegationResponse(Guid Id, Guid DelegatorId, Guid DelegateId, DateOnly From, DateOnly To, IReadOnlyList<string>? Flows, DateTimeOffset CreatedAt);

/// <summary>A flow as the read-only page shows it.</summary>
public sealed record FlowResponse(string Name, int Version, IReadOnlyList<FlowStepResponse> Steps);

/// <summary>A step of a flow.</summary>
public sealed record FlowStepResponse(string Name, string Rule, IReadOnlyList<string> Roles, IReadOnlyList<string> NamedUserSettings, int? DeadlineWorkingDays, string Calendar, bool HasSkipCondition, bool HasEscalation);

/// <summary>The envelope of a list of requests.</summary>
public sealed record RequestListResponse(IReadOnlyList<ApprovalRequestView> Items, string? NextCursor, int? TotalCount = null);

/// <summary>The envelope of "My approvals".</summary>
public sealed record InboxResponse(IReadOnlyList<InboxItem> Items);

/// <summary>The envelope of delegations.</summary>
public sealed record DelegationListResponse(IReadOnlyList<DelegationResponse> Items);

/// <summary>The envelope of flows.</summary>
public sealed record FlowListResponse(IReadOnlyList<FlowResponse> Items);

/// <summary>
/// The operations of the module, each declared once with <c>EolentOperation</c> (the OpenAPI description and the manifest <c>operations</c> are generated from these declarations; run the module's tests
/// with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class ApprovalsEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "approvals";

    private const string CursorPurpose = "approvals-requests";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable =
        [
            new ListFilterSpec("state"),
            new ListFilterSpec("flow"),
            new ListFilterSpec("subject.module"),
            new ListFilterSpec("subject.entityType"),
            new ListFilterSpec("subject.entityId"),
        ],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentApprovals(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/approvals/requests", (Func<HttpContext, ApprovalService, IPermissionChecker, ICallerAccessor, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsRequestsList", Tenancy.TenantScoped, "ApprovalRequest", "The approval requests the caller started (every request with the read permission).")
            .EolentList(Spec)
            .Produces<RequestListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/approvals/requests", (Func<HttpContext, ApprovalService, Task<IResult>>)SubmitAsync)
            .RequirePermission("Approvals.Requests.Submit")
            .EolentOperation(Module, "approvalsRequestsSubmit", Tenancy.TenantScoped, "ApprovalRequest", "Start an approval request for a record. Answers 409 when the record already has a pending request of the flow and 422 when a step has nobody to decide.")
            .Idempotent()
            .Accepts<SubmitRequestBody>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithResponseDescription(StatusCodes.Status409Conflict, "Answers 409 when the record already has a pending request of the flow.")
            .WithResponseDescription(StatusCodes.Status422UnprocessableEntity, "Answers 422 when a step has nobody to decide.")
            .Produces<ApprovalRequestView>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/approvals/requests/{requestId}", (Func<string, HttpContext, ApprovalService, IPermissionChecker, ICallerAccessor, Task<IResult>>)GetAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsRequestsGet", Tenancy.TenantScoped, "ApprovalRequest", "One approval request, for its requester, its approvers and their delegates (everyone with the read permission).")
            .Produces<ApprovalRequestView>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/approvals/requests/{requestId}/actions/decide", (Func<string, HttpContext, ApprovalService, Task<IResult>>)DecideAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsRequestsDecide", Tenancy.TenantScoped, "ApprovalRequest", "Approve or reject the current step as the calling person. Answers 403 for an agent, for the requester (four-eyes) and for anyone who is not an approver; 409 when the step is no longer the current one.")
            .Idempotent()
            .Accepts<DecideRequest>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithResponseDescription(StatusCodes.Status409Conflict, "Answers 409 when the step is no longer the current one.")
            .Produces<ApprovalRequestView>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/approvals/requests/{requestId}/actions/withdraw", (Func<string, HttpContext, ApprovalService, Task<IResult>>)WithdrawAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsRequestsWithdraw", Tenancy.TenantScoped, "ApprovalRequest", "The requester takes a pending request back. Answers 409 when it is final.")
            .Idempotent()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithResponseDescription(StatusCodes.Status409Conflict, "Answers 409 when the request is final.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/approvals/inbox", (Func<HttpContext, ApprovalService, Task<IResult>>)InboxAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsInboxList", Tenancy.TenantScoped, "ApprovalRequest", "My approvals: the requests that wait for the calling person, directly or as a delegate.")
            .Produces<InboxResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/approvals/delegations", (Func<HttpContext, ApprovalService, IPermissionChecker, ICallerAccessor, Task<IResult>>)ListDelegationsAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsDelegationsList", Tenancy.TenantScoped, "ApprovalDelegation", "The delegations of the calling person that have not ended (everyone's with the manage permission).")
            .Produces<DelegationListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/approvals/delegations", (Func<HttpContext, ApprovalService, IPermissionChecker, ICallerAccessor, Task<IResult>>)CreateDelegationAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsDelegationsCreate", Tenancy.TenantScoped, "ApprovalDelegation", "Let another person decide for the calling person from a day to a day (for another delegator with the manage permission). Answers 422 when the delegation is not valid.")
            .Idempotent()
            .Accepts<CreateDelegationBody>("application/json")
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithResponseDescription(StatusCodes.Status422UnprocessableEntity, "Answers 422 when the delegation is not valid.")
            .Produces<DelegationResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/approvals/delegations/{delegationId}", (Func<string, HttpContext, ApprovalService, IPermissionChecker, ICallerAccessor, Task<IResult>>)RemoveDelegationAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "approvalsDelegationsDelete", Tenancy.TenantScoped, "ApprovalDelegation", "End a delegation by removing it.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/approvals/flows", (Func<ApprovalService, Task<IResult>>)FlowsAsync)
            .RequirePermission("Approvals.Flows.Read")
            .EolentOperation(Module, "approvalsFlowsList", Tenancy.TenantScoped, "ApprovalRequest", "The flows the application declares, as they are now.")
            .Produces<FlowListResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static Caller Caller(ICallerAccessor callers) => callers.Current ?? throw EolentException.Unauthenticated();

    private static async Task<bool> HasAsync(IPermissionChecker checker, ICallerAccessor callers, string permission, HttpContext context)
        => await checker.HasAsync(Caller(callers), permission, context.RequestAborted).ConfigureAwait(false);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<IResult> SubmitAsync(HttpContext context, ApprovalService service)
    {
        var body = await context.Request.ReadFromJsonAsync<SubmitRequestBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var view = await service.SubmitAndCommitAsync(new SubmitApproval(body.Flow, body.Subject, body.Data, body.IdempotencyKey), context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/approvals/requests/{view.Id}", view);
    }

    private static async Task<IResult> GetAsync(string requestId, HttpContext context, ApprovalService service, IPermissionChecker checker, ICallerAccessor callers)
    {
        var all = await HasAsync(checker, callers, "Approvals.Requests.Read", context).ConfigureAwait(false);
        return Results.Ok(await service.GetAsync(ParseId(requestId), all, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> DecideAsync(string requestId, HttpContext context, ApprovalService service)
    {
        var body = await context.Request.ReadFromJsonAsync<DecideRequest>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        return Results.Ok(await service.DecideAsync(ParseId(requestId), body, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> WithdrawAsync(string requestId, HttpContext context, ApprovalService service)
    {
        await service.WithdrawAndCommitAsync(ParseId(requestId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> InboxAsync(HttpContext context, ApprovalService service)
        => Results.Ok(new InboxResponse(await service.InboxAsync(context.RequestAborted).ConfigureAwait(false)));

    private static Task<IResult> FlowsAsync(ApprovalService service)
        => Task.FromResult<IResult>(Results.Ok(new FlowListResponse([.. service.Flows.OrderBy(static f => f.Name, StringComparer.Ordinal).Select(static f => new FlowResponse(
            f.Name,
            f.Version,
            [.. f.Steps.Select(static s => new FlowStepResponse(s.Name, s.Rule == ApproverRule.All ? "all" : "any", s.Approvers.Roles, s.Approvers.NamedUserSettings, s.DeadlineWorkingDays, s.Calendar, s.SkipWhen is not null, s.Escalation is not null))]))])));

    private static DelegationResponse Show(Domain.ApprovalDelegation d)
        => new(d.Id, d.DelegatorId, d.DelegateId, d.FromDate, d.ToDate, d.Flows?.Split(',', StringSplitOptions.RemoveEmptyEntries), d.CreatedAt);

    private static async Task<IResult> ListDelegationsAsync(HttpContext context, ApprovalService service, IPermissionChecker checker, ICallerAccessor callers)
    {
        var all = await HasAsync(checker, callers, "Approvals.Delegations.Manage", context).ConfigureAwait(false);
        var items = await service.ListDelegationsAsync(all ? null : Caller(callers).Id, context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(new DelegationListResponse([.. items.Select(Show)]));
    }

    private static async Task<IResult> CreateDelegationAsync(HttpContext context, ApprovalService service, IPermissionChecker checker, ICallerAccessor callers)
    {
        var body = await context.Request.ReadFromJsonAsync<CreateDelegationBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var caller = Caller(callers);
        if (caller.Kind != PrincipalKind.User)
        {
            throw EolentException.Forbidden();
        }

        var delegator = caller.Id;
        if (body.DelegatorId is { } other && other != caller.Id)
        {
            if (!await HasAsync(checker, callers, "Approvals.Delegations.Manage", context).ConfigureAwait(false))
            {
                throw EolentException.Forbidden();
            }

            delegator = other;
        }

        var created = await service.DelegateAsync(delegator, body.DelegateId, body.From, body.To, body.Flows, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/approvals/delegations/{created.Id}", Show(created));
    }

    private static async Task<IResult> RemoveDelegationAsync(string delegationId, HttpContext context, ApprovalService service, IPermissionChecker checker, ICallerAccessor callers)
    {
        var all = await HasAsync(checker, callers, "Approvals.Delegations.Manage", context).ConfigureAwait(false);
        await service.RemoveDelegationAsync(ParseId(delegationId), all, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ListAsync(HttpContext context, ApprovalService service, IPermissionChecker checker, ICallerAccessor callers, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "createdAt" || !request.Sort[0].Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        string? One(string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        var filter = new RequestFilter(One("state"), One("flow"), One("subject.module"), One("subject.entityType"), One("subject.entityId"), null);
        RequestPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new RequestPosition(created, id);
        }

        var all = await HasAsync(checker, callers, "Approvals.Requests.Read", context).ConfigureAwait(false);
        int? total = request.IncludeTotal ? await service.CountAsync(filter, all, context.RequestAborted).ConfigureAwait(false) : null;
        var (items, hasMore) = await service.ListAsync(filter, all, request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        string? next = hasMore ? codec.Encode(CursorPurpose, request, [items[^1].CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), items[^1].Id.ToString()]) : null;
        return Results.Json(new RequestListResponse(items, next, total));
    }
}
