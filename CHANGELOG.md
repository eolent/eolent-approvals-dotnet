# Changelog

Every released version of the `Eolent.Approvals*` packages, newest first. 
## Unreleased

## 0.2.0-alpha.20

**Upgrade from `0.2.0-alpha.19`:** this version needs the kernel `0.2.0-alpha.20` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.20` in `Directory.Packages.props`, then restore. There is no schema change in the module and no change in its behaviour. One version for all of Eolent (hub ADR 0024): released with every kernel release.

### Changed

- Raised to the kernel `0.2.0-alpha.20`; the module itself did not change.

## 0.2.0-alpha.19

**Upgrade from `0.2.0-alpha.18`:** this version needs the kernel `0.2.0-alpha.19` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.19` in `Directory.Packages.props`, then restore. There is no schema change in the module and no change in its behaviour. One version for all of Eolent (hub ADR 0024): released with every kernel release.

### Changed

- Raised to the kernel `0.2.0-alpha.19`; the module itself did not change.

## 0.2.0-alpha.18

**Upgrade from `0.2.0-alpha.17`:** this version needs the kernel `0.2.0-alpha.18` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.18` in `Directory.Packages.props`, then restore. There is no schema change in the module. One version for all of Eolent (hub ADR 0024): released with every kernel release.

### Added

- The titles and details of the errors the module adds to the kernel's message catalog in German, Spanish, French, Italian, Brazilian Portuguese, Polish, Dutch, Slovak, Japanese and Simplified Chinese next to English and Czech, as machine drafts that are unreviewed.

### Changed

- Raised to the kernel `0.2.0-alpha.18`.

## 0.2.0-alpha.17

**Upgrade from `0.2.0-alpha.15`:** this version needs the kernel `0.2.0-alpha.17` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.17` in `Directory.Packages.props`, then restore. There is no schema change in the module and no change in its behaviour. One version for all of Eolent (hub ADR 0024): released with the kernel and the React implementation at the same version.

### Changed

- Raised to the kernel `0.2.0-alpha.17`. The kernel's people lookup moved from `GET /api/v1/people` to `GET /api/v1/user-lookup` there (it clashed with the `/api/v1/people` of Parties); the module itself does not use either route.

## 0.2.0-alpha.15

**Upgrade from `0.2.0-alpha.13`:** this version needs the kernel `0.2.0-alpha.15` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.15` in `Directory.Packages.props`, then restore. There is no schema change in the module. One version for all of Eolent (hub ADR 0024): released with the kernel and the React implementation at the same version.

### Fixed

- The golden OpenAPI description gives each declared error response its own description (`WithResponseDescription` of the kernel) instead of the summary of the operation: `409` and `422` of submitting a request, `409` of deciding and of withdrawing, `422` of creating a delegation. The behaviour of the endpoints does not change.

## 0.2.0-alpha.13

**Upgrade from `0.2.0-alpha.9`:** this version needs the kernel `0.2.0-alpha.13` (it is built on it, `EolentKernelVersion`). Raise the kernel (`EolentVersion` in an application made with `dotnet new eolent-saas`) and `Eolent.Approvals` to `0.2.0-alpha.13` in `Directory.Packages.props`, then restore. There is no schema change in the module. One version for all of Eolent (hub ADR 0024): released with the kernel and the React implementation at the same version.

### Fixed

- Deciding a step, withdrawing a request and creating a delegation take an `Idempotency-Key` as the Approvals PRD (X1) says: a repeat with the same key returns the first answer (a second click on Approve no longer answers `409`), and the same key with another body is refused with `422`. Only submitting took it before. A request without a key behaves as before (the header is optional). The golden OpenAPI description lists the header, and `422` and `503`, on the three operations (the `422` entry of the delegation create says the key conflict; the invalid delegation is in the operation's description).

## 0.2.0-alpha.9 (the first release)

The Approvals add-on module: approval flows of one to ten steps for records of other modules, approvers by role or named user, any-of or all-of steps, four-eyes, deadlines in working days with reminders and a fallback, delegation while away, and an e-mail to the people who have to decide (through the kernel's mail module, hub ADR 0027). Released with the kernel at the same version (hub ADR 0013).

**Install:** add the `Eolent.Approvals` package to an application on `Eolent.* 0.2.0-alpha.9` and register `ApprovalsModule`, then map `MapEolentApprovals()`. The module needs the `identity`, `settings` and `jobs` modules; `mail` is optional (without it no e-mail is sent). Add the migration for the `approvals_*` tables.
