# Changelog

Every released version of the `Eolent.Approvals*` packages, newest first. 
## Unreleased

## 0.2.0-alpha.9 (the first release)

The Approvals add-on module: approval flows of one to ten steps for records of other modules, approvers by role or named user, any-of or all-of steps, four-eyes, deadlines in working days with reminders and a fallback, delegation while away, and an e-mail to the people who have to decide (through the kernel's mail module, hub ADR 0027). Released with the kernel at the same version (hub ADR 0013).

**Install:** add the `Eolent.Approvals` package to an application on `Eolent.* 0.2.0-alpha.9` and register `ApprovalsModule`, then map `MapEolentApprovals()`. The module needs the `identity`, `settings` and `jobs` modules; `mail` is optional (without it no e-mail is sent). Add the migration for the `approvals_*` tables.
