<!-- markdownlint-disable-file -->
# Refinement Review: Approve only host-owned tool permission requests

## Executive Summary

* Assessment: One plan-diagram correction will make the documented ownership of denial evidence match the implementation.
* Why this matters: Contributors should see that the SDK 2 gate handler records evidence while the policy remains a decision function.
* Review execution: Complete
* Assessed outcome: Refinements identified
* Review depth: Standard, default
* Validation coverage: The recorded Release build and focused tests passed; this review will assess those results and will not execute validation.
* Confidence and limitations: High confidence; the plan's After map and prose conflict with `SdkRuntimeGate.CreatePermissionHandler` and `SdkPermissionPolicy.Decide`.

The assessment above is the reviewer's proposal. Parent Decision Record contains final decisions and next actions.

## What You May Not Know

The SDK 2 policy is a pure decision path; the registered gate callback owns the evidence side effect. The plan's After map currently attributes that side effect to the policy.

## Findings and Proposed Routes

One low-severity documentation refinement is recorded below.

<!-- rpi:refinement id=RF-001 -->
### RF-001 [Low]: Correct evidence ownership in the plan's After map

The plan's After diagram and accompanying summary say that `SdkPermissionPolicy` records bounded decisions through `EvidenceStore`. In the implementation, `SdkPermissionPolicy.Decide` returns the decision, while `SdkRuntimeGate.CreatePermissionHandler` appends rejection evidence. The mismatch could mislead later maintainers about which layer owns the side effect.

* Related scope: P01-T02; plan After map.
* Dimension: Documents and domain language
* Current state and evidence: `.copilot-tracking/plans/2026-12-19/issue-45-plan.md` After diagram and summary attribute recording to the policy; `src/IsolatedCopilotRun/SdkPermissionPolicy.cs` `Decide` returns a tuple; `src/IsolatedCopilotRun/SdkRuntimeGate.cs` `CreatePermissionHandler` calls `EvidenceStore.AppendLine`.
* What to remove or rework: Remove the inaccurate policy-to-evidence ownership claim and show the gate handler both delegates decisions to the policy and writes rejection evidence.
* Impact: Keeps the design record aligned with the actual side-effect boundary and reduces future confusion when changing permission decisions.
* Resolution condition: The plan's After diagram and adjacent summary identify `SdkRuntimeGate`'s handler as the evidence writer and `SdkPermissionPolicy` as the decision component.
* Proposed destination: `rpi-implement`
* Smallest useful next action: Correct the plan's After diagram and summary before publishing issue #45.

## Parent Decision Record

<!-- Append FD-xxx events in order; never rewrite the evidence body above to fit a decision. -->

### Current Disposition

* Based on events: FD-001 through FD-008
* Review execution: Complete
* Final outcome: Refinements identified; the implementation is acceptable, with RF-001 correcting a misleading plan diagram and summary.
* Finding decisions and next actions: RF-001 accepted and resolved in `rpi-implement`; continue the approved issue-delivery workflow.
* Decisions still needed: None; review decisions are agent-owned for this confirmed automatic RPI task.

This summary is derived from Decision History. The latest event for each subject governs; refresh this summary after appending decisions and on recovery.

### Decision History

Append events in order. Never rewrite or delete an earlier row. The latest event for a subject is current.

| Event | Subject | Decision source | Status or value | Proposed destination | Final destination | Owner | More information needed | Smallest next action | Rationale |
|---|---|---|---|---|---|---|---|---|---|
| FD-001 | Refinement decision participation | Agent / confirmed automatic RPI | Agent-owned | None | None | Refinement parent | None | Assess all four lenses and decide any findings from evidence | The issue state records automatic RPI with agent-owned review decisions. |
| FD-002 | Refinement finding walkthrough | Agent / agent-owned participation | Skipped-auto; RF-001 decided by evidence | None | None | Refinement parent | None | None | Automatic RPI owns refinement decisions; no user walkthrough is required. |
| FD-003 | RF-001 route disposition | Agent / agent-owned refinement decision | Accepted | `rpi-implement` | `rpi-implement` | Automatic RPI parent | None | Correct the plan's evidence ownership map and summary | The source shows the handler records evidence while the policy only returns a decision. |
| FD-004 | Refinement execution | Agent / refinement parent | Complete | None | None | Refinement parent | None | Record outcome and continuation | All four lenses were assessed for the scoped changes and artifacts. |
| FD-005 | Refinement outcome | Agent / refinement parent | Refinements identified | `rpi-implement` | `rpi-implement` | Automatic RPI parent | None | Resolve RF-001 before publication | One concrete low-severity documentation mismatch remains; no implementation redesign is warranted. |
| FD-006 | Continuation | Agent / automatic RPI state | Proceed to `rpi-implement` for RF-001 | `rpi-implement` | `rpi-implement` | Automatic RPI parent | None | Correct the plan's After map and summary, then continue issue delivery | This is a bounded documentation correction that preserves the approved permission boundary. |
| FD-007 | RF-001 resolution | Agent / implementation evidence | Resolved | `rpi-implement` | `rpi-implement` | Automatic RPI parent | None | Continue publication workflow | The plan After map and summary now show the gate handler as evidence writer; the changes record documents the correction. |
| FD-008 | Continuation | Agent / automatic RPI state | Continue approved issue-delivery workflow | Publication | Publication | Automatic RPI parent | None | Prepare and publish the issue #45 change set | No refinement work remains; the acceptance review remains Conformant. |

