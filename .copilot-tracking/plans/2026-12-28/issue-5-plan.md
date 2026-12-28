<!-- markdownlint-disable-file -->
# RPI Plan: Prove network and MCP enforcement on MXC WSLc

## Task Metadata

* Task ID: `sifiadlene/compareModels#5`
* Task slug: `issue-5`
* Plan date: 2026-12-28

## Executive Summary

* Bottom line: none of the four acceptance criteria of #5 are met today. The app's executor, Copilot agent, and protected Evaluation still run on native `Microsoft.WSL.Containers`, the agent has unrestricted bridged egress, and the SDK gate never asks the runtime for its MCP state. The plan moves those three roles onto MXC WSLc, puts the agent behind the #49 allowlist proxy, adds MCP and pre-initialization tool checks to the credential-free gate, and records required Windows/WSLc results on the delivery revision.
* Why this matters: #70 (authenticated Run) and #11 (optional networking and MCP) are blocked on this credential-free proof. ADR 0003 rejects native-WSL evidence as proof of the MXC path.
* Planning result: Complete. The standard critique returned Revise with 21 findings (5 High), and all of them are resolved in this revision. D1 is settled (migrate in place). Implementation is gated by the P01 feasibility spike, whose outcomes are recorded before P02 starts.
* Confidence and uncertainty: high on the gaps (each one was read in code). Medium on feasibility: the MXC 1.3.0 lifecycle API (`MxcLifecycle.ProvisionContainer` and `SpawnInContainer`) and the Copilot SDK transports (`ForTcp`, `ForSpawnedStdio`) exist, but nobody has yet checked that a persistent executor, a reachable runtime under denied ingress, and a verifiable workspace share actually work on WSLc.

### What You May Not Know

* **#49 used a standalone fixture.** [src/MxcTaskNetwork](../../../src/MxcTaskNetwork) only ran one-shot `alpine` and `busybox` workloads that stood in for the app's roles. [src/IsolatedCopilotRun](../../../src/IsolatedCopilotRun) does not reference `Microsoft.Mxc.Sdk` at all, and it still pulls in `Microsoft.WSL.Containers` indirectly through `WslContainerFeasibility.Core`.
* **Under MXC, the Windows SDK client has no proven way to reach the agent runtime.** Today it connects through a bridged port mapping. MXC's `WslcPortMapping` exists only on the one-shot path, has no bind address, and earlier research says to request no port mappings. The default is therefore `RuntimeConnection.ForSpawnedStdio` relayed through the stdio of an `MxcContainer.Spawn` process. P01 confirms it.
* **MXC hides container inspection.** The current privilege and network-mode checks rely on `Container.Inspect`; mounts are already checked in the guest. On MXC, all of these become in-guest probes plus observations at the destination.
* **The workspace share is not proven.** MXC maps granted folders to `/mnt/<drive>/...`, and earlier research could not independently tie a share back to its exact Windows folder. The executor must either prove the share with a canary round trip or keep its workspace inside the container.
* **The SDK exposes session MCP calls that the gate does not use yet:** `Rpc.Mcp.ListAsync`, `ListConfiguredAsync`, and `GetConfigStateAsync`.

## Phase Checklist

### Before

```mermaid
flowchart LR
    accTitle: Before: app roles run on native WSL containers
    accDescr: The SDK gate hosts the executor, agent and evaluation through native WSL helpers; the agent has bridged egress and the gate checks tools only after initialization.
    subgraph icr["`<code>src/IsolatedCopilotRun/</code>`"]
        gate["`**<code>SdkRuntimeGate</code>**
        changed · P02, P05`"]
        tools["`**<code>HostToolHandlers</code>**
        changed · P02`"]
        eval["`**<code>ProtectedSlugifyEvaluation</code>**
        changed · P02`"]
        wsl["`**<code>Wsl</code> native helpers**
        removed · P02`"]
    end
    native["`<code>Microsoft.WSL.Containers</code>`"]
    gate -->|hosts roles through| wsl
    tools -->|dispatches through| wsl
    eval -->|runs through| wsl
    wsl -->|creates containers in| native
    classDef changed stroke-width:3px
    classDef removed stroke-dasharray: 2 3,stroke-width:2px
    class gate,tools,eval changed
    class wsl removed
```

### After

```mermaid
flowchart LR
    accTitle: After: app roles run on MXC WSLc with the agent behind the allowlist proxy
    accDescr: The SDK gate hosts the executor, agent and evaluation through new MXC role helpers; the agent is relayed to the allowlist proxy and the gate checks tools and MCP before and after initialization.
    subgraph tests["`<code>src/IsolatedCopilotRun.Tests/</code>`"]
        nettest["`**<code>HostToolsNetworkTests</code>**
        proves executor and agent egress
        changed · P03, P04`"]
    end
    subgraph icr["`<code>src/IsolatedCopilotRun/</code>`"]
        gate["`**<code>SdkRuntimeGate</code>**
        gates MXC roles, tools and MCP
        changed · P02, P05`"]
        tools["`**<code>HostToolHandlers</code>**
        dispatches to the MXC executor
        changed · P02`"]
        eval["`**<code>ProtectedSlugifyEvaluation</code>**
        runs as a one-shot MXC workload
        changed · P02`"]
        roles["`**<code>MxcRoles</code>**
        provisions, spawns, cleans up
        new · P02`"]
    end
    subgraph net["`<code>src/MxcTaskNetwork/</code>`"]
        proxy["`<code>AllowlistProxy</code>, <code>TaskNetworkPolicy</code>`"]
    end
    mxc["`<code>Microsoft.Mxc.Sdk</code> WSLc`"]
    nettest -.->|checks| tools
    nettest -.->|checks| roles
    gate -->|hosts roles through| roles
    tools -->|dispatches through| roles
    eval -->|runs through| roles
    roles -->|relays agent egress to| proxy
    roles -->|provisions workloads in| mxc
    classDef new stroke-dasharray: 6 4,stroke-width:2px
    classDef changed stroke-width:3px
    class roles new
    class gate,tools,eval,nettest changed
```

