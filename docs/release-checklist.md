# Approvals add-on: what David does at the release

Everything is built and merged without a release; no package, tag or prerelease was published anywhere.

## State
- Hub: ADR 0027 (outgoing e-mail), mail conformance category and mail catcher (#143, #144), approvals PRD/ERD (#145). All merged.
- eolent-dotnet: mail contract (#294), IPrincipalDirectory (#296), the mail module (#295), mail conformance in the sample (#297). All merged, unreleased.
- eolent-approvals-dotnet (private): module + tests (#3), purchase-request sample with end-to-end script (#4, merging when CI is green), docs (#6). Release switches: issue #5 and docs/before-release.md.
- eolent-approvals-react (private): kit #1, #2, #4, #6 merged; release switches: issue #5 and docs/before-release.md. Dependabot PR #3 left alone.

## Release steps (in this order)
1. Release the kernel (eolent-dotnet) with `Eolent.Mail` and `IPrincipalDirectory`; version V. (Needs your go: nothing here published it.)
2. eolent-approvals-dotnet, per docs/before-release.md: set `EolentKernelVersion` to V; delete the `kernel-dev` source in `nuget.config`, `build/kernel-from-source.sh`, `.github/actions/kernel-from-source/`, the steps that use it and `KERNEL_REF` in ci.yml; set `<Version>` and module.json `version` to V; restore, commit the lock files and put `--locked-mode` back; add the `versionRange`s in module.json; move CHANGELOG Unreleased into V; set `HUB_REF` of the requirements job to the hub commit with the PRD.
3. Make eolent-approvals-dotnet public, create the ruleset (`gh api -X POST repos/eolent/eolent-approvals-dotnet/rulesets --input docs/main-protection.ruleset.json`), enable the `release` environment and `PUBLISH_ENABLED`, tag.
4. eolent-approvals-react: `pnpm api:refresh` / `api:generate` from the released module's openapi; set the package version, raise kit devDependencies and `scripts/consumer-smoke.ts` `kit`; CHANGELOG; make public + ruleset; release per docs/releasing.md.
5. Add `docs/catalog-entry.json` (approvals-dotnet) to the hub `modules/catalog.json` (replace `VERSION`, `NEXT_MINOR`); the catalog test checks it.
6. Kotlin (A6) is not part of this work, as decided (APQ).

## Decisions to confirm (React kit)
- People are shown by id (the API returns ids only).
- Withdraw needs the host to pass `currentUserId`.
- No menu count badge.
- No Idempotency-Key on decide/withdraw (the golden file declares it on submit only).

## Not verified
- React screens were not run in a browser or a host app (47 vitest tests with a mocked client).
- ReviewBot reviews only the diff of a PR; the two private repos are registered now, but the modules merged before registration (approvals #3, React #1 to #6) had no ReviewBot review of their own.
- Flaky conformance tests seen on the kernel CI: webhooks "resent delivery" and groups "mapping report" (both unrelated to mail, passed on re-run).
