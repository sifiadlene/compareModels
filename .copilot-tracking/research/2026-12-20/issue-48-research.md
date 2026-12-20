<!-- markdownlint-disable-file -->
# Task Research: Prove executor-container task-network enforcement

| Field | Value |
|---|---|
| Date | 2026-12-20 |
| Output mode | Convergence |

## Executive Summary

Reuse the Windows loopback fixture and the real host-owned `bash` handler to test both executor network modes. A bridged request to the exact endpoint used in the blocked check prevents a missing listener or name lookup failure from counting as isolation.

## What You May Not Know

The existing isolation gate checks networking with a lower-level workload probe, not the new `HostToolHandlers` entry point. The first route must remain intact, but it cannot by itself close #48.

## Findings

### The existing fixture can prove reachability through the actual handler

`Wsl.StartSession` configures the Windows loopback alias. `LoopbackEndpoint` binds only IPv4 loopback at an ephemeral port and records whether it accepted a request. The opt-in test project can already access both. Choose a validated IPv4 address from the bridged executor; use the same numeric address, endpoint, and request in `None` so DNS cannot create a false pass. Confirm `bridge` and `none` in effective inspect data and validate the blocked result from both client and listener. **Evidence-backed:** C14-C17.

### Unsupported policy already fails closed but the message is generic

`TaskDefinition.Load` rejects any network value except `blocked` or `unrestricted`, before image preparation or a session. Give `allowlisted` an explicit Unsupported diagnostic and exercise that entry point without a token or WSL. Do not admit the configuration or change the accepted modes. **Evidence-backed:** C18.

### Version evidence can be collected without a model call

Record Windows and WSL versions with the integration result. Pair it with fresh `sdk-gate` evidence from the same host; the gate reads the installed SDK assembly and actual runtime/protocol status without inference. Label the SDK values as the companion gate observation, not a claim that the executor uses that SDK. **Evidence-backed:** C19. Availability confirmed for WSL 3.0.5.0 and Windows 10.0.26300.10248; no runtime execution performed during research.

## Recommendation and Alternatives

| Alternative | Disposition |
|---|---|
| Reuse the local loopback server with opt-in host handler tests and a companion no-inference SDK gate | Selected |
| Count the existing lower-level isolation gate as #48 proof | Rejected: it bypasses the handler under test |
| Use public network hosts, attempt a real Run, or implement an allowlist here | Rejected: unreliable or out of scope |

## Scope and Questions

Determine how to verify [issue #48](https://github.com/sifiadlene/compareModels/issues/48) on Windows using only a controlled local endpoint and the actual host-owned shell handler. Keep allowlisted Runs Unsupported; implementing an allowlist belongs to #49. No model inference, external target, or SDK 2 runtime migration.

| ID | Question | Status |
|---|---|---|
| Q11 | Which existing isolated fixtures can prove both executor networking modes through the host tool? | Answered: real WSL fixtures through the host handler and a Windows loopback listener |
| Q12 | Where should unsupported policy and exact version evidence be verified? | Answered: task loader plus companion runtime gate and host version output |

## Decisions and Feedback

* D12: Reuse the existing image build and `LoopbackEndpoint`; keep both reachability controls local and observe actual request delivery.
* D13: Report `allowlisted` explicitly as Unsupported while preserving the existing fail-closed gate. Retain the no-inference runtime version record separately.

## Risks and Open Questions

* A listener that never started or an invalid IP must fail the test, not be counted as blocked. Check the bridged listener before and after the negative case.
* A timeout outside the actual command, unavailable Landlock, or failure to execute the handler is not a successful denial. Require the expected negative shell outcome and zero accepted requests.
* If this host cannot build or run the test images, leave the live criterion open; synthetic or lower-level evidence is not a substitute.

## Planning Readiness and Next Step

* Research executed; focused cycle complete, direct, agent-owned.
* Ready for planning: Q11-Q12 answered, no research blocker. Live success is not yet established.
* Next: Plan and critique the opt-in test, explicit error, and version evidence.

## Research Record

### Method and Boundaries

* Focused convergence from the issue criteria and current repository, because the fixture concerns a specific handler and two declared network modes.
* Candidate sources: `HostToolsExecutorTests`, `GateRunner`, `Wsl`, `SdkRuntimeGate`, and the accepted ADR. External source only if the existing WSL consumer contract leaves a material gap.
* Primary artifact: workspace `.copilot-tracking/research/2026-12-20/issue-48-research.md`; date from the current session.
* Agent-owned automatic backlog decision mode. No intake question or helper is needed. IDs continue the #46 research and plan.

### Research Cycle Log

* Wider: Compared the host-tool fixture, production networking checks, lower-level WSL fixtures, and accepted decision.
* Deeper: Traced the explicit `None`/`Bridged` settings, loopback response signal, and rejected-policy path. Confirmed SDK/runtime/protocol can be observed in the no-inference gate.
* Contrarian: Rejected reliance on DNS, an unreachable external host, or configuration alone. Require the exact blocked target to be reachable under the bridged control. Existing synthetic checks do not cover the host tool or establish a network allowlist.
* Re-entry: None needed for planning. Only live execution will establish the boundary on this host.

### Evidence Log

| ID | Source | Observation |
|---|---|---|
| C14 | src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs | Opt-in Windows integration pattern uses a token-free executor and invokes handler entry points directly. |
| C15 | src/IsolatedCopilotRun/Wsl.cs `StartSession`, `CreateRoleContainer`; src/WslContainerFeasibility.Core/LoopbackEndpoint.cs | Explicit loopback alias, WSL network setting, loopback-only HTTP listener with bounded wait. |
| C16 | src/IsolatedCopilotRun/IsolationGate.cs `NetworkAsync`, `UnrestrictedNetworkExecutorAsync` | Existing positive control and blocked probe use lower-level execution; effective inspection shows `bridge` or `none`. |
| C17 | src/WslContainerFeasibility.Tests/WslProtectedEvaluationRunnerTests.cs | Existing Windows fixture checks the same parsed IPv4 address from both modes and observes request acceptance independently. |
| C18 | src/IsolatedCopilotRun/TaskDefinition.cs `Load`; src/IsolatedCopilotRun/IsolatedRun.cs `RunAsync`; docs/adr/0002-wsl-containers-and-copilot-sdk-only.md | Only both supported policies proceed; allowlisted is explicitly Unsupported by the accepted decision. |
| C19 | src/IsolatedCopilotRun/SdkRuntimeGate.cs `RunAsync`, `VerifySessionAsync`; src/IsolatedCopilotRun/Program.cs | No-inference `sdk-gate` records measured SDK, runtime, protocol, WSL and Windows versions. |

### Artifact Self-Check

All three waves and both questions are recorded. Findings distinguish the selected method from proof not yet run.