Key: arrows point from a part to what it uses; dotted arrows, tests and docs; dashed border, new; thick border, changed; dotted border, removed, in Before only; each tag names the phases that make the change.

`SdkRuntimeGate`, `HostToolHandlers`, and `ProtectedSlugifyEvaluation` stop using the native `Wsl` helpers and host their roles through the new `MxcRoles` (P02). `MxcRoles` provisions WSLc workloads and sends the agent's egress through the existing `AllowlistProxy` (P02). The gate also checks MCP state and tools before and after initialization (P05), and `HostToolsNetworkTests` proves both the executor and agent network boundaries (P03, P04). Rendering was not checked in a preview.

<!-- rpi:phase id=P01 -->
### [x] P01: Confirm that MXC 1.3.0 can host the app's three roles

Goals:
* Settle the three unproven platform behaviors (persistent executor, runtime transport under denied ingress, workspace share) with credential-free synthetic observations before any production change. This matters because each one decides whether the later phases are possible or need a new design.

Dependencies:
* None

Changes in the map: none (spike evidence only)

<!-- rpi:task id=P01-T01 -->
#### [x] P01-T01: Prove a persistent, non-root MXC executor with repeated spawns

Goals:
* One provisioned WSLc container accepts several `SpawnInContainer` calls over time, runs each as UID/GID 1000 with zero capabilities and `NoNewPrivs=1` through `drop-workload`, survives a killed process, and leaves no container or session after `StopContainer` and `DeprovisionContainer`.

Requirements:
* FR-001, NFR-002, NFR-003; ADR 0003 Decision (`docs/adr/0003-mxc-wslc-and-copilot-sdk.md`).
* Research: `MxcLifecycle` API reflected from `Microsoft.Mxc.Sdk` 1.3.0; Privileges and Lifecycle rows in [docs/research/mxc-wslc-protected-evaluation.md](../../../docs/research/mxc-wslc-protected-evaluation.md).
* Runs as an opt-in test gated by `COMPAREMODELS_WSL_TESTS`. It passes only if every stated observation holds. It records how long provisioning, spawning, killing, and deprovisioning take, so P02 can set its time limits from them (PC-020).
* Before P02 starts, the pass or fail outcome and the measurements are saved in `.copilot-tracking/changes/2026-12-28/issue-5-changes.md`. A failure stops P02 and returns to planning (PC-021).

Details:
* `ExecutionRequest` has no user field, so the trusted `drop-workload` wrapper is still needed. Verify the effective identity in the guest, as the 1.1.0 spike did.
* Load the image through `WslcProvisionRequest.ImageTarPath` from the existing `RunImages` archive. A cache miss under denied egress must be refused, not pulled.
* Write the observations as a new section of [docs/adr/0003-mxc-wslc-and-copilot-sdk.md](../../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md) (see P06-T02). Do not create a separate spike project.

References:
* [src/IsolatedCopilotRun/Wsl.cs](../../../src/IsolatedCopilotRun/Wsl.cs): current role, process, and kill semantics to reproduce.
* [src/IsolatedCopilotRun/images/drop-workload](../../../src/IsolatedCopilotRun/images/drop-workload): privilege-drop wrapper.
* [src/MxcTaskNetwork.Tests/TaskNetworkTests.cs](../../../src/MxcTaskNetwork.Tests/TaskNetworkTests.cs): MXC request and test-gating pattern.

Dependencies:
* None

<!-- rpi:task id=P01-T02 -->
#### [x] P01-T02: Pick the agent-runtime transport under the agent network policy

Goals:
* A Windows `CopilotClient` in Empty mode completes `GetStatusAsync` against the runtime inside a one-shot agent workload. That workload is started with `MxcContainer.Spawn`, and its `ContainerRequest.Network` is `TaskNetworkPolicy.Allowlisted(proxy)`. The workload still has no direct route out.

Requirements:
* FR-002, NFR-001; decision D2.
* Contract: whichever transport is chosen must not widen the agent's egress, and must not add an ingress path that other host processes can use without the connection token.
* Runs as an opt-in test gated by `COMPAREMODELS_WSL_TESTS`. The outcome, and the D2 choice, are saved in the changes record and in the D2 row before P02 starts (PC-021).

Details:
* Default (D2 Option B): `RuntimeConnection.ForSpawnedStdio`. The process it spawns is a small trusted relay that bridges its own stdio to the streams of the `MxcContainer.Spawn` process. This needs no ingress and no port mapping, which matches the research's "request no proxy or port mappings" (PC-010, PC-015).
* Option A applies only if B fails: `Containment.Wslc.PortMappings` with `RuntimeConnection.ForTcp`. `WslcPortMapping` has no bind address, so A passes only if all of the following hold: the listen address is recorded, the mapping is unreachable from a non-loopback host IPv4 address, and ingress and host loopback stay denied (PC-015).
* `WslcProvisionRequest` has no port mappings. The agent therefore stays on the one-shot `MxcContainer.Spawn` path, as #5 requires.

References:
* [docs/research/mxc-wslc-protected-evaluation.md](../../../docs/research/mxc-wslc-protected-evaluation.md): the Network row says to deny ingress and host loopback and to request no port mappings.
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): current `socat` relay and `ForTcp` connection.
* [src/MxcTaskNetwork/TaskNetworkPolicy.cs](../../../src/MxcTaskNetwork/TaskNetworkPolicy.cs): allowlisted policy shape.

Dependencies:
* None

