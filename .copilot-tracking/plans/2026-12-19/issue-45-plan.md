<!-- markdownlint-disable-file -->
# RPI Plan: Approve only host-owned tool permission requests

## Task Metadata

* Task ID: `sifiadlene/compareModels#45`
* Task slug: `issue-45`
* Plan date: 2026-12-19

## Executive Summary

* Bottom line: Add a separate SDK 2 permission policy that approves only the six named host-owned custom tools, constrains file reads and writes to `/workspace`, and rejects all other requests. Each rejection retains bounded diagnostic evidence without copying raw request contents or leaving requests pending.
* Why this matters: The current SDK 1 runtime and permission policy remain active until the later full SDK 2 migration; this change must not broaden that existing boundary.
* Planning result: The request-retention evidence gap is resolved, and the initial standard critique passed without findings; the plan is implementation-ready.
* Confidence and uncertainty: High confidence in SDK 2 request classification and the bounded evidence contract. Canonical path identity remains internal/experimental and must be handled fail-closed.

### What You May Not Know

* The host-owned custom tool named `bash` is distinct from an SDK shell permission request. `SkipPermission=true` can bypass the callback, and request variants can contain sensitive file or tool payloads. The approved specification requires enough evidence to explain why a competitor stopped, not an interactive approval or raw request archive; SDK `NoResult()` leaves a request pending and is not appropriate for this unattended flow.

## Phase Checklist

### Before

```mermaid
flowchart LR
    accTitle: Before: the SDK 2 gate has no permission callback
    accDescr: The SDK 2 gate writes its report to evidence, and existing tests check its metadata helpers.
    subgraph tests["`<code>src/IsolatedCopilotRun.Tests/</code>`"]
        testsPart["`**<code>HostControlsTests</code>**
        checks gate helpers
        changed · P01`"]
    end
    subgraph gate["`<code>src/IsolatedCopilotRun/SdkRuntimeGate.cs</code>`"]
        gatePart["`**<code>SdkRuntimeGate</code>**
        no permission callback
        changed · P01`"]
    end
    subgraph evidence["`<code>src/IsolatedCopilotRun/EvidenceStore.cs</code>`"]
        evidencePart["`<code>EvidenceStore</code>`"]
    end
    testsPart -.->|checks| gatePart
    gatePart -->|writes gate report to| evidencePart
    classDef changed stroke-width:3px
    class testsPart,gatePart changed
```

### After

```mermaid
flowchart LR
    accTitle: After: SDK 2 permission requests are classified and recorded safely
    accDescr: The SDK 2 gate delegates permission decisions to a typed policy and records bounded denial evidence through EvidenceStore; tests check the policy and gate wiring.
    subgraph tests["`<code>src/IsolatedCopilotRun.Tests/</code>`"]
        testsPart["`**<code>HostControlsTests</code>**
        checks policy and wiring
        changed · P01`"]
    end
    subgraph gate["`<code>src/IsolatedCopilotRun/SdkRuntimeGate.cs</code>`"]
        gatePart["`**<code>SdkRuntimeGate</code>**
        configures SDK 2 permission handling
        changed · P01`"]
    end
    subgraph policy["`<code>src/IsolatedCopilotRun/SdkPermissionPolicy.cs</code>
    new file · P01`"]
        policyPart["`**<code>SdkPermissionPolicy</code>**
        applies typed allow and deny rules
        new · P01`"]
    end
    subgraph evidence["`<code>src/IsolatedCopilotRun/EvidenceStore.cs</code>`"]
        evidencePart["`<code>EvidenceStore</code>`"]
    end
    testsPart -.->|checks| gatePart
    testsPart -.->|checks| policyPart
    gatePart -->|delegates permissions to| policyPart
    gatePart -->|writes gate report and bounded denial evidence to| evidencePart
    classDef new stroke-dasharray: 6 4,stroke-width:2px
    classDef changed stroke-width:3px
    class policy,policyPart new
    class testsPart,gatePart changed
```

Key: arrows point from a part to what it uses; dotted arrows, tests and docs; dashed border, new; thick border, changed; each tag names the phase that makes the change.

