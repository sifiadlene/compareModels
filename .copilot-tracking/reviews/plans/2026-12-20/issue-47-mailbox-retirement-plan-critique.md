<!-- markdownlint-disable-file -->
# RPI Plan Critique: Retire the superseded mailbox relay

## Metadata

* Task ID: `sifiadlene/compareModels#47`
* Critique date: 2026-12-20
* Plan: `.copilot-tracking/plans/2026-12-20/issue-47-mailbox-retirement-plan.md`
* Critique execution: Complete
* Critique depth: standard
* Depth provenance: default
* Critique type: initial
* Earlier critique: not applicable

## Inputs and Criterion Boundary

* Task context and caller requirements: deliver #47's remaining mailbox retirement after the already approved SDK 2 Run; preserve the verified SDK 2 path and controls.
* Research and evidence considered: `docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`; `.copilot-tracking/plans/2026-12-20/issue-47-mailbox-retirement-plan.md`; prior approved-run and P05 records under the session's issue-47 tracking files; current source evidence in `Program.cs`, `SdkRuntimeGate.cs`, `IsolationGate.cs`, `IsolatedRun.cs`, `RunImages.cs`, `TaskDefinition.cs`, `RunPaths`, and project documentation.
* Decisions, dependencies, task Goals, and task Requirements considered: agent-owned retirement decision; completed approved SDK 2 Run and Evaluation as dependency; P06/P06-T01 and `FR-001`, `FR-002`, `NFR-001`, `NFR-002`.
* Assessment boundary: supplied plan and evidence for removal and preservation of the old route and shared SDK 2 helpers. This critique does not verify the live-run evidence independently, inspect unsupplied artifacts, or assess unrelated issues.

## Lens Assessments

| Lens | Scope | Reasoning effort and source | Status | Candidates |
|---|---|---|---|---|
| Coverage | P06 and P06-T01; issue #47 criteria and ADR decision | low (direct) | Complete | 0 adopted; 0 rejected |
| Evidence | P06-T01 Details, References, decisions, and supplied code/evidence | low (direct) | Complete | 0 adopted; 0 rejected |
| Executability | P06-T01 dependencies, removals, checks, and validation environment | medium (direct) | Complete | 1 adopted; 0 rejected |
| Risk | P06-T01 removals, shared helpers, evidence reuse, and documentation updates | medium (direct) | Complete | 0 adopted; 0 rejected |

## Coverage Assessment

| Requirement, research, phase, or task ID | Coverage | Evidence or concern |
|---|---|---|
| Issue #47 synthetic gate criterion | Covered | `FR-001` preserves it and `FR-002` requires a fresh credential-free `sdk-gate` run. |
| Issue #47 approved Run and Evaluation criterion | Covered | The plan records the approved Run and passing protected Evaluation as a completed dependency and forbids unnecessary repeat inference. |
| Issue #47 mailbox retirement criterion | Covered | `P06-T01` removes the mailbox project and host relay, along with the coupled SDK 1 route. |
| `NFR-001` / ADR-0002 | Covered | The task requires preserving SDK 2 host-owned tools, separate token-free executor, role checks, and WSL network enforcement. |
| `P06-T01` shared SDK 2 dependencies | Partial | `SdkRuntimeGate.cs` still calls `IsolatedRun.RunsRoot` and `GateRunner.NewSecret`; both containing types are named for removal without an explicit migration in task details. |

## Verdict

* Verdict: Revise
* Rationale: The removal scope is sound, but one required SDK 2 dependency migration was not explicit in the implementation task.

## Findings

<!-- rpi:critique id=PC-001 -->
### PC-001 [Medium]: Preserve SDK 2 storage-root and secret-generation dependencies

* Related IDs: `P06-T01`, `FR-002`, `NFR-001`
* Evidence: `src/IsolatedCopilotRun/SdkRuntimeGate.cs` uses `IsolatedRun.RunsRoot` and `GateRunner.NewSecret`; the plan removes `IsolatedRun.cs` and `GateRunner.cs`.
* Concern: The plan calls out shared `RunPaths` and isolation-check helpers but does not state that the SDK 2 gate also depends on the legacy `IsolatedRun` storage-root property and `GateRunner` secret generator. Deleting those files without relocating both members breaks the retained gate.
* Impact: The supported credential-free gate, authenticated preflight, and approved Run will not build or execute after the planned removal.
* Smallest useful change: Record both shared dependencies in `P06-T01` Details and require retaining or relocating them before deleting their legacy classes.
* Action owner: Planning parent
* Exact resolving evidence: Updated plan explicitly covers both dependencies, followed by a Release build and passing `sdk-gate`.
* Decision route: Direct planner correction

## Strengths and Residual Risk

* The issue's three criteria map cleanly to the completed SDK 2 dependency and the remaining retirement task.
* The task protects the live SDK 2 path and distinguishes historical SDK 1 evidence from current behavior.
* No unresolved user decision or additional billable action is required.

## Questions or Blocking Evidence Gaps

None.

## Limitations

* The live Run and Evaluation were accepted from the prior execution summary and recorded evidence pointer; this critique did not independently reopen or recalculate those results.

## Recommended Next Action

* Highest-impact finding: `PC-001`
* Action owner: planning parent
* Smallest next action: `PC-001` is resolved in the plan's updated P06-T01 Details; proceed with implementation and verify the Release build and `sdk-gate`.
* User response required: no
