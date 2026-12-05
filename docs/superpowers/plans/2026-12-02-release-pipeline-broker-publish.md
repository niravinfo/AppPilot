# Release pipeline broker publish Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship a release zip with both exes and no `SelfContained` property in any csproj.

**Architecture:** Shared protocol types move to a class library so the WPF app no longer references the broker executable; `NETSDK1151` becomes impossible. The broker is published separately as a framework-dependent single-file exe and copied into the artifact alongside `AppPilot.exe`.

**Tech Stack:** .NET 10/11, `net10.0-windows`, `win-x64`, GitHub Actions (`ubuntu-latest`), bash `cp`/`zip`/`unzip`.

**Spec:** `docs/superpowers/specs/2026-12-02-release-pipeline-broker-publish-design.md`

## Global Constraints

- Current branch only; no commits.
- No `SelfContained` property in any csproj.
- Broker exe stays named `AppPilot.AdminBroker.exe` beside `AppPilot.exe`.
- Folder restructuring deferred.

## Review Focus

- CLI property does not reach project references; removing the RID alone fails because `PublishSingleFile=true` triggers RID inference.
- Broker exe is not in the main single-file publish output; publish it separately.
- Zip must contain both exes; assert artifact and zip entries.
- Local builds must include broker exe and its runtime files.

---

### Task 1: Remove the exe-to-exe reference

**Files:**
- Create: `AppPilot.AdminBroker.Protocol/AppPilot.AdminBroker.Protocol.csproj`
- Move: `AppPilot.AdminBroker/BrokerProtocol.cs` into that project
- Modify: `src/AppPilot.csproj`, `AppPilot.AdminBroker/AppPilot.AdminBroker.csproj`, `src/AppPilot.slnx`, `tests/AppPilot.Tests/AppPilot.Tests.csproj`

- [ ] **Step 1:** Create the class library with namespace `AppPilot.AdminBroker`, assembly name `AppPilot.AdminBroker.Protocol`, target `net10.0-windows`.
- [ ] **Step 2:** Move `BrokerProtocol.cs` into it and remove `<SelfContained>false</SelfContained>` from the broker csproj.
- [ ] **Step 3:** Point app, broker, and tests at the library; keep the broker project in the solution.
- [ ] **Step 4:** Add a normal `ProjectReference` from the app to the broker exe and set `ShouldBeValidatedAsExecutableReference=false` in the broker csproj; verify a clean local build places the broker exe and its runtime files beside `AppPilot.exe`.
- [ ] **Step 5:** Verify exact publish succeeds, broker publish succeeds, local build has both exes plus broker runtime files, and `dotnet test` passes 42/42.

### Task 2: Bundle and assert

**Files:** `.github/workflows/build-release.yml`

- [ ] Publish the broker with the same flags into `publish/broker`.
- [ ] Copy `AppPilot.AdminBroker.exe` into `publish/artifact` and zip both exes plus `AppData.example.json`.
- [ ] Assert with `test -s` that both exes exist in `publish/artifact` **before the `zip` command**, then assert with `unzip -Z1 | grep -qx` that both appear in the zip, before the release step.
- [ ] Rehearse locally with both publishes, a zip, and positive/negative assertions.