## Validation Evidence

| Command | Scope | Status | Summary |
|---|---|---|---|
| `dotnet build src\IsolatedCopilotRun\IsolatedCopilotRun.csproj --no-restore --configuration Release --verbosity quiet` | SDK 2 policy and handler | Passed | Release build passed with 0 warnings and 0 errors. |
| `dotnet test src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj --no-restore --configuration Release --filter FullyQualifiedName~HostControlsTests --verbosity quiet` | Permission boundary and host-control tests | Passed | 49 passed, 0 failed, 0 skipped; tests use direct requests without inference. |

## Risks, Blockers, and Residual Work

* Blockers: None.
* Upgrade and modernization opportunities: None identified within P01; no dependency or SDK upgrade is needed for this bounded policy.
* Residual work: None; RF-001 was resolved in the subsequent implementation update.

## Refinement Record

### Scope and Evidence

* Task ID: `sifiadlene/compareModels#45`
* Review date: 2026-12-19
* Review scope: Full plan P01.
* Touched surfaces assessed: SDK 2 permission policy and gate; direct permission tests; issue plan, critique, changes, and acceptance review; requirements, specification, ADR, glossary, and research artifact.
* Review depth and provenance: Standard; default initial refinement review.
* Review execution: Complete
* Helper use: None; the scoped changes are directly comparable without separate lookup lanes.
* Plan: `.copilot-tracking/plans/2026-12-19/issue-45-plan.md`
* Changes: `.copilot-tracking/changes/2026-12-19/issue-45-changes.md`
* Other evidence considered: `.copilot-tracking/reviews/logs/2026-12-19/issue-45-review.md`; `.copilot-tracking/reviews/plans/2026-12-19/issue-45-plan-critique.md`; session research artifact `research/2026-12-19/issue-45-research.md`; `docs/requirements.md`; `docs/spec.md`; `docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`; `GLOSSARY.md`; focused validation results.

### Opening Refinement State

* Interpreted refinement goal: Assess completed issue #45 work for concrete simplifications across implementation, tests, documentation, domain language, dependencies, and configuration while preserving trust boundaries.
* Review scope: Full plan P01.
* Evidence readiness: Plan, changes record, completed acceptance review, critique, research, changed source/test files, and recorded build/test results are available; all P01 markers are complete.
* Active read-only and trust boundaries: This review may write only this canonical refinement record; preserve request validation, workspace containment, authorization, and secret-handling behavior.
* Authority: the main agent performs the refinement analysis, verifies any targeted helper lookups, and writes findings; final outcome, route dispositions, and continuation live in Parent Decision Record
* Initial blockers: None.

### Lens Coverage and Kept-As-Is Summary

| Lens | Touched areas inspected | Verified findings | Kept-as-is rationale or unassessed boundary |
|---|---|---|---|
| Logic, branching, error boundaries, and performance | `SdkPermissionPolicy.Decide` and `CheckPaths`; `SdkRuntimeGate.CreatePermissionHandler`; `EvidenceStore.AppendLine`; `PermissionPolicy.IsInsideWorkspace` | None | The typed switch is a direct fail-closed decision path. Path identity, bypass, approval, and evidence-write failure handling are required boundary behavior; the handler's only side effect is bounded denial evidence. No repeated costly work was identified. |
| Conventions, SDKs, libraries, and language versions | SDK 2 type usage and narrow `MCPSDK001` suppressions; existing path and evidence helpers; project/package changes | None | The implementation reuses `PermissionPolicy.IsInsideWorkspace` and `EvidenceStore`; SDK 2 types remain separate from SDK 1. No dependency or language-version changes were introduced, and no simpler approved SDK API replaces the typed checks. |
| Assumptions, architecture, abstractions, and tests | Separate SDK 2 policy; gate callback and session options; `HostControlsTests` | None | The policy/handler split is limited and each part is exercised by production wiring or direct tests. Tests cover distinct contracts: initialized host-tool surface, policy decisions, callback registration, and bounded evidence. No redundant compatibility shim or unsafe simplification was found. |
| Documents, domain language, and infrastructure | Plan After map and prose; changes, critique, and review records; requirements, spec, ADR, glossary; package/config diff | RF-001 | The plan map inaccurately attributes the evidence side effect to the policy. Other tracking artifacts are required for this workflow; no shipped documentation, domain term, dependency, or configuration was added. |

### Reviewer Self-Check

* [x] All touched code, tests, documents, domain language, dependencies, error boundaries, performance paths, language features, and configuration within scope were assessed or explicitly bounded.
* [x] Every `RF-xxx` finding has net subtractive, simplifying, or defect-preventing value rather than additive ceremony.
* [x] No input validation, path/workspace containment, authentication, authorization, secret redaction, or untrusted-content guard was classified as unneeded defensive clutter, and any security-touching refinement routes to `rpi-plan`.
* [x] Execution status, assessed outcome, review depth, validation coverage, and `FD-xxx` parent decisions are complete and consistent.
* [x] The review mutated no source, test, doc, config, plan, critique, research, or changes file, and verified all evidence directly at its cited workspace path.
* Checked boundary: Four lenses across `SdkPermissionPolicy`, `SdkRuntimeGate`, `PermissionPolicy`, `EvidenceStore`, `HostControlsTests`, plan/critique/changes/review artifacts, requirements, spec, ADR, glossary, and research; no dependency or runtime configuration changes.
* Missing or limited evidence: No model inference or live container permission request was run; this was outside the planned direct-test scope.
