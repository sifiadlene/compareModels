<!-- markdownlint-disable-file -->
# RPI Changes: Fake-driven Comparison core

## Metadata

* Task ID: `sifiadlene/compareModels#42`; scope: full P04.
* Plan: [.copilot-tracking/plans/2026-12-20/issue-42-plan.md](../../plans/2026-12-20/issue-42-plan.md).

## Execution Status

Complete. All P04 tasks are verified; ready for acceptance review.

## Completed Work

### P04-T01: Explicit outcomes and evidence models

* The platform-neutral types retain immutable Comparison inputs, separate Run/Evaluation/Correctness, and nullable token measurements. Evaluation maps observed reports to declared commands and distinguishes JUnit cases, unavailable results, invalid reports, and withheld definitions.
* [src/ComparisonCore/Domain.cs](../../../src/ComparisonCore/Domain.cs), [src/ComparisonCore/Evaluation.cs](../../../src/ComparisonCore/Evaluation.cs).

### P04-T02: Deterministic scheduling and persistent history

* The workflow fixes the Task/Configuration snapshot, rotates order for each repetition, and dispatches each unique Run sequentially. It never resumes an already-started Comparison.
* An exclusive local history owner persists Runs before dispatch and checkpoints artifacts, usage and agent outcome before Evaluation. Reopening marks unfinished Runs Interrupted while retaining prior evidence.
* [src/ComparisonCore/ComparisonWorkflow.cs](../../../src/ComparisonCore/ComparisonWorkflow.cs), [src/ComparisonCore/ComparisonHistory.cs](../../../src/ComparisonCore/ComparisonHistory.cs).

### P04-T03: Fake-only workflow validation

* Seven public-seam tests cover default/custom repetitions, ordering and no retry, input/artifact persistence, exclusive recovery, command/JUnit results, unavailable usage, and cancellation evidence.
* [src/ComparisonCore.Tests/ComparisonWorkflowTests.cs](../../../src/ComparisonCore.Tests/ComparisonWorkflowTests.cs), [README.md](../../../README.md), and [docs/project-overview.md](../../../docs/project-overview.md).

## Business Alignment

None.

## Validation Record

* Passed: platform-neutral Release build with pinned SQLite.
* Passed: Release workflow suite, 7 tests, 0 skipped. Retained TRX in session `files/issue-42-validation/release.trx`.
* Package inventory for `net10.0` contains SQLite and test dependencies only; no live SDK, WSL, or WinUI.

## Blockers and Remaining Work

No blocker or remaining implementation. Live adapters, UI and downstream metrics/export work remain outside #42.
