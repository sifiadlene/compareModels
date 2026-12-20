<!-- markdownlint-disable-file -->
# Review: Approve only host-owned tool permission requests

## Executive Summary

* Assessment: Issue #45's permission boundary and both acceptance criteria are met for full plan P01.
* Why this matters: SDK 2 requests are constrained to the approved host-tool and workspace-file boundary, with safe evidence for denials.
* Review execution: Complete
* Assessed outcome: Conformant
* Review depth: Standard, default
* Validation coverage: Release build passed with 0 warnings and 0 errors; focused `HostControlsTests` passed 49/49.
* Confidence and limitations: High confidence for the planned direct policy and callback behavior; no model inference or live container permission request was exercised, as explicitly excluded by P01-T03.

Parent Decision Record records the final review decisions and continuation.

## What You May Not Know

This change extends the separate SDK 2 gate only; the SDK 1 production runtime remains active until issue #47. Validation used constructed SDK 2 requests and directly checked callback registration, rather than starting inference or a live container permission event.

## Findings and Proposed Routes

No substantive findings were identified within the assessed boundary.

## Parent Decision Record

<!-- Decisions live here. Append events; never rewrite the evidence body above to fit a decision. -->

### Current Disposition

* Based on events: RD-001 through RD-006
* Review execution: Complete
* Final outcome: Conformant; both issue acceptance criteria and all P01 requirements are supported by implementation and validation evidence.
* Finding decisions and next actions: None; no actionable RV findings were identified.
* Decisions still needed: None.

This summary is derived from Decision History, not a second decision record. The latest event for each subject governs; refresh this summary after appending decisions and on recovery.

### Decision History

Append events in order. Never rewrite or delete an earlier row. The latest event for a subject is current.

| Event | Subject | Decision source | Status or value | Proposed destination | Final destination | Owner | More information needed | Smallest next action | Rationale |
|---|---|---|---|---|---|---|---|---|---|
| RD-001 | Review decision participation | Agent / confirmed automatic RPI | Agent-owned | None | None | Review parent | None | Complete the standard comparison and decide any findings from evidence | The issue state records automatic RPI with agent-owned review decisions. |
| RD-002 | Review item walkthrough | Agent / agent-owned participation | Skipped-auto; no RV findings | None | None | Review parent | None | None | No actionable findings required a per-item walkthrough. |
| RD-003 | Review execution | Agent / review parent | Complete | None | None | Review parent | None | Record final outcome and routes | All in-scope criteria, markers, critique dispositions, validation, and alignment evidence were compared. |
| RD-004 | Review outcome | Agent / review parent | Conformant | None | None | Review parent | None | Continue to planned refinement pass | Issue #45 acceptance criteria and P01 requirements are met; direct focused validation passed. |
| RD-005 | Finding route dispositions | Agent / review parent | None; no RV findings | None | None | Review parent | None | None | No substantive defect, evidence gap, or residual work was identified in the assessed boundary. |
| RD-006 | Continuation | Agent / automatic RPI state | Proceed to `rpi-refine` | `rpi-refine` | `rpi-refine` | Automatic RPI parent | None | Run the planned refinement pass before publication | The task state requests refinement after the initial acceptance review and before issue publication. |

## Validation Evidence

| Command | Scope | Status | Summary |
|---|---|---|---|
| `dotnet build src\IsolatedCopilotRun\IsolatedCopilotRun.csproj --no-restore --configuration Release --verbosity quiet` | SDK 2 policy and handler | Passed | Release build passed with 0 warnings and 0 errors. |
| `dotnet test src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj --no-restore --configuration Release --filter FullyQualifiedName~HostControlsTests --verbosity quiet` | Permission boundary and host-control tests | Passed | 49 passed, 0 failed, 0 skipped; direct tests do not start inference. |

## Risks, Blockers, and Residual Work

* Blockers: None.
* Remaining active work: None in P01.
* Residual work: None.

## Review Record

### Scope and Evidence

* Task ID: `sifiadlene/compareModels#45`
* Review date: 2026-12-19
* Review scope: Full plan P01.
* Assessed boundary: FR-001-FR-004, NFR-001, P01 and P01-T01 through P01-T03; SDK 2 policy, session wiring, denial evidence, tests, SDK 1 compatibility, critique disposition, validation, and cited ADR-0002 alignment.
* Review depth and provenance: Standard; default initial review.
* Candidate identity: Working-tree changes on branch `sifiadlene-accelerate-issue-backlog`, based on HEAD `f45810767ee931dfbb373a5a1e78667f3f24ee9c`; changes are uncommitted.
* Review execution: Complete
* Helper use: None; the evidence is bounded and directly comparable in one pass.
* Plan: `.copilot-tracking/plans/2026-12-19/issue-45-plan.md`
* Plan critique: `.copilot-tracking/reviews/plans/2026-12-19/issue-45-plan-critique.md`
* Changes: `.copilot-tracking/changes/2026-12-19/issue-45-changes.md`
* Other evidence considered: Session research artifact `research/2026-12-19/issue-45-research.md`; issue #45 acceptance criteria; `docs/requirements.md`; `docs/spec.md`; `docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`; `GLOSSARY.md`; focused test output.

### Opening Review State

* Interpreted review goal: Compare the completed implementation against issue #45's approved requirements and plan, verify the recorded validation and compatibility boundary, and identify any substantive gaps.
* Review scope: Full plan P01.
* Evidence readiness: Plan, critique, changes record, research, source files, and focused validation results are available; P01 and its task markers are checked.
* Acceptance basis: FR-001-FR-004, NFR-001, issue #45 acceptance criteria, accepted ADR-0002, and the initial standard plan critique.
* First comparison boundary: Compare each P01 task and requirement with the working-tree implementation, test evidence, SDK 1 compatibility behavior, and ADR decision; do not broaden to full SDK migration or adjacent issues.
* Active read-only boundaries: This review may write only this record; source, plan, critique, research, and changes record are read-only.
* Authority: the review parent compares evidence and writes findings; final outcome, route dispositions, and continuation are recorded in Parent Decision Record
* Initial blockers: None.

