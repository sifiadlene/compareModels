<!-- markdownlint-disable-file -->
# RPI Plan: Persist SDK 2.x usage events as received

## Task Metadata

* Task ID: `sifiadlene/compareModels#46`
* Task slug: `issue-46`
* Plan date: 2026-12-20

## Executive Summary

* Bottom line: Persist the three named SDK 2 usage events from the live callback, without synthesizing missing values.
* Why this matters: The Run can retain evidence for later usage reporting without interpreting a missing measurement as a real zero.
* Planning result: Ready; the standard critique's lifecycle finding is resolved.
* Confidence and uncertainty: The supported API and JSON contract are established. Real inference and Run migration are not part of this issue.

### What You May Not Know

Live SDK events are already typed. Raw history is not an alternative for ephemeral `assistant.usage`; the plan does not promise transport-level fidelity.

## Phase Checklist

### Before

```mermaid
flowchart LR
    accTitle: SDK 2 gate before usage capture
    accDescr: The gate uses the evidence store for permission decisions but has no live usage recorder.
    subgraph gateBox["src/IsolatedCopilotRun/SdkRuntimeGate.cs"]
        gate["SdkRuntimeGate"]
    end
    subgraph evidenceBox["src/IsolatedCopilotRun"]
        store["EvidenceStore"]
    end
    gate -->|writes denial evidence through| store
```

### After

```mermaid
flowchart LR
    accTitle: SDK 2 live usage evidence
    accDescr: The SDK 2 gate registers capture for three usage events, and the recorder appends each SDK event to Run evidence.
    subgraph gateBox["src/IsolatedCopilotRun/SdkRuntimeGate.cs"]
        gate["SdkRuntimeGate sets the live callback<br/>changed - P02"]
    end
    subgraph evidenceBox["src/IsolatedCopilotRun"]
        recorder["SDK 2 usage recorder filters and appends<br/>new - P02"]
        store["EvidenceStore"]
    end
    subgraph testBox["src/IsolatedCopilotRun.Tests"]
        tests["Usage capture tests invoke SDK options<br/>new - P02"]
    end
    subgraph docsBox["docs/spec.md"]
        spec["Spec names evidence and fidelity boundary<br/>changed - P02"]
    end
    gate -->|writes denial evidence through| store
    gate -->|registers| recorder
    recorder -->|writes usage JSONL through| store
    tests -.->|exercises| gate
    classDef new stroke-dasharray: 6 4,stroke-width:2px
    classDef changed stroke-width:3px
    class recorder,tests new
    class gate,spec changed
```

The gate configures the callback before session creation. The recorder writes each matching SDK event using the existing `EvidenceStore`; tests invoke that callback directly.

<!-- rpi:phase id=P02 -->
### [x] P02: Retain SDK 2 usage at the live callback

Goals:
* Capture live SDK usage without losing ephemeral events or inventing values.

Dependencies:
* The closed issue #43 supplies the SDK 2.0.16 gate.

Changes in the map: SDK 2 gate callback, usage recorder, direct usage capture tests, and evidence spec.

<!-- rpi:task id=P02-T01 -->
#### [x] P02-T01: Register and persist the supported event variants

Goals:
* Retain an ordered SDK event record per matching live notification.

Requirements:
* FR-005, FR-006, NFR-002; ADR 0002 Decision, [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md).
* Register through `SessionEventOptions.OnEvent` before `CreateSessionAsync`; match the three SDK event classes and append their `SessionEvent.ToJson()` output to `usage.jsonl`.
* Preserve SDK event ordering, identity, attribution, and reported fields without adding defaults, reconstructing history, or deriving totals. Do not create an artifact for unrelated events.
* Refuse registered secrets as usual. Keep the first storage or serialization failure as a payload-free diagnostic. Synchronize the owning gate's failure check with capture after successful session teardown; never assume disposal drains pending callbacks.

Details:
* The SDK serializes and dispatches live callbacks in arrival order. Keep capture host-side, with no token included in the recorder's inputs. The no-inference gate checks only writes that reached the recorder. The real Run in #47 must settle delivery at its terminal boundary before checking failures and disposing. Do not claim exact raw JSON or add a transport interceptor. Document the evidence name and fidelity boundary in the usage section of the spec.

References:
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): current SDK session owner.
* [src/IsolatedCopilotRun/SdkUsageEvidence.cs](../../../src/IsolatedCopilotRun/SdkUsageEvidence.cs): live usage recorder.
* [src/IsolatedCopilotRun/EvidenceStore.cs](../../../src/IsolatedCopilotRun/EvidenceStore.cs): registered secret and JSONL boundary.
* [docs/spec.md](../../../docs/spec.md): evidence format and unknown usage.
* [.copilot-tracking/research/2026-12-20/issue-46-research.md](../../research/2026-12-20/issue-46-research.md): C11-C13, W13-W16.

