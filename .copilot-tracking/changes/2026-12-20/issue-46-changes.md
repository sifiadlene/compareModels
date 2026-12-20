<!-- markdownlint-disable-file -->
# RPI Changes: Persist SDK 2.x usage events as received

## Metadata

* Task ID: `sifiadlene/compareModels#46`
* Related plan: [.copilot-tracking/plans/2026-12-20/issue-46-plan.md](../../plans/2026-12-20/issue-46-plan.md)
* Implementation date: 2026-12-20

## Execution Status

* Complete; full plan in scope. `P02`, `P02-T01`, and `P02-T02` are complete. No markers remain.
* No blockers.

## Completed Work

### Capture SDK usage at session creation

* Related task: `P02-T01`.
* Files: [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs), [src/IsolatedCopilotRun/SdkUsageEvidence.cs](../../../src/IsolatedCopilotRun/SdkUsageEvidence.cs), [docs/spec.md](../../../docs/spec.md).
* Behavior: The host gate registers the SDK 2 recorder before session creation, writes whole matching SDK events, and reports retained evidence failures using the existing gate outcome.
* Validation: Release build passed with zero warnings and errors.

### Verify capture, omission, and rejection

* Related task: `P02-T02`.
* Files: [src/IsolatedCopilotRun.Tests/SdkUsageEvidenceTests.cs](../../../src/IsolatedCopilotRun.Tests/SdkUsageEvidenceTests.cs), [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs).
* Behavior: Synthetic events enter through the configured SDK callback. The checks compare the ordered records to SDK output, verify attributed ephemeral usage and distinct missing/zero metrics, and confirm that a rejected secret is neither saved nor exposed and that a later successful write does not clear the failure.
* Validation: Release project passed, 69 tests passed and one unrelated opt-in WSL test skipped.

## Implementation-Time Plan Updates

* `P02-T02` uses `SdkUsageEvidence.ThrowIfFailed()` to exercise the owner's failure check. The existing permission test also supplies a recorder when constructing the options.

## Business Alignment

* None.

## Validation Record

| Check | Scope | Result | Evidence |
|---|---|---|---|
| `dotnet build .\src\IsolatedCopilotRun\IsolatedCopilotRun.csproj -c Release` | Recorder, gate and SDK API | Passed | Zero warnings and errors |
| `dotnet test .\src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj -c Release` | New semantic coverage and existing regression tests | Passed | 69 passed, 0 failed; one unrelated opt-in WSL test skipped |
| Live model Run | End-to-end usage delivery and protected Evaluation | Skipped | Outside scope; tracked by issue #47 |

## Pre-Review Reconciliation

* Both tasks are checked and backed by distinct implementation evidence. The pinned SDK-only architecture in ADR 0002 is unchanged.
* Ready for acceptance review; the live Run's delivery boundary remains excluded.

## Blockers

* None.

## Remaining Work

* None.

## Follow-Up Items

* None.

## Return-to-Caller State

* Complete for the full plan and ready for review. No blocker, unwritten acceptance test, or business alignment change remains.
* Continuation owner: Automatic backlog parent.
