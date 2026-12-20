<!-- markdownlint-disable-file -->
# RPI Plan: Prove executor-container task-network enforcement

## Task Metadata

* Task ID: `sifiadlene/compareModels#48`
* Task slug: `issue-48`
* Plan date: 2026-12-20

## Executive Summary

* Prove blocked and unrestricted executor traffic through the actual host-owned shell handler without inference, using a Windows loopback endpoint controlled by the fixture.
* Keep `allowlisted` blocked at the task loader, and report the policy as Unsupported. Verify the SDK/runtime/protocol in a companion no-inference gate.
* Planning participation is agent-owned; standard critique complete and both findings resolved. Live results and paired version evidence are recorded in the changes log.

### What You May Not Know

The existing synthetic network gate bypasses the host tool. The new test must show the handler itself reached an endpoint in `Bridged` and could not reach that same endpoint in `None`.

## Phase Checklist

### Before

```mermaid
flowchart LR
    loader["Task loader: generic rejection"]
    handler["HostTools shell handler"]
    modes["WSL executor modes"]
    listener["Controlled Windows loopback endpoint"]
    gate["Existing synthetic gate"]
    handler -->|runs in| modes
    gate -->|probes| listener
```

### After

```mermaid
flowchart LR
    loader["Task loader: explicit Unsupported<br/>changed - P03"]
    handler["HostTools shell handler"]
    modes["WSL executor modes"]
    listener["Controlled Windows loopback endpoint"]
    gate["Existing synthetic gate"]
    proof["Opt-in handler networking proof<br/>new - P03"]
    handler -->|runs in| modes
    gate -->|probes| listener
    proof -->|calls| handler
    proof -->|observes request at| listener
    classDef marked stroke-width:3px
    class loader,proof marked
```

The existing gate is unchanged. The opt-in tests use the real handler, the executor network setting, and a separate listener observation.

<!-- rpi:phase id=P03 -->
### [x] P03: Verify the executor network policy through the shipped handler

Goals:
* Establish that `None` blocks a controlled endpoint and `Bridged` reaches it through the same tool, without inference.

Dependencies:
* #44 closed with host handlers and confinement. The SDK 2 runtime gate and loopback fixture already exist.

Changes in the map: explicit task-loader diagnostic and opt-in handler networking proof.

<!-- rpi:task id=P03-T01 -->
#### [x] P03-T01: Reject the unsupported policy explicitly

Goals:
* Keep `allowlisted` blocked before any executor or image startup and identify it as Unsupported.

Requirements:
* FR-008; ADR 0002 Consequences, [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md).
* `TaskDefinition.Load` must reject allowlisted tasks explicitly and continue rejecting arbitrary invalid policies. One direct default test verifies the loader rejection.

Details:
* A fixed diagnostic distinguishes the known unsupported policy without adding another accepted network option or changing where validation runs.

References:
* [src/IsolatedCopilotRun/TaskDefinition.cs](../../../src/IsolatedCopilotRun/TaskDefinition.cs), [src/IsolatedCopilotRun/IsolatedRun.cs](../../../src/IsolatedCopilotRun/IsolatedRun.cs).

Dependencies:
* None within P03.

<!-- rpi:task id=P03-T02 -->
#### [x] P03-T02: Prove network reachability and record exact versions

Goals:
* Demonstrate correct effective network behavior through the actual host-owned shell tool against a locally managed endpoint.

Requirements:
* FR-007, NFR-003; ADR 0002 Decision, [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md).
* Start token-free executors in `Bridged` and `None`, verify their effective network settings, and call `HostToolHandlers.BashAsync` in each. Use two ephemeral loopback-only HTTP listeners: the permitted target must be reachable under `Bridged`; the denied target must also be reachable under `Bridged` immediately before and after testing that `None` cannot reach it at the same validated numeric address and port. Each positive requires listener acceptance; the negative requires no listener acceptance.
* Distinguish an executed TCP denial from handler rejection, an absent listener, invalid DNS resolution, missing tool, or execution timeout. Use bounded waits and reliable fixture cleanup.
* Test ownership: one new opt-in test in `HostToolsNetworkTests.cs` and one direct task loader test in `HostControlsTests.cs`; no removals, no generated fixtures. Run the Release project and the opt-in test on this Windows/WSL host, retaining test diagnostics in TRX under session artifacts. Run `IsolatedCopilotRun sdk-gate` from the same Release build; keep its `sdk-gate.json` and verify its WSL and Windows observations match the test. In acceptance evidence, report SDK/runtime/protocol as values observed by that companion gate, not as executor properties. No live model call is authorized.

Details:
* Reuse the pinned executor image setup, an ephemeral loopback-only `LoopbackEndpoint`, `WslFact`, and `Wsl.CreateRoleContainer`. The existing lower-level checks stay intact. The endpoint is permitted from `Bridged` and denied from `None`; this is not selective filtering within `Bridged`.

References:
* [src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs), [src/WslContainerFeasibility.Core/LoopbackEndpoint.cs](../../../src/WslContainerFeasibility.Core/LoopbackEndpoint.cs), [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs).

Dependencies:
* P03-T01.

## User Decisions and Requirements

* Complete [issue #48](https://github.com/sifiadlene/compareModels/issues/48) under the sequential backlog workflow.
* Carry D12-D13: test controlled local endpoints, preserve fail-closed unsupported policy, and do not run inference.

## Planning Readiness and Next Step

* Implemented and ready for acceptance review. The standard critique is complete and its findings resolved; C14-C19 established the validation path. See [.copilot-tracking/changes/2026-12-20/issue-48-changes.md](../../changes/2026-12-20/issue-48-changes.md).

## Goals and Scope

The Windows executor integration test, task-loader diagnostic and direct regression test, and exact version evidence. Do not change existing deployment, SDK or network selection, implement an allowlist, or probe external hosts.

## Functional and Non-Functional Requirements

* FR-007: Prove both executor network modes through the host tool.
* FR-008: Report allowlisted policy as Unsupported and block the Run.
* NFR-003: Record SDK, runtime, protocol, WSL, and Windows version evidence without inference.

## Risks and Dependencies

| Task | Risk | Treatment |
|---|---|---|
| P03-T02 | A dead listener or failed command looks like isolation | Numeric address, same command, native mode inspection and before/after positive requests |
| P03-T02 | Pinned runtime or WSL service cannot start | Record failure separately; do not close issue without live proof and exact version evidence |

## Sources

* [.copilot-tracking/research/2026-12-20/issue-48-research.md](../../research/2026-12-20/issue-48-research.md), C14-C19, D12-D13.
* [docs/adr/0002-wsl-containers-and-copilot-sdk-only.md](../../../docs/adr/0002-wsl-containers-and-copilot-sdk-only.md), Decision and Consequences; accepted.

## Critique Disposition

Standard by default and requested by the user; Complete, Revise. Direct four-lens pass. See [.copilot-tracking/reviews/plans/2026-12-20/issue-48-plan-critique.md](../../reviews/plans/2026-12-20/issue-48-plan-critique.md).

| Finding | Disposition | Resolution |
|---|---|---|
| PC-002 | Resolved | Two controlled endpoints, including a proven-live negative target, now required by P03-T02 |
| PC-003 | Resolved | P03-T02 requires paired TRX and verified SDK gate JSON from the same host and build |

## Follow-Up Items

* #49 owns enforceable allowlist proof. #47 owns the explicitly approved live SDK 2 Run.