The SDK 2 gate handler delegates permission requests to the new typed policy and records bounded denial evidence through `EvidenceStore` (P01). The policy returns decisions without writing evidence; tests exercise policy decisions, the retained human-approval flag, and gate wiring without inference (P01).

<!-- rpi:phase id=P01 -->
### [x] P01: Enforce the SDK 2 permission boundary

Goals:
* Ensure SDK 2 tool execution can proceed only through approved host-owned requests and workspace-bounded file operations.

Dependencies:
* None; #43 provides the pinned SDK 2 gate and host tool declarations.

Changes in the map: Changes `SdkRuntimeGate`, adds `SdkPermissionPolicy`, and extends `HostControlsTests`.

<!-- rpi:task id=P01-T01 -->
#### [x] P01-T01: Add the typed SDK 2 permission policy

Goals:
* Make the permission decision depend on the SDK 2 request variant, exact host-tool identity, workspace path, and runtime approval policy.

Requirements:
* FR-001, FR-002, NFR-001; `Isolation, contextual state, and permissions` (`docs/requirements.md`); user stories 32-33 (`docs/spec.md`); ADR-0002 (`docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`).
* `PermissionRequestCustomTool` is the only request variant that can authorize a host tool, and only the exact six names declared in the SDK 2 gate are eligible.
* Read and write requests are eligible only when required requested and canonical paths are both present and contained in `/workspace`; sandbox-bypass or human-required requests deny.
* Shell, URL, MCP, memory, unknown variants, and unknown custom-tool names deny with `PermissionDecision.Reject`.
* Preserve the SDK 1 `PermissionPolicy` and current production callback unchanged.
* Apply research D6-D7, Q4-Q5, and W5-W11.

Details:
* The project references SDK 1.0.34 and SDK 2.0.16 side by side. Keep the SDK 2 policy in its own type so similarly named SDK 1 RPC types and existing behavior remain untouched.
* Reuse the existing workspace containment helper where its lexical rules apply, but verify the SDK 2 `ResolvedPath` before approval. Treat missing canonical identity as a denial rather than relying on a lexical path alone.
* Do not authorize a `PermissionRequestShell` based on a command or name that resembles a host custom tool. Leave `SkipPermission` disabled on all six host declarations because it can bypass the callback.

References:
* [src/IsolatedCopilotRun/PermissionPolicy.cs](../../../src/IsolatedCopilotRun/PermissionPolicy.cs): existing workspace containment behavior and SDK 1 boundary to preserve.
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): six SDK 2 host tool names and current session creation.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): ADR-0002 is the accepted SDK 2 and host-owned tool architecture.
* [docs/requirements.md](../../../docs/requirements.md): approved "Isolation, contextual state, and permissions" requires fixed permissions and retained denial evidence.
* [docs/spec.md](../../../docs/spec.md): user stories 32-33 require unattended permissions and diagnostic retention.
* `files/research/2026-12-19/issue-45-research.md` (session artifact):
  * Research Q4-Q5, D6-D7, and W5-W11 establish typed identity, path gates, approval flags, and bypass constraints.

Dependencies:
* None.

<!-- rpi:task id=P01-T02 -->
#### [x] P01-T02: Wire the SDK 2 handler and denial evidence

Goals:
* Ensure the SDK 2 gate uses the new policy and rejected requests leave durable, safe evidence.

Requirements:
* FR-001, FR-003, NFR-001; `Isolation, contextual state, and permissions` and `User experience and retained evidence` (`docs/requirements.md`); user stories 32-33 (`docs/spec.md`); ADR-0002 (`docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`).
* Register the handler through SDK 2 `SessionPermissionOptions.OnRequest`.
* Record every rejection as the following bounded contract; set `requestId` to the opaque SDK request ID when present and `null` otherwise:

  ```json
  {
    "time": "<UTC timestamp>",
    "kind": "<bounded request category>",
    "approved": false,
    "reason": "<static policy reason>",
    "requiresHumanApproval": false,
    "requestId": null
  }
  ```