<!-- rpi:task id=P01-T03 -->
#### [x] P01-T03: Decide how the executor reaches the workspace

Goals:
* The executor writes into a workspace that the host can read and verify, and the host has evidence that the share goes to the intended folder and nowhere else. Or the plan records that the workspace stays inside the container and is captured afterwards.

Requirements:
* FR-001, NFR-002; decision D3.
* Option A passes only if every check below holds. Otherwise D3 takes Option B (PC-005):
  * A host-to-guest canary and a guest-to-host canary both arrive.
  * A host canary outside the grant cannot be seen.
  * A symlink or hard link created in the guest inside the share, pointing at that outside canary, does not expose it on either side.
* Runs as an opt-in test gated by `COMPAREMODELS_WSL_TESTS`. The outcome and the D3 choice are saved in the changes record and the D3 row before P02 starts (PC-021).

Details:
* Option A: grant one read-write folder through `FilesystemPolicy.ReadwritePaths`. If MXC mounts it at `/mnt/<drive>/...`, either bind or symlink it to `/workspace` inside the guest, or parameterize `PermissionPolicy.Workspace` and `confine-workspace`. Record which.
* Option B: keep the workspace inside the container (the mountless pattern from the protected-Evaluation research). Seed it through process stdin as a tar stream, and capture it the same way. `VerifyLocalDispatchAsync` then checks the captured tar instead of a host file. The P03 and P05 tasks need no other change, because they observe only tool results and listeners (PC-008).

References:
* [docs/research/mxc-wslc-protected-evaluation.md](../../../docs/research/mxc-wslc-protected-evaluation.md): mount-source investigation and mountless alternative.
* [src/IsolatedCopilotRun/PermissionPolicy.cs](../../../src/IsolatedCopilotRun/PermissionPolicy.cs), [src/IsolatedCopilotRun/images/confine-workspace](../../../src/IsolatedCopilotRun/images/confine-workspace).

Dependencies:
* None

<!-- rpi:phase id=P02 -->
### [x] P02: Host the executor, agent, and Evaluation on MXC WSLc

Goals:
* The `sdk-gate` path (and every other `IsolatedCopilotRun` command, per D1) provisions its roles only through MXC WSLc and refuses to start when MXC 1.3.0 WSLc is unavailable. This matters because AC4 forbids any direct WSL, host, or unsandboxed fallback.

Dependencies:
* P01

Changes in the map: new `MxcRoles`; changed `SdkRuntimeGate`, `HostToolHandlers`, and `ProtectedSlugifyEvaluation`; removes the native `Wsl` helpers from `IsolatedCopilotRun`.

<!-- rpi:task id=P02-T01 -->
#### [x] P02-T01: Add MXC role hosting and executor dispatch

Goals:
* A new `MxcRoles` type hosts three roles, each with verified cleanup:
  * The persistent executor, through `MxcLifecycle.ProvisionContainer` with a `WslcProvisionRequest.Network` that denies egress, ingress, and host loopback and has no proxy, then `SpawnInContainer` per tool call.
  * The one-shot agent, through `MxcContainer.Spawn` with `ContainerRequest.Network = TaskNetworkPolicy.Allowlisted(proxy)` and an app-owned `AllowlistProxy`.
  * One-shot Evaluation, with network denied and no mounts.
* `HostToolHandlers` gets an executor runner backed by `SpawnInContainer` that keeps today's timeout, oversize, kill, and poisoning behavior (PC-015).

Requirements:
* FR-001, FR-002, NFR-002, NFR-003, NFR-004; ADR 0003 Decision (`docs/adr/0003-mxc-wslc-and-copilot-sdk.md`); decisions D1, D2, D3.
* `TaskNetworkPolicy.GetUnsupportedReason()` returning non-null blocks the command before any workload starts.
* Every container ID and storage path carries a unique `cm5-<runId>` prefix, and cleanup acts only on that run's prefix. At startup, the command returns `Blocked` if any `cm5-` resource from an earlier run still exists; it neither reuses nor deletes it (PC-006).
* Time limits come from the durations measured in P01-T01 (PC-020).

Details:
* `HostToolHandlers` already takes an `ExecutorToolRunner` delegate and a kill callback, so only the `ForExecutor` factory changes. The six tool scripts stay the same.
* Add a project reference from `IsolatedCopilotRun` to `MxcTaskNetwork` and reuse `AllowlistProxy` and `TaskNetworkPolicy`; do not copy them.
* `Wsl` member inventory (PC-019):
  * Keep as constants or scripts: `OutputLimit`, `WorkloadEnvironment`, `CountWorkloadProcesses`.
  * `MxcRoles` replaces: `RunExecutorToolAsync`, `KillWorkloadAsync`, `ProbeAsync`, `WorkloadProbeAsync`, `StartWorkloadAsync`.
  * Remove with no replacement: `StartSession`, `LoadImageAsync`, `CreateRoleContainer`, `Inspect`, `VerifyHostMountsAsync`, `VerifySessionTerminatedAsync`, `Capabilities`. MXC owns sessions; the image comes from `ImageTarPath`; checks move into in-guest probes.
* `wslc build` and `wslc save` in `RunImages` stay as host-side image preparation only. Remove `wslc system session run` from `IsolationChecks`; no role is hosted or inspected through the `wslc` CLI (PC-019).
* Replace the `Container.Inspect` checks in [src/IsolatedCopilotRun/IsolationChecks.cs](../../../src/IsolatedCopilotRun/IsolationChecks.cs) with in-guest probes: identity, capabilities, `NoNewPrivs`, mount table, interfaces, routes, and process visibility between roles.
* If D3 is Option B, the executor workspace is seeded and captured through tar over stdin, as P01-T03 describes (PC-008).
* Keep the existing unit tests in [src/IsolatedCopilotRun.Tests/HostToolHandlersTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolHandlersTests.cs) passing without changes. They use fake runners.

