# Release pipeline: ship the elevated broker with AppPilot

Date: 2026-12-02 (revised)
Branch: `feature/on-demand-windows-service-elevation`

## Intent and why

The release workflow failed with `NETSDK1151` because the WPF app referenced the broker executable, and the bundle step shipped only `AppPilot.exe`. Fix both without adding a self-contained flag to the broker project. Folder restructuring is deferred to a later change.

## Goals

- No `SelfContained` property in any csproj.
- Release publish succeeds and the zip contains `AppPilot.exe`, `AppPilot.AdminBroker.exe`, and `AppData.example.json`.
- CI asserts both exes in the artifact **before creating the zip**, then asserts both entries in the zip before release.
- Local builds include the broker exe and its runtime files beside `AppPilot.exe` through a normal project reference.

## Non-goals

- Moving projects into a new folder layout (deferred).
- Changing the elevation design, named pipe protocol, or app code.
- Suppressing SDK validation flags.

## Constraints and verified findings

- CLI `-p:SelfContained=false` does not propagate to a referenced project (`Microsoft.Common.CurrentVersion.targets` removes `RuntimeIdentifier`/`SelfContained` for project references).
- Removing the broker's `RuntimeIdentifier` alone does not help: `PublishSingleFile=true` flows into the referenced exe and triggers RID inference (`Microsoft.NET.RuntimeIdentifierInference.targets`), and exes are non-RID-agnostic.
- Therefore the only way to remove the csproj property is to stop the app from referencing the broker executable.
- The broker's `requireAdministrator` manifest is baked into its apphost by a separate publish; it survives the single-file publish unchanged.

## Approaches considered

1. Add `<SelfContained>false</SelfContained>` to the broker csproj — rejected; a publish concern leaking into the project.
2. Remove the broker RID only — rejected; verified still fails with `NETSDK1151`.
3. Pass `-p:ValidateExecutableReferencesMatchSelfContained=false` — rejected; hides the mismatch.
4. Extract shared protocol types into a class library, keep a normal reference to the broker exe, and opt that reference out of executable validation via the broker project (chosen).

## Decisions

- New `AppPilot.AdminBroker.Protocol` class library owns `BrokerProtocol.cs`, keeping namespace `AppPilot.AdminBroker` so app/test `using` lines stay unchanged.
- App and broker reference the protocol library. The app also has a normal project reference to the broker executable so local builds bind the two together; the broker declares `ShouldBeValidatedAsExecutableReference=false` so this intentional exe-to-exe reference is not subject to self-contained validation. The workflow still publishes the broker separately and bundles it.
- Workflow publishes the broker separately, copies both exes plus `AppData.example.json` into the artifact, zips all three, and asserts both exes exist in artifact and zip.

## What is left to the builder

- Folder restructuring, when requested.
- No custom build/copy target is used; the standard project reference supplies local output.
