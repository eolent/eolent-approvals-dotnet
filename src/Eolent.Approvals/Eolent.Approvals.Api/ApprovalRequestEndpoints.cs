using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Approvals.Application;
using Eolent.Approvals.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Approvals.Api;

/// <summary>An entity as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token (section 7), also sent as the <c>ETag</c>.</summary>
public sealed record ApprovalRequestResponse(Guid Id, string Name, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
public sealed record ApprovalRequestListResponse(IReadOnlyList<ApprovalRequestResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>
/// The operations of the entity. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class ApprovalRequestEndpoints
{
    private const string Module = ApprovalsEndpoints.Module;

    private const string CursorPurpose = "approvals-approvalrequests";

    private static readonly ListQuerySpec Spec = new()
    {
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations of the entity.</summary>
    public static IEndpointRouteBuilder MapApprovalRequestOperations(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/approvalrequests", (Func<HttpContext, ApprovalRequestService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Approvals.ApprovalRequests.Read")
            .EolentOperation(Module, "approvalsApprovalRequestsList", Tenancy.TenantScoped, "ApprovalRequest", "The ApprovalRequests of the current tenant.")
            .EolentList(Spec)
            .Produces<ApprovalRequestListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/approvalrequests", (Func<HttpContext, ApprovalRequestService, Task<IResult>>)CreateAsync)
            .RequirePermission("Approvals.ApprovalRequests.Create")
            .EolentOperation(Module, "approvalsApprovalRequestsCreate", Tenancy.TenantScoped, "ApprovalRequest", "Create a ApprovalRequest.")
            .Idempotent()
            .Accepts<CreateApprovalRequest>("application/json")
            .EmitsETag()
            .Produces<ApprovalRequestResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/approvalrequests/{approvalrequestId}", (Func<string, HttpContext, ApprovalRequestService, Task<IResult>>)GetAsync)
            .RequirePermission("Approvals.ApprovalRequests.Read")
            .EolentOperation(Module, "approvalsApprovalRequestsGet", Tenancy.TenantScoped, "ApprovalRequest", "One ApprovalRequest of the current tenant.")
            .EmitsETag()
            .Produces<ApprovalRequestResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/approvalrequests/{approvalrequestId}", (Func<string, HttpContext, ApprovalRequestService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Approvals.ApprovalRequests.Update")
            .EolentOperation(Module, "approvalsApprovalRequestsUpdate", Tenancy.TenantScoped, "ApprovalRequest", "Change a ApprovalRequest (JSON Merge Patch).")
            .Accepts<UpdateApprovalRequest>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<ApprovalRequestResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static ApprovalRequestResponse Show(ApprovalRequest entity) => new(entity.Id, entity.Name, entity.Version, entity.CreatedAt, entity.UpdatedAt);

    private static async Task<IResult> CreateAsync(HttpContext context, ApprovalRequestService service)
    {
        // A body that is not JSON is a Malformed validation error (the problem-details middleware); a body that is JSON but not valid is the validator's.
        var request = await context.Request.ReadFromJsonAsync<CreateApprovalRequest>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var entity = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Created($"/api/v1/approvalrequests/{entity.Id}", Show(entity));
    }

    private static async Task<IResult> GetAsync(string approvalrequestId, HttpContext context, ApprovalRequestService service)
    {
        var entity = await service.GetRequiredAsync(ParseId(approvalrequestId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Ok(Show(entity));
    }

    private static async Task<IResult> UpdateAsync(string approvalrequestId, HttpContext context, ApprovalRequestService service)
    {
        var entity = await service.GetRequiredAsync(ParseId(approvalrequestId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(entity);

        var patch = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        // JSON Merge Patch: a property that is absent is left alone; a name that is not text is invalid.
        string? name = null;
        if (patch.TryGetProperty("name", out var value))
        {
            name = value.ValueKind == JsonValueKind.String ? value.GetString() : string.Empty;
        }

        await service.UpdateAsync(entity, new UpdateApprovalRequest { Name = name }, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entity);
        return Results.Ok(Show(entity));
    }

    private static async Task<IResult> ListAsync(HttpContext context, ApprovalRequestService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt" || !sort.Descending)
        {
            // The template lists newest first only; add the sorts the entity needs here and in Spec.
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        ApprovalRequestPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new ApprovalRequestPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new ApprovalRequestListResponse([.. page.Items.Select(Show)], next, total));
    }

    // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
}