Guidance:
* P01-T01 showed that `MxcProcess.Kill()` does not end a WSLc lifecycle exec and that a second exec in flight loses the sandbox. Wrap each tool exec in-guest: `timeout -s KILL <limit> /opt/sandbox/drop-workload …; rc=$?; /opt/sandbox/drop-workload /bin/sh -c 'kill -KILL -1'`, keep execs serialized, and treat a host-side overrun or cancellation as fatal: stop and deprovision the executor and poison the handlers. Measured costs: spawn 100 to 280 ms, provision up to 12 s cold, stop plus deprovision about 10 s. The working pattern is in [src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs](../../../src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs).
* Agent (D2): copy the relay script and loopback pump from `AgentRuntime_IsReachableOverStdioRelayUnderAllowlistedPolicy`. Export `HOME`, `PATH`, and `LANG` in the script (`ContainerRequest.Environment` is not applied), send the token as the first stdin line, and keep stdout silent until then. Run the wrong-token and reconnect checks against a second agent workload, because each workload's stdio carries one connection. Allow about 35 s for agent spawn.
* Executor workspace (D3 Option B): after `StartContainer`, run `mkdir -p /workspace && chown 1000:1000 /workspace` as root, seed with a tar on exec stdin (`drop-workload tar -x`), and capture with `drop-workload tar -c` on exec stdout; see `MountlessExecutorWorkspace_SeedsAndCapturesThroughTar`. `VerifyLocalDispatchAsync` then reads the captured tar instead of a host file.

References:
* [src/IsolatedCopilotRun/HostTools.cs](../../../src/IsolatedCopilotRun/HostTools.cs), [src/IsolatedCopilotRun/Wsl.cs](../../../src/IsolatedCopilotRun/Wsl.cs), [src/IsolatedCopilotRun/IsolationChecks.cs](../../../src/IsolatedCopilotRun/IsolationChecks.cs).
* [src/MxcTaskNetwork/AllowlistProxy.cs](../../../src/MxcTaskNetwork/AllowlistProxy.cs).

Dependencies:
* P01-T01, P01-T02, P01-T03

<!-- rpi:task id=P02-T02 -->
#### [x] P02-T02: Move the gate and protected Evaluation onto `MxcRoles`

Goals:
* `sdk-gate` hosts the executor and agent through `MxcRoles`, connects with the transport chosen in D2, and records every role's MXC policy plus a cleanup result (deprovisioned, proxy disposed, no leftover WSLc session, runtime endpoint closed). `ProtectedSlugifyEvaluation` runs as an MXC one-shot workload.

Requirements:
* FR-001, FR-002, FR-004, NFR-003, NFR-004; decision D1.
* Per D1, `IsolatedCopilotRun` drops its `ProjectReference` to `WslContainerFeasibility.Core`. The few non-container helpers it uses (`EvaluationOutcome`, the WSL version reader) move into `IsolatedCopilotRun`. `dotnet list src/IsolatedCopilotRun package --include-transitive` shows no `Microsoft.WSL.Containers` (PC-018). [src/WslContainerFeasibility.Core](../../../src/WslContainerFeasibility.Core) itself is left alone as historical evidence.
* A unit test with an injected unsupported-reason source shows that `sdk-gate` returns `Blocked` and starts no MXC workload or host process (PC-001).
* The Evaluation stays mountless. The single candidate file is streamed into the one-shot workload through stdin, and an in-guest check confirms that only that file and the trusted checks are present and that no host share is mounted (PC-017).

Details:
* The `sdk-preflight` and `sdk-run` paths share `VerifyInContainersAsync`, so they move too. #70 still owns their authenticated validation; #5 only needs them to build and to fail closed.
* Remove the bridged-executor positive control from the gate; P03 provides the positive control in the integration test.

Implementation note:
* Evaluation runs in a lifecycle-provisioned, mountless, network-denied MXC container rather than a one-shot workload: the candidate is streamed in as a root-owned read-only tar over exec stdin, an in-guest `find` confirms exactly `slugify.py` is present, and Python runs through the bounded executor dispatch. The wrong-token check uses a second agent workload; the reconnect check is dropped because each relay carries one connection. Under the allowlisted policy MXC binds its gateway `resolv.conf` read-only at `/etc/resolv.conf`; the agent check allows exactly that mount and fails on any other host share.

References:
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs), [src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs](../../../src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs).

Dependencies:
* P02-T01

<!-- rpi:phase id=P03 -->
### [x] P03: Prove the executor's host-tool dispatch cannot reach a denied destination

Goals:
* Satisfy AC1 using the real `HostToolHandlers.BashAsync` dispatch into the MXC executor, a reachable positive control, listener-side counts, and credential-canary absence. This matters because only destination-side evidence separates "blocked" from "the probe was broken".

Dependencies:
* P02

Changes in the map: `HostToolsNetworkTests` (executor part).

<!-- rpi:task id=P03-T01 -->
#### [x] P03-T01: Rewrite the executor network proof on MXC

Goals:
* With the gating variable set, the test shows that the blocked executor's `bash` tool fails to connect to a controlled host listener, and the listener records zero connections. A second executor provisioned the same way, but with egress allowed, reaches the same listener through the same dispatch, and the listener records the connection. Both the reported tool output and the listener observations are asserted.

Requirements:
* FR-001, NFR-001, NFR-003.
* The denied and positive-control targets are listeners the test owns, bound to a non-loopback host IPv4 address, as in #49.

