# Tektura pyRevit Fork

This repository (`revit-aI/pyRevit`) is Tektura's fork of upstream [pyrevitlabs/pyRevit](https://github.com/pyrevitlabs/pyRevit), bundled with Frank Preview for Revit Copilot.

## Base release and branch policy

- **Tracked branch:** `master` (stable releases only — never `develop`).
- **Upstream base:** `pyrevitlabs/pyRevit` `master` at `11658b6c1` (release `v7.1.0.26319+1907`, `b3470c90d`, plus two upstream docs-workflow commits).
- **Upgrade policy:** Rebase our commits onto the next official upstream `pyrevitlabs/pyRevit` release on `master` only after upstream publishes it. Drop any drift that upstream adopts natively.
- **Versioning:** Fork tags follow `v<upstream-major>.<upstream-minor>.<fork-patch>.<YYDDD>` (for example `v7.1.1.26348`) to match Frank Preview's dotted-digit manifest check.

## All drifts from upstream `pyrevitlabs/pyRevit`

We maintain **three** intentional functional drifts on top of upstream `v7.1.0.26319+1907`, plus this file.

### 1. Optional dry-run preview image capture (`preview_capture`)

- **Why:** Revit forbids keeping a `TransactionGroup` open across `ExternalEvent` calls, and `AgentRunGuard` cancels view/file exports while a run is armed. Capturing the preview PNG inside `AgentRunService.ExecuteRun` on `dry_run`—after `guard.Changes.Describe` and before `guard.RollBack`—lets Copilot inspect visual changes before asking the architect to approve them, and lets Frank display the preview image on the Apply/Discard card.
- **Original fork PRs:** `revit-aI/pyRevit#1` (ported from `develop` to `master`), `#6`, `#7`, `#8`, `#9`, `#10`, `#11`, `#12`, `#14`.
- **Behavior change:**
  - `run` accepts an optional `preview_capture` object on `dry_run` requests (backwards-compatible; omitted by default).
  - Best-effort: capture errors return under `preview_capture.error` and never fail the dry run unless temporary capture rollback fails.
  - `AgentRunGuard.SuspendForCapture(preResolvedCaptureFolder)` temporarily routes watched-document changes into a separate change set (still checked on rollback), suppresses recording capture-only warnings/errors, and permits synchronous exports only into the `AgentPaths.CapturesDir` folder resolved before script execution.
  - Surfaces `rollback_failure` on `rollback_incomplete` responses (including MCP compact results) and rejects `preview_capture.view_type` explicitly on 7.1 (`AgentCapture` does not support `view_type` in 7.1).
  - Strips `preview_capture.image_base64` before writing `response.json` to disk; MCP `run_modify` lifts `preview_capture.image_base64` into an image content block.
  - Exports a best-effort sibling vector PDF (`pdf_path`, Revit 2022+) alongside the PNG in `AgentCapture.ExportView` for 2D/sheet/schedule and hidden-line/wireframe 3D views so architects can zoom previews cleanly in vector quality (`#6`).
  - Opt-in paired Before/After diff capture (`preview_capture.diff: true`, `max_views: 1..5`): snapshots pre-run views, sheets, annotation owners, model element levels, categories, and pre-run 3D world bounds; ranks impacted sheets and views (matching added, moved, and deleted 3D model elements to their level's cropped floor/ceiling plans via XY crop-box overlap — including shaped/polygon crops — and hosting sheets; matching element categories to placed `ViewSchedule` sheets and ranking schedule sheets first on parameter-only edits; filtering stationary Revit regeneration cascades during geometric edits; preferring main-set sheets over named Sheet Collections and disambiguating colliding sheet labels; reporting raw unique element change counts in `reason`); inserts a locked-camera 3D Before/After target (`v-3d`, `beforeImage`/`afterImage`, or sibling vector `beforePdf`/`afterPdf` when `display_style` is `wireframe` or `hidden_line`, with style-accurate `reason`) directly after the top sheet (index 1, protected from secondary-sheet time budgets) framed around the union of pre-run and post-edit bounds of added, moved, and deleted 3D elements whenever geometric 3D changes occur in `auto` mode or in explicit isometric `3d` mode; exports matched-framing After views before rollback and Before views after rollback (propagating rollback failures via `AgentException.Details["rollback_failure"]`); projects changed element rects on Revit 2023+ clipped to each sheet viewport's outline (prioritizing moved elements before stationary cascades); and writes an atomic local `<stem>.diff.json` sidecar beside the primary PDF or 3D PNG (`#7`, `#8`, `#9`, `#10`, `#11`, `#12`).
  - Deterministic dry-run parameter deltas & levels (`#14`): snapshots sampled element levels and formatted parameter values before rollback, then reads the rolled-back Before state to attach `level` on added/modified elements and top-3 priority-sorted `deltas` (`{ name, before, after }`) on modified elements, sorting directly edited elements ahead of Revit regeneration cascades.
- **Files touched:**
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentCapture.cs` — exports a best-effort sibling vector PDF (`pdf_path`) alongside the PNG during `ExportView` (Revit 2022+) and adds matched-framing `ExportFramedVectorPdf` and `ExportFramed3DPng` for paired diffs.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentPreviewCapture.cs` *(new)* — orchestrates preview capture, 3D framing, element level/bounds description, and whitespace trimming inside the open dry-run transaction group.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentPreviewCaptureOptions.cs` *(new)* — option parsing (`diff`, `max_views`), automatic view selection (`sheet` → `view` → `3d`), trim math, and vector PDF eligibility/lookup policy.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentPreviewDiffPlan.cs` *(new)* — pure deterministic view/sheet ranking (including level/crop matching for 3D model elements and unique change counts), framing math (2D PDF and padded 3D bounds), normalized projection, and `.diff.json` sidecar serialization (`beforePdf`/`afterPdf` and `beforeImage`/`afterImage`).
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentPreviewDiffCapture.cs` *(new)* — orchestrates pre-run snapshots, paired Before/After vector PDF and shaded 3D PNG exports around rollback, Revit 2023+ element projection, and atomic `.diff.json` sidecar writing.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentChangeDeltaPlan.cs` *(new)* — deterministic parameter delta diffing, noise filtering, priority ranking, location-move formatting, and `changes` enrichment/sorting.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentChangeDeltaCapture.cs` *(new)* — read-only Revit API snapshotter reading element levels, formatted parameter values, and locations around dry-run rollback.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentExportFolder.cs` *(new; backported from upstream `develop`)* — final-path-verified export folder containment check so capture exports cannot escape `AgentPaths.CapturesDir`.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentRunGuard.cs` — adds `SuspendForCapture`, `MarkCaptureRollbackFailed`, `RollbackFailureReason`, `AgentChangeSet.HasDeleted`, and capture-scoped event handling.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentRunRequest.cs` — parses and serializes optional `preview_capture`.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentRunService.cs` — pre-resolves `AgentExportFolder` for `AgentPaths.CapturesDir`, runs `AgentPreviewCapture.Capture` on `DryRunRolledBack`, surfaces `rollback_failure`, and strips `image_base64` from `response.json`.
  - `dev/pyRevitLabs/pyRevitCLI/PyRevitMcpRunResults.cs` — preserves `preview_capture` and `rollback_failure` in compact MCP results.
  - `dev/pyRevitLabs/pyRevitCLI/PyRevitMcpServer.cs` — forwards `preview_capture` on non-query runs, adds it to `run_modify` schema, and lifts its PNG into an MCP image block.
  - `dev/pyRevitLabs/tests/pyRevitLabs.PyRevit.Runtime.Agent.Tests/AgentPreviewCaptureTests.cs` *(new)*, `RevitTestDoubles.cs`, `pyRevitLabs.PyRevit.Runtime.Agent.Tests.csproj` — unit tests for options, auto-target selection, guard suspension, and trim math.
  - `dev/pyRevitLabs/tests/pyRevitCLI.Tests/McpRunResultsTests.cs`, `McpServerTests.cs` — unit tests for MCP forwarding and image lifting.
- **Rebase notes:** Upstream `develop` already contains `AgentExportFolder.cs` and `AgentRunGuard.RollbackFailureReason`. When rebasing onto `v7.2.0+`, drop our backported `AgentExportFolder.cs` and update `AgentPreviewCapture.cs` to pass `(app, doc, request)` to `AgentCapture.Capture` and use `AgentDocuments.ActiveUIDocumentFor(app, doc)`.

### 2. Allow `AgentHost` in elevated Windows Revit with mandatory integrity label

- **Why:** Upstream `v7.1.0` refuses to start `AgentHost` whenever Revit runs as Administrator, breaking Copilot for architects who launch Revit elevated. Removing the refusal requires blocking Medium-integrity (unelevated) processes of the same user from connecting to the elevated named pipe.
- **Original fork PR:** `revit-aI/pyRevit#2` (ported from `develop` to `master`).
- **Behavior change:**
  - `AgentHost.Configure` starts normally in elevated Revit instead of stopping.
  - `AgentPipeServer` creates every pipe natively via `CreateNamedPipe` with `FILE_FLAG_FIRST_PIPE_INSTANCE` and `PIPE_REJECT_REMOTE_CLIENTS` on both .NET Framework and .NET Core.
  - When the host token is High integrity (`S-1-16-12288`, `0x3000`) or above, the pipe security descriptor adds a Mandatory Integrity Label SACL (`S:(ML;;NWNR;;;<integritySid>)`) blocking unelevated clients of the same user from reading or writing the pipe; token integrity lookup fails closed if it cannot be determined.
  - Deterministic dry-run parameter deltas & levels (`#14`): snapshots sampled element levels and formatted parameter values before rollback, then reads the rolled-back Before state to attach `level` on added/modified elements and top-3 priority-sorted `deltas` (`{ name, before, after }`) on modified elements, sorting directly edited elements ahead of Revit regeneration cascades.
- **Files touched:**
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentHost.cs` — removes `IsElevated()` refusal and updates remarks.
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentPipeServer.cs` — unified native pipe creation with `PIPE_REJECT_REMOTE_CLIENTS` and High+ mandatory integrity label SACL.
  - `dev/pyRevitLabs/tests/pyRevitLabs.PyRevit.Runtime.Agent.Tests/AgentPipeServerTests.cs` — unit and integration tests for integrity SID parsing and SDDL-to-security-descriptor conversion.
  - `docs/agent-runtime.md` — documents elevated-Revit pipe restriction.
- **Rebase notes:** Upstream `develop` already switched `AgentPipeServer` to native `CreateNamedPipe` with `PIPE_REJECT_REMOTE_CLIENTS`; on `v7.2.0+`, only the SDDL mandatory-label helper and `AgentHost.IsElevated()` removal need re-applying.

### 3. Fork documentation and PR review workflows

- `TEKTURA-FORK.md` *(new)* — this drift inventory.
- Aligned PR review workflows, templates, and skills (originally `revit-aI/pyRevit#3`, ported from `develop` to `master`): `.github/workflows/{claude-review,pr-title,security-audit,thermo-review}.yml`, `.github/scripts/claude-review-scope.sh`, `.github/{PULL_REQUEST_TEMPLATE,pr-template,pr-review-bots}.md`, `.coderabbit.yaml`, `.claude/skills/`, `.agents/skills/`, `.gitignore`, and `AGENTS.md` PR rules. No runtime or binary changes.

### 4. In-process isolation hooks for embedded `AgentHost`

- **Why:** Architects who already have a separate pyRevit install loaded in Revit previously hit an assembly/state conflict when Frank Copilot booted its bundled pyRevit runtime. Letting an embedded host configure its paths, AppDomain storage slots, and pipe prefix in-process—and keeping IronPython's `clr.AddReference` inside the runtime's own `AssemblyLoadContext`—lets Frank Copilot coexist cleanly with any user-installed pyRevit across Revit 2023–2027 without touching process-wide `PYREVIT_*` environment variables, user AppDomain slots, or the user's `pyrevit-agent-<PID>` pipe.
- **Behavior change:** Defaults are unchanged for standard pyRevit sessions.
  - `PyRevitLabsConsts` adds static `PyRevitPathOverride`, `PyRevitProgramDataPathOverride`, `AgentPathOverride`, and `DomainStorageKeyPrefix` (checked before env vars).
  - `PyRevitInstallScope` adds static `ConfigScopeOverride` and `IgnoreLocalConfigOverride` (checked before env vars).
  - `DomainStorageKeys.SetKeyPrefix(string)` switches all AppDomain slot names and mirrors the prefix to `PyRevitLabsConsts.DomainStorageKeyPrefix` (read by `pyrevit/coreutils/envvars.py`).
  - `AgentHost.PipeNamePrefix` defaults to `"pyrevit-agent"` and lets an embedded host bind its own pipe prefix.
  - `IronPythonEngine` enters the runtime assembly's `AssemblyLoadContext` during `Start`/`Execute` on .NET (`.NET 8`/`10`) and preloads core `pyRevitLabs.*` assemblies into the script runtime.
  - Deterministic dry-run parameter deltas & levels (`#14`): snapshots sampled element levels and formatted parameter values before rollback, then reads the rolled-back Before state to attach `level` on added/modified elements and top-3 priority-sorted `deltas` (`{ name, before, after }`) on modified elements, sorting directly edited elements ahead of Revit regeneration cascades.
- **Files touched:**
  - `dev/pyRevitLabs/pyRevitLabs.Common/Consts.cs`
  - `dev/pyRevitLabs/pyRevitLabs.Common/PyRevitInstallScope.cs`
  - `dev/pyRevitLabs.PyRevit.Runtime/EnvVariables.cs`
  - `dev/pyRevitLabs.PyRevit.Runtime/Agent/AgentHost.cs`
  - `dev/pyRevitLabs.PyRevit.Runtime/IronPythonEngine.cs`
  - `pyrevitlib/pyrevit/coreutils/envvars.py`
  - `dev/pyRevitLoader/pyRevitExtensionParserTester/EnvDictionaryTests.cs`, `dev/pyRevitLabs/tests/pyRevitLabs.Configurations.Ini.Tests/HostIsolationOverrideTests.cs` *(new)*
- **Rebase notes:** Small, self-contained additive properties/methods; apply directly on top of `v7.2.0+`.

## Updating this file

Update this file in the same PR whenever a commit is added to, modified on, or dropped from `revit-aI/pyRevit` `master`. Mirror any change in `revit-plugin/PYREVIT-FORK.md` in `revit-aI/tektura`.
