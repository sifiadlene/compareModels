<!-- markdownlint-disable-file -->
# RPI Changes: Retire the superseded mailbox relay

## Metadata

* Task ID: `sifiadlene/compareModels#47`
* Related plan: [issue-47-mailbox-retirement-plan.md](../../plans/2026-12-20/issue-47-mailbox-retirement-plan.md)
* Implementation date: 2026-12-20

## Execution Status

* Status: Complete
* Declared invocation scope: `P06-T01`
* Completed scope markers: `P06`, `P06-T01`
* All remaining active-plan markers: None
* Status basis: The SDK 1 mailbox path is retired, SDK 2 behavior and documentation are preserved, and all named implementation checks passed.

## Execution Summary

The approved SDK 2 `slugify` Run passed with observed runtime executor dispatch, protected Evaluation, and cleanup. This source-only slice removes the superseded SDK 1 mailbox path without repeating inference. Release tests, the credential-free SDK gate, and all available opt-in WSL checks passed.

## Completed Work

### SDK 1 mailbox path retired

* Related phase or task: `P06-T01`
* Files:
  * [src/IsolatedCopilotRun](../../../src/IsolatedCopilotRun)
  * [src/IsolatedCopilotRun.Tests](../../../src/IsolatedCopilotRun.Tests)
  * [src/WslContainerFeasibility/README.md](../../../src/WslContainerFeasibility/README.md)
  * [docs/spec.md](../../../docs/spec.md)
  * [docs/project-overview.md](../../../docs/project-overview.md)
* Behavior or functionality changed: The console exposes only the SDK 2 gate, preflight, and fixed `slugify` Run. The SDK 1 `run`/`gate`, mailbox project, host relay, CLI staging, legacy image recipe, and their SDK 1-only policy and tests were removed. SDK 2 run storage, secret generation, runtime ports, workspace policy, and role/network/process isolation checks remain available in SDK 2-owned code. Current-use documentation now describes only SDK 2 and no longer refers to an MCP child or relay log.
* Validation: Release tests passed (75 passed; 3 opt-in WSL tests initially skipped); credential-free `sdk-gate` passed; opt-in host-tool executor and network tests passed (2/2); protected Evaluation passed (1/1). No inference was sent.

## Implementation-Time Plan Updates

### Preserving shared storage and token helpers (`PC-001`)

* Affected plan area or markers: `P06-T01` Details; critique finding `PC-001`.
* What changed: Explicitly identified `IsolatedRun.RunsRoot` and `GateRunner.NewSecret` as SDK 2 dependencies that must be migrated before their legacy classes are removed.
* Why: `SdkRuntimeGate.cs` continues to use both members after the SDK 1 route is retired.
* Triggering evidence: Completed standard critique and direct references in `SdkRuntimeGate.cs`.
* User answer or decision: None required; the issue-delivery scope already authorizes implementation.
* Reconciliation performed: Updated Details, planning readiness, and critique disposition; the After map remains aligned.
* Planning and critique state: `PC-001` resolved; implementation-ready.

### Preserving SDK 2 runtime port constants

* Affected plan area or markers: `P06-T01` Details.
* What changed: Recorded the SDK 2 dependency on `AgentRuntime.CliPort` and `AgentRuntime.ContainerPort` as part of the shared contract to preserve when removing the legacy class.
* Why: `SdkRuntimeGate.cs` uses these ports to publish and connect to the external SDK 2 runtime.
* Triggering evidence: Source inspection during implementation found both references outside the legacy route.
* User answer or decision: None required; preserve the existing port values and behavior.
* Reconciliation performed: Updated task Details; no requirement, scope, dependency, or change-map boundary changed.
* Planning and critique state: Standard critique complete; this is a task-local implementation detail.

### Correcting current-use evidence documentation

* Affected plan area or markers: `P06-T01` documentation requirement.
* What changed: Replaced obsolete MCP-child and mailbox-relay evidence wording with the SDK runtime stdin handoff and current tool/permission evidence.
* Why: A final current-use documentation search found two statements that still described the retired relay.
* Triggering evidence: `SdkRuntimeGate` passes the token to the SDK runtime through stdin; current evidence records host tools and permissions, not a mailbox relay log.
* User answer or decision: None required; documentation now matches the retained implementation.
* Reconciliation performed: Updated the README only; requirements, scope, and architecture are unchanged.
* Planning and critique state: Standard critique complete; no follow-up critique was requested.

## Business Alignment

* None

## Validation Record

| Check | Scope | Status | Evidence or reason |
|---|---|---|---|
| Release test suite | `P06-T01` | Passed | 75 passed, 0 failed; 3 opt-in WSL tests skipped in the default invocation and each subsequently run successfully. |
| Credential-free `sdk-gate` | `P06-T01` | Passed | Exit code 0; SDK gate recorded passing evidence. |
| Live WSL host-tool executor and network tests | `P06-T01` | Passed | 2 passed, 0 failed, 0 skipped with `COMPAREMODELS_WSL_TESTS=1`. |
| Live protected Evaluation test | `P06-T01` | Passed | 1 passed, 0 failed, 0 skipped with `COMPAREMODELS_WSL_TESTS=1`; no model inference. |
| Stale mailbox route search | `P06-T01` | Passed | No active source or current-use command references remain; documentation references describe retirement or historical status. |
| `git diff --check` | `P06-T01` | Passed | No whitespace errors. |

## Pre-Review Reconciliation

* Plan markers and task-local context: `P06` and `P06-T01` are checked and supported by the completed-work entry.
* Completed-work entries and handoff prose: One behavior-focused entry records the SDK 1 route retirement and retained SDK 2 behavior.
* Validation, blockers, remaining work, and follow-up items: All named checks passed; no blocker, active-plan marker, or follow-up item remains.
* Review readiness: Ready for the initial acceptance review.

## Blockers

* None.

## Remaining Work

* None.

## Follow-Up Items

* Canonical plan list: [issue-47-mailbox-retirement-plan.md](../../plans/2026-12-20/issue-47-mailbox-retirement-plan.md), `## Follow-Up Items`
* None.

## Return-to-Caller State

* Implementation execution status: Complete.
* Declared scope and markers: `P06-T01`; `P06` and `P06-T01` complete; no active markers remain.
* Validation coverage: Release test suite, credential-free SDK gate, live WSL executor/network tests, protected Evaluation, stale-reference search, and diff whitespace check passed.
* Blockers: None.
* Current plan updates: Resolved critique finding `PC-001`; preserved the SDK 2 runtime port contract; corrected README evidence language.
* Business alignment entries: None.
* Planning and critique state: Ready; standard critique complete.
* Follow-up items: None.
* Review readiness or no-handoff reason: Ready for the initial acceptance review.
* Continuation owner: Automatic RPI parent.