Details:
* Reuse the probe script in [src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs) and the listener pattern in [src/MxcTaskNetwork.Tests/TaskNetworkTests.cs](../../../src/MxcTaskNetwork.Tests/TaskNetworkTests.cs).
* Also check that no default route or non-loopback IPv6 address exists in the blocked executor.

Implementation note:
* MXC 1.3.0 WSLc gives no default route even with `Egress=Allow`, and lifecycle provisioning rejects the proxy `runtimeConfig`. The positive control is therefore a one-shot workload of the same executor image under `TaskNetworkPolicy.Allowlisted` that reaches the same listener through the app-owned proxy, before and after the blocked executor is checked; the blocked executor fails directly, via the proxy address, and to a public address, and the listener records exactly the two control connections.

References:
* [src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs).

Dependencies:
* P02-T01

<!-- rpi:task id=P03-T02 -->
#### [x] P03-T02: Prove the executor and Evaluation never receive the agent's credential

Goals:
* A random synthetic credential canary of at least 8 characters is given only to the agent workload, through its stdin, the same way `start-runtime` receives secrets today. The executor and a `ProtectedSlugifyEvaluation` run made while the agent holds the canary both check their own environment, `/proc/*/environ`, `/proc/*/cmdline`, and filesystem from inside the workload, and the canary must not appear there or in tool outputs. A positive control finds it in the agent workload (PC-003).

Requirements:
* FR-001, NFR-001.

Details:
* `EvidenceStore.AddSecret` registers a secret of at least 8 characters, and `ContainsSecret` detects it. Evidence writes that contain a registered secret are rejected, not redacted. Register the canary so a leak into the evidence fails the run (PC-013).
* The Evaluation is one-shot, so its probe runs inside the same workload, before its checks finish.

Implementation note:
* The canary is the agent's connection token, which `start-runtime` exports to the runtime. Each role runs the same search with the canary passed as base64 and matched through a pattern file descriptor, so no probe command line or environment holds it. `MxcAgent.StartAsync` takes an optional `probe` and `ProtectedSlugifyEvaluation.EvaluateAsync` an optional `inspect` callback for this.

References:
* [src/IsolatedCopilotRun/EvidenceStore.cs](../../../src/IsolatedCopilotRun/EvidenceStore.cs), [src/IsolatedCopilotRun/images/start-runtime](../../../src/IsolatedCopilotRun/images/start-runtime).

Dependencies:
* P02-T02

<!-- rpi:phase id=P04 -->
### [x] P04: Prove the agent's scoped proxy

Goals:
* Satisfy AC2: from inside the agent workload, a controlled allowlisted fixture is reachable through the proxy; unconfigured destinations, hostnames (including real Copilot service names), and direct egress are denied. This also shows that the D2 transport did not open a path out.

Dependencies:
* P02

Changes in the map: `HostToolsNetworkTests` (agent part).

<!-- rpi:task id=P04-T01 -->
#### [x] P04-T01: Exercise the agent workload's egress through and around the proxy

Goals:
* While the runtime is running in the agent workload, probes in the same workload show: (1) the allowlisted fixture is reached through the proxy and its listener counts a hit; (2) an unconfigured IPv4 listener gets 403 and zero hits; (3) `api.githubcopilot.com` and `api.github.com` are refused as hostnames; (4) direct IPv4, IPv6, and DNS attempts that bypass the proxy fail. `AllowlistProxy.Decisions` matches all four.

Requirements:
* FR-002, NFR-001.
* No real Copilot service destination is on the allowlist. The test fails if any decision allows a destination other than the fixture.

Details:
* Follow the assertions in `WslcAllowlistTests` in [src/MxcTaskNetwork.Tests/TaskNetworkTests.cs](../../../src/MxcTaskNetwork.Tests/TaskNetworkTests.cs), but target the app's agent image and role, not `alpine`.
* The Debian agent image has only `ca-certificates` and `socat`, so `wget`, `nc`, and `nslookup` are unavailable. Write the probes with bash `/dev/tcp` (to the proxy and direct) and `getent hosts`, as P03 does, and leave the agent image unchanged. Each negative probe must tell a refusal apart from exit 127 ("command not found") (PC-016).
* Run the probes as the workload user, through the agent image's `drop-workload` wrapper.

References:
* [src/MxcTaskNetwork.Tests/TaskNetworkTests.cs](../../../src/MxcTaskNetwork.Tests/TaskNetworkTests.cs), [src/IsolatedCopilotRun/images/sdk-agent.Dockerfile](../../../src/IsolatedCopilotRun/images/sdk-agent.Dockerfile).

Dependencies:
* P02-T01

<!-- rpi:phase id=P05 -->
### [x] P05: Make the credential-free SDK gate check MCP and tools at both points

Goals:
* Satisfy AC3: the gate fails unless the tools are exactly the six app-owned ones, no runtime web tool is present, and zero effective local or remote MCP servers exist, both before and after `InitializeAndValidateAsync`, with no model request sent.

Dependencies:
* P02

Changes in the map: `SdkRuntimeGate`.

<!-- rpi:task id=P05-T01 -->
#### [x] P05-T01: Add MCP-state and pre-initialization tool checks

Goals:
* Before and after tool initialization, the gate records and verifies that `session.Rpc.Mcp.ListConfiguredAsync` and `GetConfigStateAsync` report zero servers. Both calls read the configuration without starting any server. Only after both report zero does the gate call `ListAsync` as a confirmation; it may start servers on a cache miss, so it cannot be the primary check (PC-009). The gate also verifies the tool metadata. A pure `VerifyMcp` function gets the same unit-test treatment that `VerifyTools` has.

Requirements:
* FR-003, NFR-001.
* Fail closed: if an RPC is unavailable or its result cannot be read, the gate fails rather than counting zero servers.
* Before initialization, the metadata must contain no tool that is not host-owned, no web tool, and no MCP tool. It may be empty, because the runtime has not built its tools yet, or it may be exactly the six; the gate records which. After initialization, it must be exactly the six (PC-004).