* This is an example of a non-human-required rejection; `requiresHumanApproval` must reflect `PermissionInvocation.RequiresHumanApproval`, and `requestId` must contain the opaque SDK request ID when present, otherwise `null`.
* Do not persist custom-tool arguments, paths, command text, diffs, file contents, prompt context, or other SDK request/invocation fields. Return a final rejection rather than `PermissionDecision.NoResult()`.
* If rejection evidence cannot be written, surface the failure; do not approve the request or report successful handling.
* Apply research Q6, Q8, D8, W7, W9-W12, and C4, C7-C10.

Details:
* Follow the existing `IsolatedRun.OnPermission` evidence pattern and `EvidenceStore.AppendLine`; its secret scan does not scrub arbitrary request contents.
* Use fixed rejection feedback and a bounded request-kind mapping with static reason codes. The human-approval flag and optional request ID come from `PermissionInvocation`; do not copy request content into evidence or feedback.
* Keep the SDK 1 production callback and evidence behavior unchanged; this wiring is limited to the SDK 2 gate.
* `PermissionDecision.NoResult()` leaves a request pending for later resolution, which conflicts with the approved unattended permission model; return an explicit final decision.

References:
* [src/IsolatedCopilotRun/IsolatedRun.cs](../../../src/IsolatedCopilotRun/IsolatedRun.cs): existing permission callback and bounded evidence record.
* [src/IsolatedCopilotRun/EvidenceStore.cs](../../../src/IsolatedCopilotRun/EvidenceStore.cs): evidence append and registered-secret rejection behavior.
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): SDK 2 session wiring target.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): approved SDK 2 host-tool boundary.
* [docs/requirements.md](../../../docs/requirements.md): approved retention and no-interactive-approval requirements.
* [docs/spec.md](../../../docs/spec.md): user stories 32-33 define unattended execution and the diagnostic purpose of retained requests.
* `files/research/2026-12-19/issue-45-research.md` (session artifact):
  * Research Q6, Q8, D8, W7, W9-W12, and C4, C7-C10 establish the bounded record, final rejection behavior, and request payload sensitivity.

Dependencies:
* P01-T01.

<!-- rpi:task id=P01-T03 -->
#### [x] P01-T03: Test permission decisions without inference

Goals:
* Prove the allowlist, path boundary, denial evidence, and SDK 2 handler wiring using direct tests rather than model inference.

Requirements:
* FR-001-FR-004, NFR-001; `Isolation, contextual state, and permissions` and `User experience and retained evidence` (`docs/requirements.md`); user stories 32-33 (`docs/spec.md`); ADR-0002 (`docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`).
* Cover all six exact custom-tool names, unknown custom tools, a shell request even when its text names `bash`, URL, MCP, memory, unknown kinds, valid in-workspace read/write, external/traversal/missing canonical paths, sandbox bypass, and human-required decisions.
* Verify rejected requests record the bounded contract, preserve `requiresHumanApproval` and an optional opaque request ID, and omit raw args, paths, command text, diffs, file contents, and prompt context.
* Verify a human-required request is still rejected, a missing request ID is recorded as `null`, and no request is left pending.
* Verify the SDK 2 gate configures the policy and the SDK 1 path remains unchanged; do not start an inference turn.
* Apply research Q7-Q8, D8, C3-C10, and W5-W12.

Details:
* Extend the existing host-control tests with typed SDK 2 requests and focused assertions; use the current SDK 1 tests as compatibility coverage.
* Keep the test changes limited to the new permission behavior; do not add broad runtime or integration validation.

References:
* [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs): focused permission and evidence test patterns.
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): SDK 2 callback configuration under test.
* [src/IsolatedCopilotRun/IsolatedCopilotRun.csproj](../../../src/IsolatedCopilotRun/IsolatedCopilotRun.csproj): pinned side-by-side SDK dependencies.
* `files/research/2026-12-19/issue-45-research.md` (session artifact):
  * Research Q7-Q8, D8, C3-C10, and W5-W12 support direct request construction, bounded evidence, fail-closed cases, and no-inference validation.

Dependencies:
* P01-T01, P01-T02.

## User Decisions and Requirements

### Confirmed User Direction

* Complete issue #45 in the requested one-issue-at-a-time workflow: plan, critique, implement, push, create a PR, review and fix findings, merge, publish acceptance evidence, close the issue, then continue to the next eligible issue.
* The user approved the requested publication actions for this backlog sequence: “I approve eveything from now.”
* Preserve issue #45's acceptance criteria; do not expand into the separate executor, telemetry, runtime migration, or network issues.

