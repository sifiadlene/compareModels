<!-- markdownlint-disable-file -->
# RPI Research: Fake-driven Comparison workflow core

## Executive Summary

Build a platform-neutral Comparison library with one public workflow, a local database and artifact store, and injected execution and Evaluation adapters. This delivers the six criteria without importing a feasibility prototype or calling a live service.

## What You May Not Know

The tracker explicitly permits this seam to proceed before the live Windows feasibility milestone; that exception does not authorize integration with live runtimes.

## Findings

* Q13 / C20-C22: The glossary and spec define the domain; no Comparison workflow or application database exists. The isolated Run prototype has its own SDK/WSL-coupled task and usage types. Reuse conventions, not those runtime dependencies.
* Q14 / C21-C23: Expose declared Tasks, Configurations, repetition count, persisted Runs and their owned artifacts. Keep an immutable snapshot, independent agent outcome, command and JUnit outcomes, Evaluation infrastructure state, and nullable token categories. Cover restart recovery without resuming old attempts.
* Q15 / C23-C25: A failing command that executed is different from a broken evaluator; malformed XML must not appear to pass. Test non-first ordering, different Tasks, a failed attempt without retry, a fake interruption after evidence exists, and explicit zero versus unavailable usage.

## Recommendation and Alternatives

* Choose native `net10.0` library and xUnit projects in `src`. Use `Microsoft.Data.Sqlite` for the required database and a separate local store for Run artifacts. Feasibility executables and WinUI remain untouched.
* Reject a JSON-only history directory: it omits the database criterion. Reject reusing the SDK/WSL production graph: it violates the approved fake-only boundary. Defer summaries, retention actions, export UI, live usage pricing, and runtime cleanup to their own issues.

## Scope and Questions

* Q13: Which existing domain definitions and persistence or execution seams are reusable without live dependencies?
* Q14: What is the smallest public contract that covers restart recovery, scheduling, Evaluation and usage?
* Q15: What counterexamples should the deterministic tests use to prevent false acceptance?

## Decisions and Feedback

* Agent-owned automatic backlog delivery. No user input is needed unless evidence reveals a new explicit gate or changes the tracker criteria.
* Scope remains the six acceptance criteria on #42; do not implement production integration or unrelated UI/workflow features.
* D14: Use `Microsoft.Data.Sqlite` in the new core only. NuGet reports stable `10.0.16` on the .NET 10 line; targeted restore/build must confirm availability.
* D15: Use a monotonic slot within each Comparison with a new Run ID and canonical starting snapshot on every attempt. Permit a Comparison to start once; restart recovers uncompleted attempts instead of dispatching again.
* D16: Put raw outputs in generated Run-owned paths, not caller-controlled paths; record the Run before invoking a fake and save agent evidence before starting Evaluation. Keep withheld check definitions on the Evaluation side of the seam.

## Risks and Open Questions

Using the same machine for a second live workflow against the same database could falsely interrupt active Runs. Use one history owner at a time. Test startup after the old owner is gone. Live adapters, credential handling, containment, cancellation of real workloads, and derived monetary costs are not assessed here.

## Planning Readiness and Next Step

Ready to plan. No unresolved design decision within the limited fake-driven scope; restore and behavior still require implementation evidence.

## Research Record

### Method and Boundaries

* Focused convergence based on the named issue, its parent testing decisions and repository contracts. No live runtime, external publication, or implementation during research.
* The session's artifact date is 2026-12-20; repo evidence path is `.copilot-tracking/research/2026-12-20/issue-42-research.md`.
* Continue `C`, `Q` and decision IDs after #48. Direct review of the working tree; no helper lane planned.
* Extensions: repository `AGENTS.md`, `docs/agents/domain.md` and tracker conventions apply. Use canonical glossary terms without editing the glossary. SDK and WSL skills are outside the fake-only boundary.

### Cycle

| Wave | Evidence | Disposition |
|---|---|---|
| Wider | C20-C22: established domain, parent test seam, and existing project inventory. | There is no Comparison app core to extend; isolate the new library from the spikes. |
| Deeper | C23-C24: requirements for scheduling, measurement, and Evaluation; scoped child issues. | Retain independent outcomes, evidence and units. Represent only fake-seam requirements now. |
| Contrarian | C25: prototype recovery/usage and flaws in using a false-positive test or treating empty/invalid reports as passing. | Require restart with existing evidence and no redispatch; use real isolated local database tests, not in-memory mocks. |

### Evidence Index

* C20: `GLOSSARY.md`, Language — Task, Model strategy, Configuration, Run, Comparison, Correctness, Evaluation and Reported usage are already canonical.
* C21: `docs/spec.md`, Implementation Decisions and Testing Decisions; [#1](https://github.com/sifiadlene/compareModels/issues/1), decision 2026-12-19 — public workflow and a fake-only exception before live feasibility.
* C22: `src/CopilotHeadlessFeasibility.Tests/CopilotHeadlessFeasibility.Tests.csproj` — existing `net10.0` and xUnit project shape. Source inventory contains only feasibility and isolated-run projects; no app database.
* C23: `docs/requirements.md`, Run and Comparison, Evaluation and Correctness, Measurements and interpretation — rotated order, retained evidence, failed versus unavailable checks, and subset-aware usage.
* C24: [#42](https://github.com/sifiadlene/compareModels/issues/42) versus [#9](https://github.com/sifiadlene/compareModels/issues/9), [#13](https://github.com/sifiadlene/compareModels/issues/13), [#14](https://github.com/sifiadlene/compareModels/issues/14), [#15](https://github.com/sifiadlene/compareModels/issues/15) and [#17](https://github.com/sifiadlene/compareModels/issues/17) — fake-driven core is narrower than later user workflows, integrations and export.
* C25: `src/IsolatedCopilotRun/TaskDefinition.cs`, `IsolatedRun.RecoverInterruptedRuns` and `UsageSummary` — separate feasibility-owned input, interrupted marker and nullable SDK usage. Their project dependency is unsuitable for the platform-neutral core.

The focused cycle answered Q13-Q15 and found no reason to widen into live SDK or infrastructure.