Details:
* Today the gate calls `GetCurrentMetadataAsync` only after `InitializeAndValidateAsync`. `VerifyTools` rejects tools that are not host-owned, including `web_fetch`.
* Add the `VerifyMcp` unit cases to [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs), next to the `VerifyTools` cases. Cover: empty passes; one local server fails; one remote server fails; a disabled-but-configured server fails; a null result fails.

Implementation note:
* `McpApi.GetConfigStateAsync` is `internal` in `Microsoft.Copilot.SDK` 2.0.16. The gate uses the public `ListConfiguredAsync` (effective configuration, enabled or disabled, without starting servers) before and after initialization, then `ListAsync` as confirmation; `VerifyMcp` takes the configured list.

References:
* [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs): `VerifySessionAsync` and `VerifyTools`.
* `Microsoft.Copilot.Rpc.McpApi` in `Microsoft.Copilot.SDK` 2.0.16.

Dependencies:
* P02-T02

<!-- rpi:task id=P05-T02 -->
#### [x] P05-T02: Show that no model request was sent

Goals:
* The gate report shows that authentication is absent, that the runtime saw no credential, that the usage evidence contains no model-call events, and that `AllowlistProxy.Decisions` during the gate contains no Copilot service destination.

Requirements:
* FR-003, NFR-001.

Details:
* `GetAuthStatusAsync` already returns unauthenticated in gate mode. Add the usage and proxy-decision checks to the report.

References:
* [src/IsolatedCopilotRun/SdkUsageEvidence.cs](../../../src/IsolatedCopilotRun/SdkUsageEvidence.cs).

Dependencies:
* P05-T01

<!-- rpi:phase id=P06 -->
### [x] P06: Record delivery-revision evidence and update docs

Goals:
* Satisfy AC4: the required Windows/WSLc checks pass on the delivery revision with zero required skips, and the platform, policies, redacted observations, and cleanup are recorded where ADR 0003 keeps its evidence.

Dependencies:
* P03, P04, P05

Changes in the map: none (docs and evidence)

<!-- rpi:task id=P06-T01 -->
#### [x] P06-T01: Run the required checks with no skips

Goals:
* On one Windows host and one commit, `dotnet test` for `src/IsolatedCopilotRun.Tests` and `src/MxcTaskNetwork.Tests` with `COMPAREMODELS_WSL_TESTS=1` reports zero skipped tests and zero failures, and `IsolatedCopilotRun sdk-gate` reports `Passed`. The TRX summary and the redacted gate report are kept with the changes record.

Requirements:
* FR-004, NFR-003, NFR-004.
* Each integration test asserts and logs its own cleanup: every MXC container is stopped and deprovisioned, every `AllowlistProxy` is disposed, and every listener is closed (PC-002).

Details:
* An unset variable turns the WSLc tests into skips. Record the variable and the TRX skip count explicitly.
* After the run, `wslc system session list` (used only to verify) shows no resource with the `cm5-` prefix, and no runtime port is listening (PC-006).

Implementation note:
* `wslc` 3.0.5 has no `session` command. Leftovers were verified with `wslc container list --all` (empty), no running MXC daemon process, and an empty app role ledger. The isolated Run guide in `src/WslContainerFeasibility/README.md` described the same stale native-WSL roles and was updated with the overview.

References:
* [src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs): `WslFactAttribute` gating.

Dependencies:
* P03-T01, P03-T02, P04-T01, P05-T02

<!-- rpi:task id=P06-T02 -->
#### [x] P06-T02: Add the #5 evidence to ADR 0003 and fix stale native-WSL claims

Goals:
* ADR 0003 gains an "Enforcement evidence (issue #5)" section with Windows, WSL, MXC native, SDK, runtime, and protocol versions; each role's effective policy; the P01 decisions; redacted positive and denied observations; and cleanup.
* The ADR 0003 Consequences bullet about #5 is updated: #5 covers local executor, agent-proxy, and MCP enforcement, and #70 covers Copilot service connectivity and provider-hosted web (PC-007).
* [docs/project-overview.md](../../../docs/project-overview.md) no longer presents the native WSL architecture as current: the `src/IsolatedCopilotRun` row, the architecture diagram, and the "Linux container API" row (PC-011).

Requirements:
* FR-004; ADR 0003 Consequences (`docs/adr/0003-mxc-wslc-and-copilot-sdk.md`).

Details:
* Follow the format of the existing "Allowlist evidence (issue #49)" section. Never record tokens, request bodies, or headers.

References:
* [docs/adr/0003-mxc-wslc-and-copilot-sdk.md](../../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md), [docs/project-overview.md](../../../docs/project-overview.md).

Dependencies:
* P06-T01

## User Decisions and Requirements

### Confirmed User Direction

* Review what is missing to close #5, then plan it and critique the plan (user prompt, 2026-12-28).
* Prefer the smallest change that fixes the problem and avoid refactors (user memory).
* Ask for approval before publishing changes (user memory and repository instructions).
* D1 = A: migrate `IsolatedCopilotRun` role hosting to MXC in place; no native WSL path remains in it (user answer, 2026-12-28).
* Scope comes from #5: authenticated service routing, provider-hosted exclusions, and a real Run belong to #70. Optional networking, MCP, and web enablement belong to #11.

### Planning Decisions and Feedback