### Planning Decisions and Feedback

| Group | Decision or feedback item | Status | Owner | Rationale or input needed | Evidence | Planning impact |
|---|---|---|---|---|---|---|
| D1 | Keep the SDK 1 production policy intact and implement the new SDK 2 permission boundary separately | Resolved | Evidence | The application still uses SDK 1 for its current Run; SDK 2 is a separate pinned dependency and gate | `src/IsolatedCopilotRun/IsolatedCopilotRun.csproj`; `AgentRuntime.CreateSessionConfig`; ADR-0002 | Avoid cross-version type confusion and defer the full runtime migration |
| D2 | Treat in-workspace reads and writes as the explicit path-bounded exception; all other non-host requests deny | Resolved | Evidence | Issue #45 excludes read/write outside `/workspace`, and the existing policy already limits those operations to the workspace | [Issue #45](https://github.com/sifiadlene/compareModels/issues/45); research D7 | FR-002 |
| D3 | Require canonical path containment and respect runtime human-approval and sandbox-bypass controls | Resolved | Evidence | SDK 2 exposes resolved paths and runtime approval flags; the resolved-path field is experimental | Research W10-W11 | FR-002; NFR-001; risk row |
| D4 | Retain enough rejected-request evidence to explain why an unattended competitor could not continue without storing sensitive request content | Resolved | Evidence | The approved spec defines diagnostic retention, while SDK 2 provides an optional request ID and `RequiresHumanApproval`; `NoResult()` leaves a request pending and conflicts with fixed unattended permissions | Research D8, Q8, C4, C7-C10, W11-W12 | FR-003 and P01-T02 use the bounded decision record; raw payloads and pending requests are excluded |

## Planning Readiness and Next Step

| Field | Record |
|---|---|
| Planning execution and readiness | Complete; Ready for implementation |
| Decision participation | Agent-owned; confirmed automatic RPI task state |
| Blockers | None |
| Latest critique | `.copilot-tracking/reviews/plans/2026-12-19/issue-45-plan-critique.md` (initial standard critique; Pass; no findings) |
| Relevant research | `files/research/2026-12-19/issue-45-research.md` (session artifact) |
| Plan | `.copilot-tracking/plans/2026-12-19/issue-45-plan.md` |
| Changes-record role | `.copilot-tracking/changes/2026-12-19/issue-45-changes.md` will be implementation evidence |
| Continuation owner | Confirmed automatic RPI Agent |
| Required gates or confirmations | No additional confirmation; publication authority is recorded in task state |
| Next action | Continue the approved issue-delivery publication workflow; P01 implementation and acceptance review are complete, and refinement finding RF-001 is resolved |

## Goals

* Approve only host-owned SDK 2 custom tools and explicitly bounded workspace file operations.
* Deny prohibited or unknown requests and produce bounded evidence explaining why a competitor could not continue.
* Prove the policy directly with SDK request variants, without model inference.

## Scope and Non-Goals

### In Scope

* A dedicated SDK 2 permission policy and its connection to the SDK 2 session configuration.
* Safe evidence for rejected permission requests.
* Focused direct tests for allowed and rejected variants, path containment, and evidence contents.

### Non-Goals

