<!-- markdownlint-disable-file -->
# RPI Plan Critique: Persist SDK 2.x usage events as received

## Metadata

* Task ID: sifiadlene/compareModels#46
* Critique date: 2026-12-20
* Plan: .copilot-tracking/plans/2026-12-20/issue-46-plan.md
* Critique execution: Complete
* Critique depth: standard
* Depth provenance: critique requested by the user; default depth
* Critique type: initial
* Earlier critique: not applicable

## Inputs and Criterion Boundary

* Criteria: persist all three named events as received and do not invent missing usage values.
* Evidence: .copilot-tracking/research/2026-12-20/issue-46-research.md, src/IsolatedCopilotRun/SdkRuntimeGate.cs, src/IsolatedCopilotRun/EvidenceStore.cs.
* Scope: D11, FR-005, FR-006, NFR-002, P02-T01 and P02-T02; SDK 2 gate only, no inference or production migration.

## Lens Assessments

| Lens | Scope | Reasoning effort and source | Status | Candidates |
|---|---|---|---|---|
| Coverage | Both issue criteria | direct | Complete | 0 adopted; both criteria have direct tests |
| Evidence | SDK serialization and lifecycle | direct | Complete | 0 adopted; live typed retention matches C11-C13 and W13-W16 |
| Executability | Callback, owner, and tests | direct | Complete | PC-001 adopted |
| Risk | Evidence integrity and boundaries | direct | Complete | PC-001 also covers teardown; 0 additional findings |

## Coverage Assessment

| Requirement or task | Coverage | Evidence or concern |
|---|---|---|
| FR-005, FR-006 | Covered | P02-T01 matches and serializes the three typed variants; P02-T02 tests their saved envelopes and absent versus zero values. |
| NFR-002 | Partial | Existing evidence guard is reused, but a gate boundary and failure-state contract need to be explicit. |

## Verdict

* Verdict: Revise.
* Rationale: Correct the retention-failure boundary before implementation. No Critical or High findings.

## Findings

<!-- rpi:critique id=PC-001 -->
### PC-001 [Medium]: Specify which retention failures the owner can observe

* Related IDs: NFR-002, P02-T01, P02-T02, W14.
* Evidence: The plan requires a gate-boundary check without defining how it observes in-flight writes. SDK 2.0.16 `Session.cs` states that `CloseEventChannel` discards queued events and does not join an admitted handler.
* Concern: Checking before teardown or assuming disposal drains the event queue can miss a failure and produce an overstated completeness claim.
* Impact: A gate that reports success may not have checked a retention failure; the next issue may reuse an unsound lifecycle assumption.
* Smallest useful change: Specify sticky, payload-free failure state and a synchronized owner check after session teardown in the no-inference gate. Limit the guarantee to writes the recorder has processed; require a delivery boundary before disposal in the future real Run.
* Action owner: Planning parent.
* Exact resolving evidence: Revised P02-T01/P02-T02 distinguish reported failures, processed writes, and SDK-queued events; tests verify that a later successful write does not clear a failure.
* Decision route: Direct planner correction.

## Strengths and Residual Risk

* The plan uses an early typed callback rather than replaying history or introducing a transport interceptor.

## Questions or Blocking Evidence Gaps

* None.

## Limitations

* No transport-level fidelity or real Run delivery claim is evaluated.

## Recommended Next Action

* Highest-impact finding: PC-001.
* Action owner: Planning parent.
* Smallest next action: Close the lifecycle ambiguity in P02-T01 and P02-T02.
* User response required: No.