| Group | Decision or feedback item | Status | Owner | Rationale or input needed | Evidence | Planning impact |
|---|---|---|---|---|---|---|
| D1 | Migration scope for `IsolatedCopilotRun` | confirmed: A, migrate in place | user | User chose A on 2026-12-28 | ADR 0003 Consequences; `VerifyInContainersAsync` is shared by gate, preflight and run | P02-T01, P02-T02, FR-004 |
| D2 | Agent-runtime transport under denied ingress | confirmed by evidence: stdio relay through one-shot `MxcContainer.SpawnAsync` (in-guest `socat STDIO TCP:127.0.0.1:3000`) bridged to a single-accept Windows loopback listener, so the SDK keeps `RuntimeConnection.ForTcp`; no port mapping or ingress | agent (evidence) | P01-T02 passed: `GetStatusAsync` returned runtime 1.0.129, protocol 4, under `TaskNetworkPolicy.Allowlisted` with direct egress blocked (PC-010, PC-015) | SDK factories `ForTcp`, `ForSpawnedStdio`, `ForSpawnedTcp`, `ForInProcess`, `ForDefault`; research Network row advises no port mappings | P02-T01, P04-T01 |
| D3 | Executor workspace access | confirmed by evidence: Option B, mountless `/workspace` created in-guest, seeded and captured as tar over exec stdio | agent (evidence) | P01-T03: the share passed the canary and link checks but mounts at `/mnt/c/<host path>`; mapping it to `/workspace` needs `CAP_SYS_ADMIN` (absent) or a symlink that breaks the `realpath` and Landlock confinement, so B is used; B passed its own spike | Mount-source research shows host identity is not independently provable | P02-T01, P05-T01 |
| D4 | Executor positive control | confirmed: a second executor with egress allowed, using the same `HostToolHandlers` dispatch | agent | Matches the #48 pattern and the AC's "reachable positive control" | #48 test design | P03-T01 |

## Planning Readiness and Next Step

| Field | Record |
|---|---|
| Planning execution and readiness | Complete; Ready. P01 is a feasibility gate inside implementation. |
| Decision participation | user-owned (standalone RPI invocation) |
| Blockers | None. A failed P01 task blocks P02 and returns to planning. |
| Latest critique | [.copilot-tracking/reviews/plans/2026-12-28/issue-5-plan-critique.md](../../reviews/plans/2026-12-28/issue-5-plan-critique.md), verdict Revise; all findings resolved |
| Relevant research | Not created; the supplied ADR, research docs and code cover planning. P01 closes the remaining platform gaps with observations. |
| Plan | `.copilot-tracking/plans/2026-12-28/issue-5-plan.md` |
| Changes-record role | `.copilot-tracking/changes/2026-12-28/issue-5-changes.md` is implementation evidence |
| Continuation owner | user |
| Required gates or confirmations | P01 observations recorded before P02; approval before publishing |
| Next action | `/rpi-implement` with `.copilot-tracking/changes/2026-12-28/issue-5-changes.md` |

## Goals

* Close every #5 acceptance criterion with evidence from the app's actual WSLc roles, not stand-in fixtures.
* Leave #70 a working, credential-free MXC base to authenticate.

## Scope and Non-Goals

### In Scope

* MXC WSLc hosting for the executor, agent, and protected Evaluation; agent egress through the #49 proxy; MCP and tool gate checks; required integration evidence.

### Non-Goals