Dependencies:
* None within P02.

<!-- rpi:task id=P02-T02 -->
#### [x] P02-T02: Verify SDK event fidelity and evidence failure

Goals:
* Exercise the real configured SDK callback with synthetic, non-inference events.

Requirements:
* FR-005, FR-006, NFR-002. Assert all three event types and one ignored unrelated event, delivery order, attribution and reported data, omitted measurements versus explicit numeric zero, and that a registered-secret or write failure remains visible to the owner's check after a subsequent successful write.
* Test ownership: [src/IsolatedCopilotRun.Tests/SdkUsageEvidenceTests.cs](../../../src/IsolatedCopilotRun.Tests/SdkUsageEvidenceTests.cs); adapt the existing `HostControlsTests` options construction only. No removals, at most four new test methods, no generated fixtures. Semantic coverage uses the registered callback and reads JSONL; run the existing test project in Release for regression coverage.

Details:
* Use the pinned SDK types or parse representative synthetic SDK event JSON into them. Compare against the SDK-delivered JSON, not wire serialization after SDK deserialization. Assert that the untouched SDK 1 usage tests still pass.

Guidance:
* Invoke the `Events.OnEvent` returned by `SdkRuntimeGate.CreateSessionOptions` and check `SdkUsageEvidence.ThrowIfFailed()` after writes.

References:
* [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs): existing direct SDK options and evidence tests.

Dependencies:
* P02-T01.

## User Decisions and Requirements

* Deliver this issue through implementation, critique, review, merge and evidence-backed closure under the confirmed automatic backlog workflow.
* D11: Use live SDK object fidelity and leave SDK 1, transport and inference unchanged (research D9-D10).
* Planning participation: Agent-owned; no unresolved material decision.

## Planning Readiness and Next Step

* Evidence: [.copilot-tracking/research/2026-12-20/issue-46-research.md](../../research/2026-12-20/issue-46-research.md), C11-C13 and W13-W16.
* Readiness: Ready for implementation. PC-001 resolved; no remaining decisions or blockers for this issue.

## Goals

Keep attributable SDK 2 usage available for later reporting, with omissions distinguished from actual zero.

## Scope and Non-Goals

The SDK 2 gate, direct tests, and the directly related evidence documentation. No live Run migration, aggregation, credentialed inference or transport replacement.

## Functional Requirements

* FR-005: Persist `AssistantUsageEvent`, `SessionAutoModeResolvedEvent`, and `SessionUsageCheckpointEvent` from the live SDK 2 callback.
* FR-006: Persist the SDK event itself; missing values remain unknown and explicit zeros remain reported.

## Non-Functional Requirements

* NFR-002: Use the host evidence store; do not leak registered secrets or report successful retention after a known write failure. Leave the SDK 1 production Run unchanged.

## Risks and Open Questions

| Affected task | Risk | Treatment |
|---|---|---|
| P02-T01 | Raw history omits ephemeral events; live typed SDK serialization may omit explicit nulls and unmodeled nested fields | Register early and preserve the SDK-delivered object; do not claim wire-level fidelity |
| P02-T01, P02-T02 | SDK logs callback exceptions without returning them to the caller | Make evidence failure explicit at the owner boundary and test it without inference |

## Dependencies

Issue #43 is closed. Issue #47 will reuse the recorder after replacing the SDK 1 Run; it is excluded here.

## Sources

* [Issue #46](https://github.com/sifiadlene/compareModels/issues/46).
* [docs/requirements.md](../../../docs/requirements.md): measurement and ephemeral usage retention.
* [docs/spec.md](../../../docs/spec.md): usage and estimated costs, absence and partial data.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): accepted ADR 0002; no applicable BRD or PRD found.

## Critique Disposition

Standard (default depth), requested by the user; direct four-lens pass Complete, verdict Revise. See [.copilot-tracking/reviews/plans/2026-12-20/issue-46-plan-critique.md](../../reviews/plans/2026-12-20/issue-46-plan-critique.md).

| Finding | Disposition | Resolution |
|---|---|---|
| PC-001 | Resolved | P02-T01 defines sticky sanitized failure and a synchronized check, not an SDK queue drain. P02-T02 tests that subsequent successful writes do not erase a failure. |

## Artifact Self-Check

One phase covers both criteria; the reference, ownership, and test boundaries are explicit. Diagram inspected as source.

## Follow-Up Items

None.

## Handoff

Implementation complete. Review [.copilot-tracking/changes/2026-12-20/issue-46-changes.md](../../changes/2026-12-20/issue-46-changes.md) against the plan and issue.
