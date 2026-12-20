<!-- markdownlint-disable-file -->
# RPI Changes: Approve only host-owned tool permission requests

## Metadata

* Task ID: `sifiadlene/compareModels#45`
* Related plan: [issue-45-plan.md](../../plans/2026-12-19/issue-45-plan.md)
* Implementation date: 2026-12-19

## Execution Status

* Status: Complete
* Declared invocation scope: Full plan P01
* Completed scope markers: P01, P01-T01, P01-T02, P01-T03
* All remaining active-plan markers: None
* Status basis: All P01 implementation requirements are implemented and the focused direct test suite passes.

## Execution Summary

The implementation-ready plan passed its initial standard critique with no findings. The separate SDK 2 policy now handles exact custom-tool identity, workspace-bounded read/write operations, sandbox bypass, and human-required approval while preserving the SDK 1 production path. The SDK 2 gate wires the policy, explicitly rejects denied requests, and records only bounded rejection metadata. Focused no-inference tests cover the allow/deny boundary, request payload exclusion, optional request IDs, and session wiring.

## Completed Work

### Typed SDK 2 permission policy

* Related phase or task: P01-T01
* Files:
  * [src/IsolatedCopilotRun/SdkPermissionPolicy.cs](../../../src/IsolatedCopilotRun/SdkPermissionPolicy.cs)
  * [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs)
* Behavior or functionality changed: SDK 2 requests are classified by typed variant; only the gate's exact host-tool names and read/write paths with both requested and canonical identities inside `/workspace` can pass. Human-required, sandbox-bypass, unknown, and non-allowlisted requests deny with static reasons.
* Validation: `dotnet build src\IsolatedCopilotRun\IsolatedCopilotRun.csproj --no-restore --configuration Release --verbosity quiet` passed. The pinned SDK's evaluation-only canonical-path members require a local `MCPSDK001` suppression.

### SDK 2 rejection handler and evidence

* Related phase or task: P01-T02
* Files:
  * [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs)
* Behavior or functionality changed: The SDK 2 session now registers the permission handler. Denials are finalized with `Reject` and append UTC time, bounded kind, static reason, human-approval requirement, and optional request ID; evidence failures propagate before any approval can be returned.
* Validation: `dotnet build src\IsolatedCopilotRun\IsolatedCopilotRun.csproj --no-restore --configuration Release --verbosity quiet` passed. The pinned SDK's evaluation-only permission decision type requires a local `MCPSDK001` suppression.

### Direct SDK 2 permission boundary tests

* Related phase or task: P01-T03
* Files:
  * [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs)
* Behavior or functionality changed: Tests exercise all six exact host tools, prohibited and unknown request variants, both requested and canonical workspace paths, bypass/human-approval denial, final rejection, session callback registration, and the bounded evidence schema without inference.
* Validation: `dotnet test src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj --no-restore --configuration Release --filter FullyQualifiedName~HostControlsTests --verbosity quiet` passed: 49 passed, 0 failed, 0 skipped.

## Implementation-Time Plan Updates

* RF-001 (P01-T02 change map): Corrected the After diagram and summary to show that `SdkRuntimeGate`'s handler writes bounded denial evidence and `SdkPermissionPolicy` returns decisions. Triggering evidence: the refinement record found that the plan attributed the evidence side effect to the policy, contrary to `SdkRuntimeGate.CreatePermissionHandler`. No requirement, scope, task order, or business alignment changed; the existing initial critique remains the applicable critique disposition.

## Business Alignment

* None

## Validation Record

| Check | Scope | Status | Evidence or reason |
|---|---|---|---|
| SDK permission policy build | P01-T01 | Passed | Release build passed with 0 warnings and 0 errors. |
| SDK permission handler build | P01-T02 | Passed | Release build passed with 0 warnings and 0 errors. |
| Focused `HostControlsTests` suite | P01-T03 | Passed | 49 passed, 0 failed, 0 skipped; exercises the SDK 2 policy and handler directly without inference. |

## Pre-Review Reconciliation

* Plan markers and task-local context: P01 and P01-T01 through P01-T03 are checked and supported by completed-work entries.
* Completed-work entries and handoff prose: All implementation tasks have behavior-focused entries.
* Validation, blockers, remaining work, and follow-up items: Policy and handler builds passed; focused tests passed; no blocker or follow-up item is active.
* Review readiness: Ready for the initial review.

## Blockers

* None

## Remaining Work

* None

## Follow-Up Items

* Canonical plan list: [issue-45-plan.md](../../plans/2026-12-19/issue-45-plan.md), `## Follow-Up Items`
* None

## Return-to-Caller State

* Implementation execution status: Complete
* Declared scope and markers: Full plan P01; P01 and P01-T01 through P01-T03 complete; no active markers remain.
* Validation coverage: P01-T01 and P01-T02 Release builds passed; focused `HostControlsTests` suite passed (49/49).
* Blockers: None.
* Current plan updates: RF-001 corrected the After change map, its summary, and the next-action field; no requirement or scope changed.
* Business alignment entries: None.
* Planning and critique state: Plan ready; initial standard critique passed with no findings.
* Follow-up items: None.
* Review readiness or no-handoff reason: Acceptance review is complete and Conformant; refinement RF-001 is resolved and the issue is ready to continue through the approved publication workflow.
* Continuation owner: Confirmed automatic RPI Agent.
