# RPI Plan: Retire the superseded mailbox relay

## Task Metadata

* Task ID: `sifiadlene/compareModels#47`
* Task slug: `issue-47-mailbox-retirement`
* Plan date: 2026-12-20

## Executive Summary

Remove the superseded SDK 1 CLI and mailbox route now that the guarded SDK 2 `slugify` Run has completed with runtime tool dispatch, passing protected Evaluation, and verified cleanup. Keep the SDK 2 gate, preflight, Run, executor, evaluator, and their shared isolation checks intact; update user-facing docs to describe only the supported route.

### What You May Not Know

The old route is not just the standalone mailbox project: its `run` and `gate` commands, SDK 1 policy/runtime types, staged CLI, image recipe, and stateful gate are coupled to that relay. SDK 2 code currently reuses several isolation checks and workspace path helpers from those legacy files, so those shared helpers must remain available after the obsolete route is removed. No additional inference is needed; the accepted live-run evidence predates this code-only retirement.

## Phase Checklist

### Before

```mermaid
flowchart LR
    subgraph current["Current supported and superseded routes"]
        oldRun["run + IsolatedRun - removed P06"]
        oldAgent["SDK 1 AgentRuntime - removed P06"]
        mailbox["Mailbox MCP project + host relay - removed P06"]
        executor["Shared executor - retained"]
        sdkRun["sdk-gate / sdk-preflight / sdk-run"]
        sdkAgent["SDK 2 runtime"]
        hostTools["Host-owned tools"]
        eval["Protected Evaluation"]
        legacyGate["Stateful IsolationGate - removed P06"]
        shared["Shared isolation checks - relocated P06"]
    end
    oldRun --> oldAgent --> mailbox --> executor
    sdkRun --> sdkAgent --> hostTools --> executor
    sdkRun --> eval
    shared --> sdkRun
    classDef changed stroke-width:3px
    classDef removed stroke-dasharray:6 4,stroke-width:2px
    class oldRun,oldAgent,mailbox,legacyGate removed
    class shared changed
```

### After

```mermaid
flowchart LR
    subgraph current["SDK 2 supported route"]
        sdkRun["sdk-gate / sdk-preflight / sdk-run - retained P06"]
        sdkAgent["SDK 2 runtime - retained P06"]
        hostTools["Host-owned tools"]
        executor["Network-controlled executor"]
        eval["Protected Evaluation"]
        checks["Shared isolation checks - relocated P06"]
    end
    sdkRun --> sdkAgent --> hostTools --> executor
    sdkRun --> eval
    checks --> sdkRun
    classDef changed stroke-width:3px
    class checks changed
```

<!-- rpi:phase id=P06 -->
### [x] P06: Retire the SDK 1 mailbox path

Goals:
* Leave one documented and buildable SDK 2 route for synthetic verification, authenticated preflight, and the bounded `slugify` Run without weakening its isolation or evaluation behavior.

Dependencies:
* The approved SDK 2 `slugify` Run and protected Evaluation have passed; PR #62 and its review are merged.

Changes in the map: remove the SDK 1 `run`/`gate`, agent, mailbox and relay path; retain SDK 2 admission, host-owned tools, executor, Evaluation, and the shared checks they call.

<!-- rpi:task id=P06-T01 -->
#### [x] P06-T01: Remove the obsolete SDK 1 route and describe the SDK 2 path

Goals:
* The shipped isolated-run project exposes only the verified SDK 2 workflow, and no mailbox MCP server or host relay remains in source, build output, tests, or current-use documentation.

Requirements:
* `FR-001`: satisfy issue #47's mailbox-project-and-relay retirement criterion after the approved `slugify` Run and fresh network-less protected Evaluation passed; preserve the separately checked synthetic-gate controls.
* `NFR-001`: preserve ADR-0002 Decision (docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): use Microsoft Copilot SDK 2.x in an isolated agent container, execute model tools through host-owned tools in a separate token-free executor, and enforce networking at the WSL container boundary.
* Keep `sdk-gate`, `sdk-preflight`, and `sdk-run` functional; do not send another inference request for this retirement.
* Remove the mailbox MCP project, relay, and the superseded SDK 1 command path and all build/image/test references that exist only for that path.
* Retain shared role-privilege, process-visibility, executor-network, workspace, and cleanup checks required by SDK 2 and protected Evaluation.
* Update current-use documentation and the latest isolated-Run status so they do not direct users to retired commands or claim the mailbox path is still active; preserve explicitly historical SDK 1 feasibility evidence as historical.

Details:
* `Program.cs` exposes both SDK 2 commands and legacy `gate`/`run`. `IsolatedRun.cs`, `IsolatedEnvironment.cs`, `AgentRuntime.cs`, and `GateRunner.cs` implement the legacy route. `SdkRuntimeGate.cs` also consumes `IsolatedRun.RunsRoot`, `GateRunner.NewSecret`, and `AgentRuntime.CliPort`/`ContainerPort`; relocate the evidence root to retained run-path storage, keep secure connection-token generation in SDK 2-owned code, and retain the runtime port contract before deleting those legacy types. `IsolationGate.cs` also contains helpers called by SDK 2 code and `ProtectedSlugifyEvaluation`; remove its stateful legacy gate but retain or relocate those helpers rather than deleting their behavior.
* `RunImages.cs` stages the pinned CLI for the legacy path; its SDK 2 image-building, WSL invocation, and hashing functions are still used. Remove only CLI staging and obsolete image build inputs. `RunPaths` and `PermissionPolicy` also supply shared SDK 2 storage paths and workspace containment checks; preserve their active members while removing mailbox-only members.
* Remove SDK 1-only usage and permission implementations/tests, while retaining SDK 2 policy, usage evidence, executor, and protected Evaluation tests. Add no new test class; existing test ownership remains in `src/IsolatedCopilotRun.Tests`.
* Update `src/WslContainerFeasibility/README.md`, `docs/spec.md`, and `docs/project-overview.md` where they describe the current isolated Run, including the latest proof status. The historical Linux headless-CLI experiment and dated evidence are not current behavior and remain clearly marked as historical.
* Focused validation: Release build and test of `IsolatedCopilotRun.Tests`; credential-free `sdk-gate`; opt-in WSL tests for host tools and protected Evaluation when prerequisites are available; search for any remaining mailbox project, relay, or legacy route/build references. No new generated test targets or test removals beyond obsolete SDK 1/mailbox-specific tests.

