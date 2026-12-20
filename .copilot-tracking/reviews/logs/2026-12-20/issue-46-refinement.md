<!-- markdownlint-disable-file -->
# Refinement Review: Persist SDK 2.x usage events as received

## Executive Summary

* Assessment: The recorder adds only the serialization, filtering, and owner-visible failure state not provided by the SDK.
* Review execution: Complete.
* Assessed outcome: Clean.
* Review depth: standard.
* Validation basis: Release build and 69 passing tests; no live inference.

## What You May Not Know

The recorder's lock makes its failure check wait for a write currently holding the lock. It does not drain the SDK's event queue.

## Findings and Proposed Routes

No material removable complexity or redesign within the assessed scope.

## Parent Decision Record

### Current Disposition

* Agent-owned; walkthrough skipped automatically. Final execution Complete and outcome Clean; no open routes.

### Decision History

| Event | Subject | Source | Decision | Owner | Rationale |
|---|---|---|---|---|---|
| FD-001 | Participation | Automatic backlog workflow | Agent-owned | Parent | User delegated delivery decisions |
| FD-002 | Walkthrough | Agent | skipped-auto | Parent | No actionable finding |
| FD-003 | Execution | Agent | Complete | Parent | All four lenses assessed directly |
| FD-004 | Outcome | Agent | Clean | Parent | No net simplification without giving up a required property |
| FD-005 | Continuation | Agent | Publication | Parent | Ready for the approved PR workflow |

## Validation Evidence

* Release test project: 69 passed; one unrelated opt-in WSL test skipped.
* No additional validation run by this read-only refinement.

## Risks, Blockers, and Residual Work

* No in-scope blocker, upgrade or cleanup opportunity. The live Run's delivery boundary belongs to #47.

## Refinement Record

### Scope and Evidence

* Task ID: sifiadlene/compareModels#46; date: 2026-12-20.
* Full issue scope, standard default depth, direct review.
* Plan and changes: .copilot-tracking/plans/2026-12-20/issue-46-plan.md and .copilot-tracking/changes/2026-12-20/issue-46-changes.md.
* Scope: recorder, SDK options, tests, evidence documentation and dependency footprint.

### Opening Refinement State

* Assess whether any touched part can be removed without losing supported behavior or weakening an evidence guard.
* No initial blockers. Only this refinement record is writable during the pass.

### Lens Coverage and Kept-As-Is Summary

| Lens | Inspected | Result |
|---|---|---|
| Logic, errors and performance | `SdkUsageEvidence.Record` and `ThrowIfFailed` | A filter, one append and first failure, no buffering or aggregate state; synchronization is needed because the owner and callback run separately. |
| Conventions, dependencies and runtime | SDK `ToJson()` and `EvidenceStore.AppendLine` | Uses existing SDK and evidence utilities, with a localized experimental API suppression; no dependency or target change. |
| Architecture and tests | Gate options and direct synthetic checks | Separate recorder keeps existing SDK 1 code unchanged and will be reusable by the SDK 2 Run; two tests cover distinct acceptance and failure paths. |
| Docs, terminology and infrastructure | Usage paragraph in docs/spec.md | Documents the artifact and typed fidelity limit next to the existing metric requirement; no infrastructure changed. |

### Reviewer Self-Check

All touched surfaces were assessed. No trust-boundary guard was proposed for removal, and no source, plan, or validation record was changed by refinement.
