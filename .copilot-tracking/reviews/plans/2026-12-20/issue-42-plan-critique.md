<!-- markdownlint-disable-file -->
# RPI Plan Critique: Fake-driven Comparison core

* Task ID: sifiadlene/compareModels#42. Plan: .copilot-tracking/plans/2026-12-20/issue-42-plan.md.
* Execution: Complete. Verdict: Revise. Initial standard pass requested by the user; direct lenses on P04 and C20-C25.

| Lens | Boundary | Effort | Result |
|---|---|---|---|
| Coverage | FR-009 through FR-013, NFR-004 | Direct | PC-004 |
| Evidence | #1 testing exception and #42 | Direct | Credible fake-only boundary |
| Executability | Persistence and controlled adapters | Direct | PC-005 |
| Risk | Recoveries and incorrect success | Direct | Two actionable contract clarifications |

## Findings

### PC-004 [Medium]: Keep Evaluation evidence bound to the declared checks

* IDs: FR-012, P04-T01, P04-T03. The plan identifies malformed XML but leaves missing or duplicate command results and skipped JUnit cases ambiguous.
* Impact: A compliant-looking fake can omit a command and misreport Correctness as Passed.
* Owner and route: Planner; require each declared check to have an observable result, with invalid or missing evaluator data and skipped JUnit cases distinguished from failures. Keep command outcome and child result evidence, without counting both as individual checks.
* Resolution: P04-T01 binds results to declared checks and P04-T03 proves a broken evaluator cannot report unearned Correctness.

### PC-005 [Medium]: Verify exclusive recovery and no redispatch

* IDs: FR-010 and P04-T02/P04-T03. A second owner during a live attempt could mark it Interrupted; the draft tests only restart with no active lease.
* Impact: A false interruption can corrupt history or authorize a duplicate attempt.
* Owner and route: Planner; check that a second owner cannot open active history. After recovery require the old Comparison to refuse a second dispatch.
* Resolution: P04-T03 tests both ownership boundaries without an additional infrastructure dependency.

## Limitations

The critique checks the plan, not runtime behavior, package restore or live integration. No Critical or High finding.