* Replacing the SDK 1 production runtime or its permission callback; the full migration is issue #47.
* Implementing executor tools (#44), usage persistence (#46), or network allowlisting (#49).
* Running model inference or changing the six host tool handlers.

## Functional Requirements

* FR-001: The SDK 2 session uses a permission handler that approves only the exact allowlisted host-owned custom-tool names.
* FR-002: The handler permits read/write requests only when every required path identity is inside `/workspace`; it rejects shell, URL, MCP, memory, unknown, sandbox-bypass, and human-required requests.
* FR-003: Every rejected request is recorded as evidence with timestamp, bounded request kind, final decision, static reason, `requiresHumanApproval`, and the opaque SDK request ID when available; raw arguments, paths, command text, diffs, file contents, prompt context, and other request/invocation fields are excluded.
* FR-004: Direct tests cover the allow/deny policy and rejection evidence without starting a model inference turn.

## Non-Functional Requirements

* NFR-001: Permission handling fails closed when request kind, tool identity, required path identity, or approval-policy state is unknown or outside the approved boundary.
  * Objective threshold or evaluation condition: No request outside the allowlist or `/workspace` exception returns an approval; all rejected requests leave a safe evidence record.
  * Operating condition or verification approach, if needed: Invoke the SDK 2 policy/handler directly with constructed permission request variants.

## Risks and Open Questions

| Priority | Type | Risk, question, or planning item | Affected work | Impact | Smallest action or evidence needed | Owner |
|---|---|---|---|---|---|---|
| High | Risk | SDK 2 `ResolvedPath` is internal/experimental and the pinned runtime may not supply reliable canonical identity | P01-T01 | Lexical path checks alone may not establish the target is inside `/workspace` | Deny file requests when canonical identity is absent or out of scope; include explicit missing-path tests | Implementation |
| Medium | Risk | Evidence could leak sensitive request data if callback values are copied without classification | P01-T02, P01-T03 | Could expose tool args, paths, command text, diffs, file contents, or prompt context | Record only the bounded FR-003 fields and verify payload absence in tests | Implementation |

## Dependencies

* Issue #43's pinned SDK 2 gate and six host tool declarations: establishes the exact version and host tool names.
* Issue #45 is unblocked after #43; no dependency on #44 is required to define the permission boundary.

## Sources

* [Issue #45](https://github.com/sifiadlene/compareModels/issues/45): acceptance criteria and scope.
* [docs/requirements.md](../../../docs/requirements.md): approved version-one requirement to deny and record out-of-policy actions and retain requests for human help.
* [docs/spec.md](../../../docs/spec.md): user stories 32-33 require unattended permissions and diagnostic retention for explaining why a competitor could not continue.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): accepted SDK 2 Empty-mode and host-owned tool boundary.
* [GLOSSARY.md](../../../GLOSSARY.md): canonical domain terms.
* `files/research/2026-12-19/issue-45-research.md` (session artifact): Research Q4-Q8, D6-D8, C3-C10, and W5-W12 establish typed identity, workspace/path gates, bounded evidence, explicit rejection, and no-pending-request behavior.
* Existing code references: [src/IsolatedCopilotRun/PermissionPolicy.cs](../../../src/IsolatedCopilotRun/PermissionPolicy.cs), [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs), [src/IsolatedCopilotRun/EvidenceStore.cs](../../../src/IsolatedCopilotRun/EvidenceStore.cs), and [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs).
* Business source search: Searched `docs/adr/` and Markdown under `docs/` for the SDK 2 permission boundary, `brd_id`, `prd_id`, status, and supersession. No `.adr-config.yml` or relevant BRD/PRD was found. The approved `docs/requirements.md`, `docs/spec.md`, and accepted ADR-0002 are relevant sources; ADR-0001 is superseded by ADR-0002.

## Critique Disposition

* Critique setting and provenance: `standard`; requested by the user for every issue.
* Critique status: complete; initial standard critique passed with no findings.
* Latest critique and verdict: `.copilot-tracking/reviews/plans/2026-12-19/issue-45-plan-critique.md` (Pass).
* Earlier critiques: none.
* Limitations: The Mermaid change map was reviewed from source but not rendered in a preview. Runtime availability of experimental `ResolvedPath` remains an implementation-time fail-closed condition.

| Critique run and finding | Disposition | Action owner | Exact resolving evidence | Decision route | Plan response or residual risk |
|---|---|---|---|---|---|

## Artifact Self-Check

* [x] Phase goals, task requirements, dependencies, references, change map, tests, and critique disposition are complete.
* [x] Business source status and search result are recorded; each relevant business source is cited by its specific identifier and committed path.
* [x] All FR/NFR identifiers are cited by active tasks.
* [x] Readiness, critique state, continuation owner, and handoff paths are current.
* Checked sections: Canonical planning state, user direction, goals, scope, requirements, phase/task blocks, map, sources, critique, and readiness.
* Missing or limited sections: The Mermaid change map was not visually previewed.

## Follow-Up Items

* None

## Handoff

* Authoritative implementation handoff: Planning Readiness and Next Step.
