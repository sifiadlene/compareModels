<!-- markdownlint-disable-file -->
# Task Research: Persist SDK 2.x usage events as received

| Field | Value |
|---|---|
| Date | 2026-12-20 |
| Researcher / agent | RPI Research |
| Output mode | Convergence |

## Executive Summary

Record the three typed SDK events as delivered to the host's live event callback. Serializing the full SDK event, rather than calculating a summary, preserves reported values, attribution and omissions. This does not promise byte-for-byte wire JSON: SDK 2.0.16 projects live events into typed objects and only exposes exact JSON for history, which omits ephemeral usage.

## What You May Not Know

Waiting for the session to end loses `assistant.usage`. This event is live-only, even though the SDK also supports querying durable accounting totals and raw persisted events.

## Findings

### The SDK can register the live handler before it creates a session

`SessionEventOptions.OnEvent` is installed before `session.create`; the normal event subscription includes attributed sub-agent `SessionEvent` objects. Register at creation rather than reading history or installing a listener after creating the session. **Evidence-backed:** W13, W14, C11.

### SDK object fidelity is achievable without a transport interceptor

`SessionEvent.ToJson()` serializes the SDK event including its envelope. Reported zero is retained; absent nullable measurements are omitted. Raw history honors explicit nulls and unknown nested fields; the live typed API cannot recover those after projection. This limits the implementation to what the public SDK supplies to the callback. **Evidence-backed:** W14-W16, C12-C13.

### Evidence concerns belong at the existing host boundary

Only the three named SDK event variants belong in the usage artifact. Use the existing store's registered-secret guard; the SDK logs and swallows event-handler exceptions, so retention failures need an explicit check at the owner boundary. **Evidence-backed:** C11-C12, W13-W14.

## Recommendation and Alternatives

| Option | Disposition | Rationale |
|---|---|---|
| Live typed SDK callback and SDK serialization | Selected | Preserves the SDK-delivered event objects and missing/reported values without changing transports. |
| Raw event history or aggregate metrics RPC | Rejected | History misses ephemeral usage; metrics are not the events received. |
| Raw transport interception | Rejected | No public raw live hook in the pinned SDK; replacing or intercepting the connection broadens the SDK-only architecture and handles unrelated traffic. Exact wire archives are not claimed. |

## Scope and Questions

Determine how to retain the three events named in issue #46 without inventing values, for the SDK 2 Run harness. The issue is unblocked, and this work excludes the live Run migration (#47), billing calculations, and inference. The output is a recommendation for the implementation plan.

| ID | Question | Source | Status |
|---|---|---|---|
| Q9 | Where can the pinned SDK provide event payloads as they arrive? | Issue #46 and SDK 2.0.16 | Answered: live typed callback, not raw history |
| Q10 | How can persistence preserve omissions as unknown while respecting evidence controls? | Issue #46 and repository evidence conventions | Answered: serialize the SDK event and use the evidence store |

## Decisions and Feedback

| Group | Decision | Status | Owner | Evidence |
|---|---|---|---|---|
| D9 | Interpret “as received” at the SDK 2 event boundary stated by issue #46; do not claim wire-level fidelity | Resolved | Agent | Issue wording names SDK event classes and requires no invented values; W14-W16 establish the supported boundary. |
| D10 | Keep the SDK 1 production usage path and SDK 2 no-inference gate unchanged apart from registering usage retention | Resolved | Agent | C11-C12; the full production migration belongs to #47. |

## Risks and Open Questions

* The live API omits explicit nulls when serializing nullable data and may discard unrecognized nested fields before delivery. No SDK hook supports exact live wire preservation. Synthetic validation must exercise the public callback contract, not assert unsupported wire behavior.
* Capture only while the live callback is active. Issue #47 must check retention errors at the end of the real SDK 2 Run and must not rely on history to recover ephemeral events.

## Planning Readiness and Next Step