* Authenticated Copilot service routing, allowlisting real service destinations, provider-hosted web and MCP exclusions, or a real model Run (#70).
* User-configurable networking, MCP, or web (#11). Wiring `allowlisted` into Task policy stays rejected.
* Changing or removing `WslContainerFeasibility*` historical spikes.

## Functional Requirements

* FR-001: The executor's actual host-tool dispatch cannot reach a controlled denied destination; a reachable positive control and listener observations show the difference; the executor and Evaluation never receive the agent's credential. (AC1)
* FR-002: The agent workload reaches only a controlled allowlisted fixture through its scoped proxy; unconfigured destinations, real Copilot service hostnames, and direct egress are denied. (AC2)
* FR-003: The credential-free gate verifies the six app-owned tools, no runtime web tools, and zero effective MCP servers before and after tool initialization, and sends no model request. (AC3)
* FR-004: Required Windows/WSLc checks pass on the delivery revision with no required skips, with platform, policies, redacted observations, and cleanup recorded, and no direct WSL, host, or unsandboxed fallback. (AC4)

## Non-Functional Requirements

* NFR-001: No secret in evidence.
  * Objective threshold or evaluation condition: every registered secret and canary is absent from evidence files, and `SecretLeakException` never fires.
* NFR-002: Least privilege per role.
  * Objective threshold or evaluation condition: workload processes run as UID/GID 1000 with an empty capability set and `NoNewPrivs=1`, observed in the guest for every role.
* NFR-003: Fail closed.
  * Objective threshold or evaluation condition: an unsupported MXC version, an unavailable WSLc backend, an unverifiable check, or failed cleanup produces `Blocked` or `Failed`, never a fallback.
* NFR-004: Verified cleanup.
  * Objective threshold or evaluation condition: after each command or test, no app-owned WSLc container or session remains, every proxy is disposed, and no runtime port is listening.

## Risks and Open Questions

| Priority | Type | Risk, question, or planning item | Affected work | Impact | Smallest action or evidence needed | Owner |
|---|---|---|---|---|---|---|
| H | risk | `MxcLifecycle` may not support repeated `SpawnInContainer` on WSLc, or may not let a killed process be reaped | P01-T01, P02 | No persistent executor; #5's role design would need revision | P01-T01 observation | planner |
| H | risk | Neither port mapping under denied ingress nor a stdio relay may give a working runtime connection | P01-T02, P02, P04 | The agent cannot be gated under the scoped proxy | P01-T02 observation; otherwise escalate to the user with MXC upstream evidence | planner |
| M | risk | The workspace share's host source cannot be proven, or links escape it | P01-T03, P02-T01 | Fall back to mountless tar seed and capture (planned in P01-T03 and P02-T01) | P01-T03 canary and link-escape checks | planner |
| M | risk | The runtime may attempt telemetry or update calls at startup, which the proxy records as denied | P04-T01, P05-T02 | Expected noise in decisions; must not be mistaken for a model request | Classify decisions in the report | planner |
| L | gap | ADR 0003 has no `status` frontmatter (only a "Status: Accepted" section), and the repository has no `.adr-config.yml` | P01-T01, P02-T01, P06-T02 | None; the status is read from the body | None | planner |
| L | open question | MXC Required ETW telemetry state is not re-recorded for 1.3.0 | P06-T02 | ADR consequence remains partly open | Record consent and policy state read-only in the evidence | planner |

## Dependencies

* Windows host with WSL ≥ 3.0.5 and MXC native 1.3.0 reporting WSLc: required for P01 and P03 through P06.
* `Microsoft.Copilot.SDK` 2.0.16 with runtime 1.0.129 (pinned): the gate's version check.

## Sources

* Issue #5 body and acceptance criteria; related #70, #11, #49, #48, #40.
* [docs/adr/0003-mxc-wslc-and-copilot-sdk.md](../../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md): accepted decision and #49 evidence.
* [docs/research/mxc-wslc-protected-evaluation.md](../../../docs/research/mxc-wslc-protected-evaluation.md): MXC privilege, mount, and lifecycle limits.
* [docs/requirements.md](../../../docs/requirements.md) "Network and MCP boundaries": cited as product context; it has no requirement identifiers.
* Reflected `Microsoft.Mxc.Sdk` 1.3.0 (`MxcLifecycle`, `WslcProvisionRequest`, `WslcPortMapping`) and `Microsoft.Copilot.SDK` 2.0.16 (`RuntimeConnection.*`, `Rpc.McpApi`) public surfaces.
* Business-source search: looked in `docs/adr` and for `brd_id` and `prd_id` frontmatter, using the terms MXC, WSLc, network, MCP, and proxy; only ADR 0003 applies.

## Critique Disposition

* Critique setting and provenance: standard; explicit user request ("critic it"), default depth.
* Critique status: Complete
* Latest critique and verdict: [.copilot-tracking/reviews/plans/2026-12-28/issue-5-plan-critique.md](../../reviews/plans/2026-12-28/issue-5-plan-critique.md), Revise
* Earlier critiques: none
* Limitations: none

| Critique run and finding | Disposition | Action owner | Exact resolving evidence | Decision route | Plan response or residual risk |
|---|---|---|---|---|---|
| PC-001 | resolved | planning parent | P02-T02 Requirements: unit test of the unsupported path | direct planner correction | Applied |
| PC-002 | resolved | planning parent | P06-T01 Requirements: cleanup assertions in every test | direct planner correction | Applied |
| PC-003 | resolved | planning parent | P03-T02 Goals: Evaluation run with in-workload probes | direct planner correction | Applied |
| PC-004 | resolved | planning parent | P05-T01 Requirements: pre-initialization rule | direct planner correction | Applied |
| PC-005 | resolved | planning parent | P01-T03 Requirements: link-escape canaries | direct planner correction | Applied |
| PC-006 | resolved | planning parent | P02-T01 Requirements and P06-T01 Details: `cm5-` prefix, Blocked on leftovers | direct planner correction | Applied |
| PC-007 | resolved | planning parent | P06-T02 Goals: ADR consequence rescoped to #5 and #70 | direct planner correction | Applied |
| PC-008 | resolved | planning parent | P01-T03 and P02-T01 Details: Option B tar seed and capture | direct planner correction | Applied |
| PC-009 | resolved | planning parent | P05-T01 Goals: non-starting calls are the primary check | direct planner correction | Applied |
| PC-010 | resolved | planning parent | P01-T02 Details and D2: stdio relay is the default | direct planner correction | Applied |
| PC-011 | resolved | planning parent | P06-T02 Goals: retargeted to docs/project-overview.md | direct planner correction | Applied |
| PC-012 | resolved | planning parent | What You May Not Know: Inspect bullet corrected | direct planner correction | Applied |
| PC-013 | resolved | planning parent | P03-T02 Details: EvidenceStore behavior corrected | direct planner correction | Applied |
| PC-014 | resolved | planning parent | What You May Not Know and D2: busybox and ForDefault added | direct planner correction | Applied |
| PC-015 | resolved | planning parent | P01-T02 and P02-T01: API family and policy placement named | direct planner correction | Applied |
| PC-016 | resolved | planning parent | P04-T01 Details: bash and getent probes; exit 127 handled | direct planner correction | Applied |
| PC-017 | resolved | planning parent | P02-T02 Requirements: candidate streamed through stdin | direct planner correction | Applied |
| PC-018 | resolved | planning parent | P02-T02 Requirements: project reference removed, transitive check | direct planner correction | Applied |
| PC-019 | resolved | planning parent | P02-T01 Details: Wsl inventory and wslc boundary | direct planner correction | Applied |
| PC-020 | resolved | planning parent | P01-T01 and P02-T01 Requirements: measured durations set limits | direct planner correction | Applied |
| PC-021 | resolved | planning parent | P01 task Requirements: outcomes saved before P02 | direct planner correction | Applied |

## Artifact Self-Check

* [x] Executive Summary, What You May Not Know, and the Phase Checklist come first.
* [x] Every FR and NFR is cited by at least one task.
* [x] Every phase has Goals, Dependencies, and a Changes in the map line; every task has the five blocks.
* [x] Open decisions and risks name the affected tasks.
* [ ] Rendering was not checked in a preview.
* Checked sections: all
* Missing or limited sections: diagram preview

## Follow-Up Items

* None

## Handoff

* Authoritative implementation handoff: Planning Readiness and Next Step