### Acceptance and Change Coverage

| Requirement or scope | Implementation and validation evidence | Assessment | Finding or rationale |
|---|---|---|---|
| Issue #45 acceptance criterion: approve only host-owned requests; reject shell, URL, MCP, memory, unknown, and out-of-workspace file requests | `SdkPermissionPolicy.Decide` matches typed request variants, exact custom-tool names, both path identities, sandbox bypass, and human-required approval. `HostControlsTests` covers each named case. | Met | Only the six gate-declared custom tools and in-workspace read/write requests can be approved. |
| Issue #45 acceptance criterion: record rejected requests | `SdkRuntimeGate.CreatePermissionHandler` appends fixed-schema denial records; the handler test verifies schema and excludes raw arguments, paths, command text, diffs, file contents, and prompt context. | Met | Explicit `Reject` is returned; `NoResult` is not used. Evidence-write errors propagate before a decision can be approved. |
| FR-001; P01-T01 | `SdkPermissionPolicy.Decide`; `SdkRuntimeGate.IsHostOwnedToolName`; `HostControlsTests.Sdk2Permissions_AllowOnlyExactHostOwnedCustomTools` and prohibited-kind tests. | Met | The exact six names are accepted only for `PermissionRequestCustomTool`; unknown names and variants deny. |
| FR-002; NFR-001; D2-D3 | `SdkPermissionPolicy.CheckPaths`; `PermissionPolicy.IsInsideWorkspace`; tests for traversal, external, missing, bypass, and human-required cases. | Met | Both requested and resolved paths are required and workspace-contained; unsupported or gated requests fail closed. |
| FR-003; P01-T02; D4 | `SdkRuntimeGate.CreatePermissionHandler`; `Sdk2PermissionHandler_RejectsAndRecordsOnlyBoundedEvidence`. | Met | Denial evidence carries UTC time, bounded kind, `approved=false`, static reason, runtime human-approval flag, and optional request ID only. |
| FR-004; P01-T03 | Direct constructed SDK 2 request tests and callback wiring assertion in `HostControlsTests`; no inference turn started. | Met | The validation method matches the plan. |
| P01 and P01-T01 through P01-T03 | All markers checked in `issue-45-plan.md`; corresponding behavior and validation entries in `issue-45-changes.md`. | Met | All in-scope work has evidence; no active plan markers remain. |
| NFR-001 and SDK 1 compatibility; D1 | Fail-closed SDK 2 branches in `SdkPermissionPolicy`; SDK 1 policy/callback untouched; existing SDK 1 host-control tests remain in the focused suite. | Met | No change to the SDK 1 production permission boundary was found in the candidate changes. |
| Approved requirements, stories 32-33, and ADR-0002 | `docs/requirements.md` permission and evidence sections; `docs/spec.md` stories 32-33; `docs/adr/0002-wsl-containers-and-copilot-sdk-only.md` SDK 2 host-owned tool decision. | Met | Fixed permissions, no interactive approval, denial evidence, and the separate SDK 2 gate align with the cited sources. |

### Critique and Follow-Up Assessment

* Latest critique dispositions: Initial standard critique passed with no findings; all four critique lenses reported no actionable gap.
* Material revisions: Research cycle 2 resolved the bounded denial-evidence contract before the final plan; no implementation-time plan or requirement changes occurred.
* Dependent-work pause assessment: No dependent work resumed before its prerequisite tasks completed.
* Justification assessment: Supported; decisions D1-D4 remain consistent with the accepted requirements and the implementation's separate SDK 2 path.

| Follow-up item | Why outside immediate scope | Owner or next action | Assessment and route |
|---|---|---|---|
| None | Not applicable | None | No follow-up items are recorded in the plan or changes record. |

Unresolved plan follow-up items remain distinct follow-up work. Do not treat them as defects or add them to active `Pxx` or `Pxx-Txx` implementation, completion, or acceptance scope.

### Reviewer Self-Check

* [x] Every supplied requirement, acceptance criterion, in-scope marker, material update, critique disposition, validation result, blocker, remaining item, and plan follow-up has an assessment or explicit gap.
* [x] Findings are substantive, evidence-grounded, severity-graded, and use stable `RV-xxx` IDs with expected and observed behavior, a resolution condition, and one proposed route each.
* [x] Execution status, assessed outcome, validation coverage, limitations, and proposed routes are complete and internally consistent.
* [x] The summary is scoped and advisory, findings keep their supporting context together, and acceptance coverage distinguishes demonstrated gaps from unassessed behavior.
* [x] Standard review completely assessed the material boundary while omitting restatement, cosmetic feedback, exhaustive strengths, low-impact suggestions, and continual narration.
* [x] The review did not mutate source, the plan, critique, research, or changes record; it wrote only this record and did not execute validation. No helper candidates were used; each conformant requirement is supported by cited evidence.
* Checked boundary: Issue #45 acceptance criteria; FR-001-FR-004; NFR-001; P01 and all three tasks; D1-D4; SDK 1 compatibility; critique dispositions; cited requirements, spec, ADR, validation, blockers, remaining work, and follow-ups.
* Missing or limited evidence: No model inference or live container permission request was run, per P01-T03; the check exercised constructed SDK 2 variants and the registered callback directly.