References:
* [Issue #47](https://github.com/sifiadlene/compareModels/issues/47): remaining acceptance criterion.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md): architecture boundary.
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): supported SDK 2 gate, preflight, and Run.
* [src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs](../../../src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs): protected Evaluation that must remain unchanged in behavior.
* [src/IsolatedCopilotRun/IsolationGate.cs](../../../src/IsolatedCopilotRun/IsolationGate.cs): legacy gate plus shared SDK 2 checks.
* [src/IsolatedCopilotRun/RunImages.cs](../../../src/IsolatedCopilotRun/RunImages.cs): legacy CLI staging plus shared image builder.

Dependencies:
* None.

## User Decisions and Requirements

* Complete the issue-delivery loop: plan, critique, implement, push, create a PR, review and fix findings, merge, then update issue status only when its acceptance criteria are evidenced.
* User authorized the ongoing issue workflow. The single approved SDK 2 `slugify` Run passed; the specific mailbox-retirement criterion remains the active scope.
* The live Run is not repeated as part of this source-only retirement.

## Planning Decisions and Feedback

| Decision | Status | Owner | Rationale and impact |
|---|---|---|---|
| Remove legacy `run` and `gate` together with the mailbox project and relay | Resolved | Agent-owned | They are coupled to the retired SDK 1 runtime; leaving `run` without its relay would be broken. SDK 2 commands and checks are already the supported replacement. |
| Preserve shared isolation checks and workspace helpers | Resolved | Agent-owned | `SdkRuntimeGate` and protected Evaluation call them directly; removing them would regress the verified path. |
| Repeat a billable Run after retirement | Resolved: no | Agent-owned | The issue requires one approved Run before retirement; existing evidence satisfies it, and source retirement does not change Run behavior. |

## Planning Readiness and Next Step

Implementation and planned validation are complete. The user-approved live Run, successful protected Evaluation, and cleanup evidence satisfy the prerequisite. Standard critique completed with one Medium finding (`PC-001`), resolved by preserving the SDK 2 evidence-root and secret-generation dependencies. Release tests, the credential-free SDK gate, and all opt-in WSL checks passed; no blocker remains.

## Goals

* `FR-001`: remove the superseded mailbox MCP project and host relay after successful SDK 2 live proof.
* `FR-002`: keep the verified SDK 2 synthetic gate, preflight, guarded Run, and protected Evaluation operational.
* `NFR-001`: preserve least-privilege container roles, tool dispatch, workspace restriction, network enforcement, and cleanup checks.
* `NFR-002`: maintain accurate current-use and historical documentation.

## Scope and Non-Goals

In scope: removing SDK 1 run/gate wiring, the mailbox and relay implementation, SDK 1-specific project/package/image/test dependencies, and correcting the current SDK 2 documentation.

Out of scope: changing SDK 2 Run semantics, protected scoring, tool handlers, task behavior, network policy, comparison UI, or unrelated historical experiments.

## Risks

| Risk | Affected task | Mitigation |
|---|---|---|
| Removing a helper still used by SDK 2 or protected Evaluation | `P06-T01` | Trace SDK 2 call sites, preserve the shared helper contract, and run the SDK gate plus focused tests. |
| Stale docs or assets retain a misleading legacy invocation or outdated proof status | `P06-T01` | Search current source/docs after removal; keep only explicitly historical experiment notes and update the latest status from recorded evidence. |
| The approval evidence is confused with a second Run | `P06-T01` | Reuse the already verified `sdk-run` evidence and do not send inference during implementation or validation. |

## Sources

* User-provided issue #47 and current `gh issue view` acceptance criteria; one checked synthetic-gate criterion and two remaining acceptance criteria.
* `docs/adr/0002-wsl-containers-and-copilot-sdk-only.md`, Decision: SDK 2.x, host-owned tools, separate token-free executor, and WSL boundary networking.
* Quick business-source search: no `docs/planning` directory, BRD, or PRD was present; the cited ADR is the relevant business source.

## Critique Disposition

* Setting: `standard` (default; issue-delivery workflow).
* Status: Complete; verdict Revise. `PC-001` (Medium) resolved by adding the required `RunsRoot` and `NewSecret` migrations to `P06-T01` Details; exact evidence is the updated Details plus planned Release build and passing `sdk-gate`.
* Output: `.copilot-tracking/reviews/plans/2026-12-20/issue-47-mailbox-retirement-plan-critique.md`.

## Follow-Up Items

* None.

## Handoff

`P06-T01` is implemented and validated. Proceed to the acceptance review; reuse the approved live Run evidence and do not send inference for this source-only retirement.