| Field | Record |
|---|---|
| Research disposition | Executed; one focused three-wave cycle |
| Decision participation | Agent-owned, automatic, no walkthrough required |
| Planning Readiness | Ready for SDK-delivered event retention; C11-C13 and W13-W16 |
| Blockers | None for the issue's SDK callback scope |
| Output mode and planning support | Convergence; supports the issue #46 plan |
| Continuation owner | Automatic RPI parent |
| Next action | Plan and critique SDK event retention and direct no-inference validation |
| Primary evidence file | `.copilot-tracking/research/2026-12-20/issue-46-research.md`, current session date |

## Research Record

### Method and Boundaries

* Focused because the three named events and pinned SDK narrow the question; direct inspection, no helpers.
* Evidence root: workspace `.copilot-tracking/research/2026-12-20/issue-46-research.md`; date from the current session clock.
* Prior knowledge: Issue #45 research stopped at Q8, C10, W12, and D8. SDK 1 still runs production; #43 proved SDK 2 can create a session without inference.

### Extensions and Participation

Use repository tracker, domain and retention conventions as scope and evidence constraints. Review and planning skills are not active during Research. Agent-owned participation continues the user's confirmed backlog delivery workflow.

### Research Cycle Log

#### Cycle 1

* Wider: Read issue #46, repository requirements/specification, current SDK gate, SDK 1 event capture and the installed SDK documentation. Both typed subscription and raw history were plausible candidates; live retention was the decisive requirement.
* Deeper: Traced the tagged SDK creation callback and JSON-RPC event dispatch, original-history implementation and generated usage DTOs. The SDK dispatches typed events and serializes nullable properties without inventing default numbers.
* Contrarian: Checked SDK runtime and observability options, tagged JSON-RPC source, public history documentation and current SDK source for a raw live hook. History lacks ephemeral usage, diagnostic logging is not an event API, and the raw transport notification handler is internal. Also verified callback exceptions do not propagate to the Run caller.
* Synthesis and re-entry: Select typed live event capture at the SDK boundary; exact original wire archive is not provided. Another cycle is not needed for the three SDK objects named by the issue.

### Evidence Log

| ID | Source | Observation |
|---|---|---|
| C11 | `src/IsolatedCopilotRun/SdkRuntimeGate.cs` `VerifySessionAsync` and `CreateSessionOptions` | SDK 2 gate creates a session without inference and owns its evidence store. |
| C12 | `src/IsolatedCopilotRun/IsolatedRun.cs` `RunSessionAsync`; `src/IsolatedCopilotRun/EvidenceStore.cs` `AppendLine` | Existing SDK 1 pattern appends SDK event JSON; store rejects registered secrets. |
| C13 | `docs/requirements.md` usage measurement; `docs/spec.md` usage and estimated costs | Missing measurements remain unavailable; ephemeral usage is persisted as it arrives. |
| W13 | [SDK 2.0.16 Types.cs](https://github.com/microsoft/copilot-sdk/blob/v2.0.16/dotnet/src/Types.cs), retrieved 2026-12-20 | Early callback is `Action<SessionEvent>`; telemetry option configures OpenTelemetry, not event streaming. |
| W14 | [SDK 2.0.16 Client.cs](https://github.com/microsoft/copilot-sdk/blob/v2.0.16/dotnet/src/Client.cs) and [Session.cs](https://github.com/microsoft/copilot-sdk/blob/v2.0.16/dotnet/src/Session.cs), retrieved 2026-12-20 | Pre-registers `OnEvent`; `session.event` arrives through typed dispatch; raw history is a separate RPC; callback errors are logged. |
| W15 | [SDK 2.0.16 SessionEvents.cs](https://github.com/microsoft/copilot-sdk/blob/v2.0.16/dotnet/src/Generated/SessionEvents.cs), retrieved 2026-12-20 | SDK event serialization includes envelope and known payload fields; nullable usage values omit nulls and retain explicit zero. |
| W16 | [SDK 2.0.16 Usage and billing](https://github.com/microsoft/copilot-sdk/blob/v2.0.16/docs/features/usage-and-billing.md), retrieved 2026-12-20 | `assistant.usage` is ephemeral and not replayed. |

### Artifact Self-Check

Both questions resolved, all three waves documented, trade-off and unsupported exact wire fidelity stated, and the only plan boundary is issue #46.
