# Approvals add-on: the release checklist

Everything is built and merged without a release; no package, tag or prerelease was published anywhere.

## Release steps (in this order)
1. Release the kernel (the Eolent kernel repository) with `Eolent.Mail` and `IPrincipalDirectory`; version V.
2. eolent-approvals-dotnet, per docs/before-release.md: set `EolentKernelVersion` to V; delete the `kernel-dev` source in `nuget.config`, `build/kernel-from-source.sh`, `.github/actions/kernel-from-source/`, the steps that use it and `KERNEL_REF` in ci.yml; set `<Version>` and module.json `version` to V; remove `packages.lock.json` from `.gitignore`, restore with `dotnet restore --force-evaluate`, commit the lock files and put `--locked-mode` back; add the `versionRange`s in module.json; move CHANGELOG Unreleased into V; set `HUB_REF` of the requirements job to the hub commit with the PRD.
3. Make eolent-approvals-dotnet public, create the ruleset (`gh api -X POST repos/eolent/eolent-approvals-dotnet/rulesets --input docs/main-protection.ruleset.json`), enable the `release` environment and `PUBLISH_ENABLED`, tag.
4. The React package: refresh and generate its API types from the released module's OpenAPI file, set its package version, raise the kit dependencies, update the CHANGELOG, then publish it following its own release notes.
5. Add `docs/catalog-entry.json` to the module catalog of the Eolent hub (replace `VERSION` and `NEXT_MINOR`).
6. A Kotlin implementation follows after the .NET and React releases.

## Decisions to confirm (React kit)
- People are shown by id (the API returns ids only).
- Withdraw needs the host to pass `currentUserId`.
- No menu count badge.
- No Idempotency-Key on decide/withdraw (the golden file declares it on submit only).

## Not verified
- The React screens were checked by hand against the purchase-request sample; there is no browser test suite yet.
