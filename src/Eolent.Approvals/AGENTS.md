# AGENTS.md: the Approvals module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first; this file only adds what is specific to the module.

## What the module is

Approval flows for records of other modules: a purchase request, a leave request, a document. The owning module registers a flow in code and asks for approval through `IApprovals`; people decide in "My approvals" or in a panel on the record. The specification is the hub's [PRD](https://github.com/eolent/eolent/blob/main/docs/prd/approvals.md) and [ERD](https://github.com/eolent/eolent/blob/main/docs/erd/approvals.md); **they come first, the code follows them**. Only a person decides, never an agent (hub ADR 0008).

## Layout

| Project | Holds | May use |
|---|---|---|
| `Eolent.Approvals.Domain` | the tables' classes (`ApprovalRequest`, `ApprovalStep`, `ApprovalAssignment`, `ApprovalDecision`, `ApprovalDelegation`), state names, the any/all rule (`StepRules`) | the kernel |
| `Eolent.Approvals.Contracts` | `IApprovals`, `ApprovalFlow` and its steps, the views, `IDecisionPolicy`, the event names and data | nothing |
| `Eolent.Approvals.Application` | `ApprovalService` (submit, decide, withdraw, cancel, delegation, the reminder run), `FlowRegistry` (start-up checks, snapshots), `ApproverResolver`, `ApprovalNotifier` (e-mail), `Deadlines`, `IApprovalStore` | Domain, Contracts, Identity.Contracts, the kernel |
| `Eolent.Approvals.Infrastructure` | `ApprovalsModel` (tables `approvals_*`), `EfApprovalStore` | Application, Domain, Contracts |
| `Eolent.Approvals.Api` | `module.json`, `ApprovalsModule`, `MapEolentApprovals()`, `i18n/` (en, cs) | Application, Infrastructure, Contracts |
| `Eolent.Approvals` | the package that references the layers | |

## The rules that are easy to break

1. **A request keeps a snapshot of its flow** (`ApprovalRequest.FlowSnapshot`, JSON): steps, rules, deadlines and approver names. Never read the registered flow to decide what a running request does; raise the flow's `Version` when the steps change.
2. **One pending request per record and flow** is the unique index on `(TenantId, PendingMarker)`: the marker is `flow|module|type|id` while pending and `final:<id>` afterwards. Keep it in step with `State` (`Finish` does).
3. **Approvers are resolved when a step becomes current** and stored as assignments; a role change later does not change a running step. Escalation adds fallback assignments once (`EscalatedAt`).
4. **`all` is "every original approver, or one fallback approver"**: escalation can unblock a step and never makes it harder (`StepRules.IsApproved`).
5. **Four-eyes** (`Approvals.Requests.OwnRequest`, 403) unless the tenant setting `Approvals.AllowSelfApproval` lists the flow. **An agent never decides** (`Approvals.AgentsCannotDecide`), whatever it is granted; an agent may submit for the user it acts for.
6. **Decisions are append-only** (`IAppendOnly`) and unique per person and step. A decision commits the decision, the step change, the events and the e-mails in one unit of work.
7. **E-mail goes through `IMailSender`** (the optional `mail` module; the kernel's fallback refuses quietly), keyed `approvals:<kind>:<request>:<step>:<n>:<hash of request and person>` (the key holds no identifier of a person, hub ADR 0027) so a repeat of the job or a retry sends once, in the tenant's default language. Never put the request's `data`, a comment's author address or any address into an event, audit entry or log.
8. **The job** `Approvals.Reminders.Run` runs per tenant every 15 minutes and handles each due step in a unit of work of its own; it must be safe to run twice.
9. **Skip conditions** (`SkipWhen`) run once at submit on the request's `data`; they are code and are not in the snapshot (only `HasSkipCondition`).

## How to change things

- **An operation**: declare it once with `EolentOperation` in `ApprovalsEndpoints`, add its permission to `module.json`, run the tests with `EOLENT_UPDATE_MANIFESTS=1`, build, run again. Update the PRD first.
- **A column**: Domain, `ApprovalsModel`, the store, the view record in Contracts, the ERD. The application owns the migrations.
- **An error code**: `ApprovalErrors`, `module.json` `errors`, `i18n/en.json` (`.Title`, and `.Detail` only with arguments the manifest lists) and `cs.json`.
- **A message of an e-mail**: `i18n/en.json` and `cs.json` (`Approvals.Mail.<Kind>.Subject|Body`, arguments `title`, `flow`, `step`, `link`, `comment`, `dueAt`).
- **Tests**: `tests/Shared/ApprovalsContract/ApprovalsDataContract.cs` runs on PostgreSQL and SQL Server with a fake directory, mail box and clock; add a case there for every rule above you touch.

## Checks

```bash
dotnet format && dotnet build && dotnet test      # the database tests need Docker; add --filter "Category!=Database" to skip them
```
