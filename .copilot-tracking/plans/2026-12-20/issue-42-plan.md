<!-- markdownlint-disable-file -->
# RPI Plan: Fake-driven Comparison workflow core

## Executive Summary

Build the first public Comparison workflow seam and test it through controlled fakes. Persist input snapshots and Run results in a local SQLite database with a separate Run artifact store. No live runtime, WSL, or desktop dependency is required.

### What You May Not Know

An agent finishing does not make acceptance checks pass, and a check that could not execute is not a failing check. The persisted model must preserve those distinctions.

## Phase Checklist

### After

```mermaid
flowchart LR
    caller["Test caller"]
    subgraph core["Comparison core"]
        seam["Public workflow · new P04"]
        history["SQLite history and Run artifacts · new P04"]
        results["Evaluation and usage model · new P04"]
    end
    fakes["Controlled adapters · new P04"]
    caller -->|submits and inspects| seam
    seam -->|records and recovers| history
    seam -->|executes and evaluates through| fakes
    seam -->|maps and preserves| results
    classDef marked stroke-width:3px
    class seam,history,results,fakes marked
```

<!-- rpi:phase id=P04 -->
### [x] P04: Deliver the fake-driven Comparison core

Goals:
* Establish a deterministic primary workflow seam covering the six acceptance criteria on #42.

Dependencies:
* None; the parent accepts fake-only work before live feasibility.

Changes in the map: public workflow, local history and artifacts, Evaluation and usage models, controlled adapters.

<!-- rpi:task id=P04-T01 -->
#### [x] P04-T01: Model domain inputs and independent outcomes

Goals:
* Preserve fixed Task and Configuration inputs, independent Run and Evaluation status, and observable usage.

Requirements:
* FR-009, FR-012, FR-013. Build platform-neutral domain types, separate the agent request from protected acceptance checks, and retain nullable token categories and subset-aware totals.
* Bind results to the declared commands. Retain command status and child JUnit cases without counting both as individual checks. Distinguish not-run/withheld checks, skipped cases, and missing, malformed, or conflicting evaluator data from executed failures.

Details:
* Use the existing .NET 10 and xUnit conventions. Use explicit stable IDs for declared inputs and a generated ID for each attempt. Preserve numeric zero separately from absent values. Avoid an SDK-dependent representation.

References:
* [GLOSSARY.md](../../../GLOSSARY.md) and [docs/requirements.md](../../../docs/requirements.md), Evaluation and Correctness and Measurements and interpretation.

Dependencies:
* None.

<!-- rpi:task id=P04-T02 -->
#### [x] P04-T02: Schedule fresh attempts and persist inspectable evidence

Goals:
* Enable a caller to create a Comparison, execute it once, and inspect history after a crash or clean restart.

Requirements:
* FR-010 and FR-011. Defaults to three sequential repetitions, rotates Configuration order, uses the declared Task state for every fresh Run, and never retries.
* Store planned Comparison, owned Run rows and separately retained artifacts on disk. On opening after restart, mark unfinished Runs interrupted and preserve available evidence. Do not resume or redispatch old work.

Details:
* Keep execution and Evaluation behind controlled interfaces. Persist each Run before calling the executor and record available execution evidence before Evaluation. Hold an exclusive history-owner lease while a workflow is open so recovery cannot mutate live work.

References:
* [docs/spec.md](../../../docs/spec.md), Domain and persistence contracts and Scheduling and Evaluation; [#42](https://github.com/sifiadlene/compareModels/issues/42).

Dependencies:
* P04-T01.

<!-- rpi:task id=P04-T03 -->
#### [x] P04-T03: Verify the public seam through controlled fakes

Goals:
* Prove workflow behavior without external services or vendor runtimes.

Requirements:
* NFR-004. Test public workflow scheduling/count/order, single-Run-at-a-time and fresh identities, no retry, restart recovery with available evidence, independent Evaluation/Correctness, and unavailable versus partial usage.
* New `src/ComparisonCore.Tests` owns at most eight focused tests; no removals or generated test sources. Run its Release suite and inspect project dependencies for live SDK/WSL/UI.

Details:
* Use separate disposable temp histories. Verify the live history refuses a second owner. Force an interruption while a Run has recorded evidence, reopen, and verify the same attempt is interrupted with evidence and the old Comparison refuses redispatch.

References:
* [docs/spec.md](../../../docs/spec.md), Testing Decisions; [GLOSSARY.md](../../../GLOSSARY.md).

Dependencies:
* P04-T01 and P04-T02.

## User Decisions and Requirements

* User requested plan, critique, implementation, PR and acceptance closure; decisions are agent-owned for this automatic session.
* Stakeholder confirmed fake-only exception in #1. D14-D16 authorize narrowly scoped platform-neutral storage and adapters; no live execution.

## Planning Readiness and Next Step

Implemented and verified through the public workflow. The standard critique is complete and both findings are incorporated. See [.copilot-tracking/changes/2026-12-20/issue-42-changes.md](../../changes/2026-12-20/issue-42-changes.md).

## Goals and Scope

Satisfy only issue #42. Do not add production adapter, WinUI, live SDK, WSL, billable inference, cost estimates, or a generic persistence abstraction.

## Functional and Non-Functional Requirements

* FR-009: Define canonical Task, Model strategy, Configuration, Run, and Comparison types.
* FR-010: Persist local history and artifacts; recover unfinished Runs as interrupted without implicit retry.
* FR-011: Default three repetitions; sequential attempts, rotated order, fresh state.
* FR-012: Distinguish agent terminal outcome, Evaluation infrastructure state, and observed Correctness; command/JUnit results with withheld identification.
* FR-013: Keep token categories and nullable subset-aware usage; label partial evidence.
* NFR-004: Use only controlled fakes at the public workflow seam; test against the real local store.

## Risks and Dependencies

| Task | Risk | Treatment |
|---|---|---|
| P04-T01 | Malformed or empty XML looks like a pass | Explicit parser failure/not-run classifications and coverage. |
| P04-T02 | Restart recovery interrupts still-live work | Exclusive owner for a history and recovery only on a new open. |
| P04-T02 | Evidence is lost between execution and Evaluation | Record Run first, save owned artifacts before invoking Evaluation. |
| P04-T03 | Fakes hide missing durable behavior | Reopen a real file-based history with independent fake instances. |

## Sources

* [.copilot-tracking/research/2026-12-20/issue-42-research.md](../../research/2026-12-20/issue-42-research.md), C20-C25 and D14-D16.
* [docs/requirements.md](../../../docs/requirements.md), Run and Comparison, Evaluation and Correctness, and Measurements and interpretation.

## Critique Disposition

Standard, requested by user; Complete, Revise. See [.copilot-tracking/reviews/plans/2026-12-20/issue-42-plan-critique.md](../../reviews/plans/2026-12-20/issue-42-plan-critique.md).

| Finding | Disposition | Resolution |
|---|---|---|
| PC-004 | Resolved | P04-T01 binds results to declared checks and distinguishes missing/invalid evidence and skipped cases from failure. |
| PC-005 | Resolved | P04-T03 requires a second-owner rejection and refused redispatch after recovery. |

## Follow-Up Items

Live adapters, protected Evaluation and Windows UI remain with their respective tracker issues; user-facing export and pricing are not part of #42.
