using FluentValidation;

namespace Eolent.Approvals.Application;

/// <summary>What a client sends to create an entity.</summary>
/// <param name="Name">The name.</param>
public sealed record CreateApprovalRequest(string Name);

/// <summary>What a client sends to change an entity: a JSON Merge Patch, so an absent property is left alone.</summary>
public sealed class UpdateApprovalRequest
{
    /// <summary>The new name, or null to leave it alone.</summary>
    public string? Name { get; init; }
}

/// <summary>The rules of a new entity. They live here, in one place, and the bridge turns a failure into the validation error of the error format.</summary>
public sealed class CreateApprovalRequestValidator : AbstractValidator<CreateApprovalRequest>
{
    /// <summary>The longest name.</summary>
    public const int NameLength = 100;

    /// <summary>Creates the validator.</summary>
    public CreateApprovalRequestValidator()
    {
        RuleFor(static e => e.Name).NotEmpty().MaximumLength(NameLength);
    }
}

/// <summary>The same rules for a change.</summary>
public sealed class UpdateApprovalRequestValidator : AbstractValidator<UpdateApprovalRequest>
{
    /// <summary>Creates the validator.</summary>
    public UpdateApprovalRequestValidator()
    {
        When(static e => e.Name is not null, () => RuleFor(static e => e.Name!).NotEmpty().MaximumLength(CreateApprovalRequestValidator.NameLength));
    }
}
