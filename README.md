# Eolent.Approvals

The **Approvals** add-on module of [Eolent](https://github.com/eolent/eolent): a flow of one or more steps, approvers by role or by named user, deadlines in working days, reminders by e-mail, escalation to a fallback, delegation, basic four-eyes, an inbox ("My approvals"), events and audit. Open source and complete for a department; the commercial `approvals-compliance` add-on comes later.

It is an add-on, not part of the kernel: its own repository, the version of the kernel it is released with, and the packages of the kernel (`Eolent.Kernel*`, `Eolent.Identity`, `Eolent.Jobs`, `Eolent.Mail`) as dependencies. The specification is the hub's [PRD](https://github.com/eolent/eolent/blob/main/docs/prd/approvals.md) and [ERD](https://github.com/eolent/eolent/blob/main/docs/erd/approvals.md).

> **Status: not released.** This repository is private and builds the kernel from source until the kernel release that has the mail module is on nuget.org. [docs/before-release.md](docs/before-release.md) says exactly what to change at the release.

## Use it in an application

```csharp
modules.AddModule(new ApprovalsModule());   // inside AddEolent; needs the identity, jobs and settings modules, and optionally mail
app.MapEolentApprovals();
```

A module that owns a record declares its flow in code and asks for approval through the Contracts:

```csharp
services.AddSingleton(new ApprovalFlow("purchase-request", 1,
[
    new ApprovalStepDefinition("Budget owner", StepApprovers.Roles("Budget owner"), DeadlineWorkingDays: 3),
    new ApprovalStepDefinition("Finance", StepApprovers.Roles("Finance"), Rule: ApproverRule.All),
]));

// in a use case, inside the unit of work of the purchase request
await approvals.SubmitAsync(new SubmitApproval("purchase-request", subject, data, idempotencyKey), ct);
```

React on `approvals.request.approved` and `approvals.request.rejected` (see the PRD, section 7). Only a person decides; an agent can submit and read, never decide.

## Develop

```bash
build/kernel-from-source.sh <path to a checkout of eolent-dotnet with the mail module>   # TEMPORARY, see docs/before-release.md
dotnet restore && dotnet build && dotnet test --filter "Category!=Database"
```

Apache-2.0. See [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md).
