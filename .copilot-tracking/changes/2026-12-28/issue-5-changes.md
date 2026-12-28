<!-- markdownlint-disable-file -->
# RPI Changes: Prove network and MCP enforcement on MXC WSLc

## Metadata

* Task ID: issue-5 (sifiadlene/compareModels#5)
* Related plan: [.copilot-tracking/plans/2026-12-28/issue-5-plan.md](../../plans/2026-12-28/issue-5-plan.md)
* Implementation date: 2026-12-28

## Execution Status

* Status: Complete
* Declared invocation scope: full plan
* Completed scope markers: P01, P01-T01, P01-T02, P01-T03, P02, P02-T01, P02-T02, P03, P03-T01, P03-T02, P04, P04-T01, P05, P05-T01, P05-T02, P06, P06-T01, P06-T02
* All remaining active-plan markers: none
* Status basis: every plan marker has completion evidence; required checks passed with no skips on commit `0a6adec`.

## Execution Summary

Host: Windows 10.0.26300.0, WSL 3.0.5.0, kernel 6.18.58.1-1, .NET SDK 10.0.405, `Microsoft.Mxc.Sdk` 1.3.0. Baseline `dotnet test src\MxcTaskNetwork.Tests` with `COMPAREMODELS_WSL_TESTS=1` passed 16/16 on rerun (the first run failed during a cold `alpine:3.22` pull).

## Completed Work

### Persistent non-root MXC executor proven, with exec constraints

* Related phase or task: P01-T01
* Files:
  * [src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs](../../../src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs)
  * [src/IsolatedCopilotRun/IsolatedCopilotRun.csproj](../../../src/IsolatedCopilotRun/IsolatedCopilotRun.csproj) (`MxcTaskNetwork` project reference)
* Behavior or functionality changed: an opt-in test provisions the executor image through `MxcLifecycle.ProvisionContainer` (`ImageTarPath`, `TaskNetworkPolicy.DenyAll`), runs repeated `SpawnInContainer`/`RunInContainerAsync` calls through `drop-workload`, bounds a runaway workload (including a `setsid` child holding stdout) with an in-guest `timeout -s KILL` plus a UID 1000 `kill -KILL -1` in the same exec, then stops and deprovisions, and proves a later exec fails.
* Observations:
  * Provision 0.4 to 12 s (cold image load is the slow end), start 0.4 to 0.9 s, spawn 100 to 280 ms, bounded runaway 3.1 s for a 3 s limit (exit 137), stop plus deprovision about 10 s.
  * Each spawn reports `uid=1000`, all capability sets zero, `NoNewPrivs=1`; `check-state` returns `STATE_OK`. Exec runs as root before `drop-workload`.
  * Only one exec may be in flight per sandbox: a concurrent exec raises `BackendError` ("already has an exec in flight") and the sandbox then reports `NotProvisioned` ("unknown sandbox").
  * `MxcProcess.Kill()` returns in about 1 ms but does not end a WSLc lifecycle exec; `WaitAsync` then times out and the sandbox is lost. This holds with no child process and with stdin disposed.
  * After stop and deprovision, a later exec throws `MxcException`.
* Validation: Passed, `dotnet test src\IsolatedCopilotRun.Tests --filter FullyQualifiedName~MxcRoleFeasibilityTests` with `COMPAREMODELS_WSL_TESTS=1` (19 s).

### Agent runtime reachable over a stdio relay under the allowlisted policy (D2)

* Related phase or task: P01-T02
* Files:
  * [src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs](../../../src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs) (`AgentRuntime_IsReachableOverStdioRelayUnderAllowlistedPolicy`)
  * [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs) (`PrepareImageAsync` made `internal` so tests can build the agent image)
* Behavior or functionality changed: an opt-in test spawns the agent image as a one-shot `MxcContainer.SpawnAsync` workload with `TaskNetworkPolicy.Allowlisted(proxy)`. The workload reads the connection token from stdin, starts `start-runtime` as UID 1000 in the background, waits for 127.0.0.1:3000, then runs `socat STDIO TCP:127.0.0.1:3000` as UID 1000. A Windows loopback listener accepts exactly one connection and pumps it to the process stdio; a `CopilotClient` in Empty mode with `RuntimeConnection.ForTcp` completes `GetStatusAsync` (runtime 1.0.129, protocol 4) and reports no authentication. After disconnect the relay ends, the workload kills UID 1000 processes and exits 0. Direct egress to 1.1.1.1:443 is blocked.
* Observations:
  * Spawn (fresh storage, image loaded from `ImageTarPath`) takes 23 to 33 s; status 0.5 to 1.3 s; exit 1.6 to 3 s after disconnect.
  * `ContainerRequest.Environment` does not reach the process (`HOME=/root`); the script must export the workload environment itself.
  * stderr written before `SpawnAsync` returns is lost; nothing reaches stdout before the token line is read, so the channel is unaffected.
  * The stdio pipe carries one connection, so the existing wrong-token and reconnect checks need a second agent workload.
* Validation: Passed (4 runs while diagnosing `HOME` and early stderr; final run passed).

### Executor workspace stays in-guest, seeded and captured as tar (D3)

* Related phase or task: P01-T03
* Files:
  * [src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs](../../../src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs) (`ExecutorWorkspaceShare_ExposesOnlyTheGrantedFolder`, `MountlessExecutorWorkspace_SeedsAndCapturesThroughTar`)
* Behavior or functionality changed: two opt-in tests. The share test grants one folder through `FilesystemPolicy.ReadwritePaths` and shows that it mounts at `/mnt/c/<host path>` (virtiofs), that canaries cross in both directions, that a sibling canary is invisible, that a hard link to it fails, and that guest symlinks are unreadable LX reparse points on Windows. The mountless test creates `/workspace` as root (owner 1000), extracts a seed tar from exec stdin as UID 1000, and captures `/workspace` as a tar from exec stdout, with symlinks preserved as entries.
* Decision: Option B. Option A's checks pass, but presenting the share at `/workspace` needs `CAP_SYS_ADMIN` (exec CapEff `a80425fb` lacks it) or a symlink that the `realpath`/Landlock confinement in `HostTools` and `confine-workspace` would reject; B keeps both unchanged and exposes no host path to the guest.
* Validation: Passed, both tests (19 s and 17 s).

### Executor, agent, and Evaluation hosted only through MXC WSLc

* Related phase or task: P02-T01, P02-T02
* Files:
  * [src/IsolatedCopilotRun/MxcRoles.cs](../../../src/IsolatedCopilotRun/MxcRoles.cs) (new: `MxcRoles`, `RunLedger`, `MxcExecutor`, `MxcAgent`)
  * [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs), [src/IsolatedCopilotRun/IsolationChecks.cs](../../../src/IsolatedCopilotRun/IsolationChecks.cs), [src/IsolatedCopilotRun/HostTools.cs](../../../src/IsolatedCopilotRun/HostTools.cs), [src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs](../../../src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs), [src/IsolatedCopilotRun/SdkSlugifyRun.cs](../../../src/IsolatedCopilotRun/SdkSlugifyRun.cs), [src/IsolatedCopilotRun/IsolatedCopilotRun.csproj](../../../src/IsolatedCopilotRun/IsolatedCopilotRun.csproj)
  * `src/IsolatedCopilotRun/Wsl.cs` deleted
  * Tests: [src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs), [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs) (PC-001), [src/IsolatedCopilotRun.Tests/SdkSlugifyRunTests.cs](../../../src/IsolatedCopilotRun.Tests/SdkSlugifyRunTests.cs), [src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs](../../../src/IsolatedCopilotRun.Tests/MxcRoleFeasibilityTests.cs)
* Behavior or functionality changed:
  * The executor is a lifecycle-provisioned MXC WSLc container with egress, ingress, and host loopback denied and no proxy. Each host tool runs as one serialized exec bounded in-guest (`timeout` plus a UID 1000 kill), with the 64 KiB output limit and poisoning on host overrun. The workspace is mountless: seeded and captured as tar over exec stdio.
  * The agent is a one-shot MXC workload under `TaskNetworkPolicy.Allowlisted` with an app-owned `AllowlistProxy`; the SDK reaches the runtime through a stdio relay to a single-accept Windows loopback listener, with no port mapping. In-guest checks report workload identity, capabilities, `NoNewPrivs`, host shares, and runtime visibility.
  * Every role is recorded in an app-owned run ledger; a marker left by an earlier run makes the command `Blocked`, and teardown proves deprovisioning (a later exec fails) before releasing it.
  * `sdk-gate` refuses to start any workload when `TaskNetworkPolicy.GetUnsupportedReason()` is non-null. `IsolatedCopilotRun` no longer references `WslContainerFeasibility.Core`; `dotnet list package --include-transitive` shows only `Microsoft.Copilot.SDK` 2.0.16 and `Microsoft.Mxc.Sdk` 1.3.0.
  * Protected Evaluation runs in a mountless, network-denied MXC container; the candidate arrives as a root-owned read-only tar on stdin and an in-guest `find` confirms it is the only file.
* Fixes found by the real gate: the agent's raw-string script carried CRLF from the checkout (bash exit 2), so it is normalized to LF before dispatch; `check-state` reports `STATE_OK` on its second line, so the agent captures all of its output.
* Validation:
  * Passed, `dotnet test src\IsolatedCopilotRun.Tests` (76 passed, 7 WSL-gated skipped), including the unchanged `HostToolHandlersTests` and the new PC-001 test.
  * Passed with `COMPAREMODELS_WSL_TESTS=1`: `HostToolsExecutorTests` (1 m 15 s), `ProtectedSlugifyEvaluationTests` (1 m 27 s), `MxcRoleFeasibilityTests` (4/4).
  * Passed, `dotnet run --project src\IsolatedCopilotRun -- sdk-gate`: runtime 1.0.129, protocol 4, six host tools, wrong token rejected with -32002, executor and agent cleanup verified, no ledger markers left.

### Blocked executor's `bash` cannot reach a listener a proxied control reaches

* Related phase or task: P03-T01
* Files: [src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs)
* Behavior or functionality changed: the opt-in test owns an HTTP listener on the host's non-loopback IPv4 address. A one-shot workload of the executor image under the allowlisted proxy reaches it before and after the check. Through the `bash` host tool, the blocked executor fails to connect to the listener directly, to the proxy address, and to 1.1.1.1:443 (`Network is unreachable` or `Connection refused`, exit 42); it has no default route and no non-loopback IPv6 address. The listener records exactly the two control connections, and the proxy logs two allowlisted decisions.
* Validation: Passed with `COMPAREMODELS_WSL_TESTS=1` (59 s).

### Agent credential never reaches the executor or Evaluation

* Related phase or task: P03-T02
* Files: [src/IsolatedCopilotRun.Tests/CredentialIsolationTests.cs](../../../src/IsolatedCopilotRun.Tests/CredentialIsolationTests.cs) (new); [src/IsolatedCopilotRun/MxcRoles.cs](../../../src/IsolatedCopilotRun/MxcRoles.cs) (`MxcAgent.StartAsync` optional `probe`); [src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs](../../../src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs) (optional `inspect`)
* Behavior or functionality changed: an opt-in test gives a random connection-token canary only to the agent (stdin to `start-runtime`). While the agent runs, the same in-guest search (environment, every `/proc/*/environ` and `/proc/*/cmdline`, and the filesystem) finds the canary in the agent's runtime (positive control) and finds nothing in the executor, in a `bash` tool dump of every process environment and command line, or in a protected Evaluation run. The canary is registered with the `EvidenceStore`, which rejects a write containing it, and the evidence tree contains no copy.
* Validation: Passed with `COMPAREMODELS_WSL_TESTS=1` (2 m 17 s).

### Agent workload reaches only the allowlisted fixture

* Related phase or task: P04-T01
* Files: [src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs) (`AgentWorkload_ReachesOnlyTheAllowlistedFixtureThroughTheProxy`)
* Behavior or functionality changed: while the runtime listens, bash `/dev/tcp` and `getent` probes run as UID 1000 in the agent workload. The allowlisted fixture returns 200 through the proxy (one listener hit); an unconfigured IPv4 listener gets 403 (zero hits); `CONNECT api.githubcopilot.com:443` and `api.github.com:443` get 403 (`hostname-not-supported`); direct IPv4 to the fixture and 1.1.1.1, direct IPv6, and DNS all fail with codes other than 0 and 127. The proxy recorded exactly four decisions, only the fixture allowed.
* Validation: Passed with `COMPAREMODELS_WSL_TESTS=1` (1 m 8 s).

### Credential-free gate checks MCP, tools, model calls, and proxy use

* Related phase or task: P05-T01, P05-T02
* Files: [src/IsolatedCopilotRun/SdkRuntimeGate.cs](../../../src/IsolatedCopilotRun/SdkRuntimeGate.cs), [src/IsolatedCopilotRun/SdkUsageEvidence.cs](../../../src/IsolatedCopilotRun/SdkUsageEvidence.cs), [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs)
* Behavior or functionality changed: before and after `InitializeAndValidateAsync`, the gate reads `Mcp.ListConfiguredAsync` and fails unless it is readable and empty (disabled servers count). Before initialization the tool metadata must be empty or exactly the six host tools; after, exactly the six. `Mcp.ListAsync` then confirms zero materialized servers. In credential-free mode the gate fails on any model-call usage event and on any proxy decision that is allowed or names a GitHub or Copilot host. New report keys: `mcpBeforeInitialization`, `toolsBeforeInitialization`, `mcpAfterInitialization`, `mcpMaterialized`, `modelRequests`, `githubCredential`.
* Validation: Passed, unit tests (78 passed, 9 WSL-gated skipped) including the new `VerifyMcp` and pre-initialization cases; Passed, real `sdk-gate` (tools before initialization `Exact`, 0 configured MCP servers before and after, 0 materialized, 0 model requests, 0 proxy decisions).

### Delivery-revision checks pass with no skips

* Related phase or task: P06-T01
* Files: [.copilot-tracking/changes/2026-12-28/issue-5-sdk-gate.json](issue-5-sdk-gate.json) (gate report)
* Behavior or functionality changed: none; evidence only. On commit `0a6adecca8b04a3d9a5f94d0bed9330836e31f42` with `COMPAREMODELS_WSL_TESTS=1`, the TRX summaries were `IsolatedCopilotRun.Tests` total 87, passed 87, failed 0, not executed 0, and `MxcTaskNetwork.Tests` total 16, passed 16, failed 0, not executed 0. `sdk-gate` passed on the same commit. Afterward `wslc container list --all` was empty, no MXC daemon process was running, and the app role ledger was empty.
* Validation: Passed.

### ADR 0003 records the #5 evidence; native-WSL claims corrected

* Related phase or task: P06-T02
* Files: [docs/adr/0003-mxc-wslc-and-copilot-sdk.md](../../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md), [docs/project-overview.md](../../../docs/project-overview.md), [src/WslContainerFeasibility/README.md](../../../src/WslContainerFeasibility/README.md)
* Behavior or functionality changed: ADR 0003 gains "Enforcement evidence (issue #5)" (versions, role policies, P01 decisions, redacted positive and denied observations, cleanup) and its Consequences bullet now assigns service connectivity and provider-hosted web to #70. The overview's `IsolatedCopilotRun` rows, architecture prose, diagram title, and Linux container API row, and the isolated Run guide, now describe MXC WSLc roles and mark native WSL as historical feasibility evidence.
* Validation: documentation only; no docs tests exist.

## Implementation-Time Plan Updates

### Executor kill is in-guest and execs are serialized

* Affected plan area or markers: P02-T01 (`Guidance:` added)
* What changed: P02-T01 must not use `MxcProcess.Kill()` for tool timeouts. Each tool exec is wrapped in-guest as `timeout -s KILL <limit> drop-workload …; rc=$?; drop-workload kill -KILL -1` so the exec always ends by itself, and host-side cancellation or an exec that overruns its host deadline tears down the whole executor (stop plus deprovision) and poisons the handlers. Execs stay serialized.
* Why: the P01-T01 observations above; the plan's "survives a killed process" goal is met by the in-guest bound, not by a host kill.
* Triggering evidence: P01-T01 runs (Kill/Wait timeout, `BackendError` on concurrent exec).
* User answer or decision: none; evidence-backed clarification within FR-001 and NFR-003.
* Reconciliation performed: P02-T01 Guidance block.
* Planning and critique state: not needed.

### Executor network positive control goes through the proxy

* Affected plan area or markers: P03-T01 (`Implementation note:`)
* What changed: the positive control is a one-shot allowlisted workload reaching the listener through the proxy, not a second executor with egress allowed.
* Why: on MXC 1.3.0 WSLc a container (lifecycle or one-shot) under `Egress=Allow` has only an on-link `10.231.1.0/24` route and no default route, and lifecycle provisioning rejects the proxy `runtimeConfig` ("unknown field `runtimeConfig`").
* Triggering evidence: route-table and provisioning spikes during P03-T01.
* User answer or decision: none; evidence-backed clarification that keeps the listener-observed positive control.
* Reconciliation performed: P03-T01 implementation note.
* Planning and critique state: not needed.

### Evaluation and agent checks adapted to MXC behavior

* Affected plan area or markers: P02-T02 (`Implementation note:`)
* What changed: Evaluation runs in a lifecycle-provisioned mountless denied container (candidate streamed on stdin) instead of a one-shot workload; the reconnect check is dropped; the agent check allows exactly the MXC gateway `resolv.conf` read-only mount.
* Why: one-shot workloads cannot carry the seeded file plus bounded checks across serialized execs; each relay carries one connection; MXC binds `mxc-wslc-gw-*-resolv.conf` at `/etc/resolv.conf` under the allowlisted policy.
* Triggering evidence: P01 spikes and the mount spike during the first real `sdk-gate` run.
* User answer or decision: none; security properties (no host data share, denied network, single candidate file) are preserved.
* Reconciliation performed: P02-T02 implementation note.
* Planning and critique state: not needed.

### MCP configuration read uses the public SDK surface

* Affected plan area or markers: P05-T01 (`Implementation note:`)
* What changed: `GetConfigStateAsync` is not used; `ListConfiguredAsync` is the primary read before and after initialization and `VerifyMcp` takes its list.
* Why: reflection over `Microsoft.Copilot.SDK` 2.0.16 shows `McpApi.GetConfigStateAsync` is `internal`.
* Triggering evidence: build error CS1061 and reflection listing of `McpApi`.
* User answer or decision: none; the remaining read still covers enabled and disabled configured servers without starting any.
* Reconciliation performed: P05-T01 implementation note.
* Planning and critique state: not needed.

## Business Alignment

* None

## Validation Record

| Check | Scope | Status | Evidence or reason |
|---|---|---|---|
| `dotnet test src\MxcTaskNetwork.Tests` (WSL tests on) | baseline | Passed | 16/16 on rerun; first run failed on cold image pull |
| `MxcRoleFeasibilityTests` (WSL tests on) | P01-T01 to P01-T03 | Passed | four spike tests; see entries above |
| `dotnet test src\IsolatedCopilotRun.Tests` | P02 | Passed | 76 passed, 7 WSL-gated skipped |
| `HostToolsExecutorTests`, `ProtectedSlugifyEvaluationTests`, `MxcRoleFeasibilityTests` (WSL tests on) | P02 | Passed | see P02 entry |
| `sdk-gate` | P02 | Passed | real run on MXC; report keys recorded |
| `HostToolsNetworkTests` (WSL tests on) | P03-T01 | Passed | 59 s |
| `CredentialIsolationTests` (WSL tests on) | P03-T02 | Passed | 2 m 17 s |
| `AgentWorkload_ReachesOnlyTheAllowlistedFixtureThroughTheProxy` (WSL tests on) | P04-T01 | Passed | 1 m 8 s |
| `dotnet test src\IsolatedCopilotRun.Tests` | P05 | Passed | 78 passed, 9 WSL-gated skipped |
| `sdk-gate` | P05 | Passed | MCP, tools, usage and proxy keys recorded |
| `dotnet test` both projects, WSL tests on, TRX | P06-T01 | Passed | 87/87 and 16/16, 0 not executed, commit `0a6adec` |
| `sdk-gate` | P06-T01 | Passed | report kept as `issue-5-sdk-gate.json` |
| Leftover check | P06-T01 | Passed | no WSLc containers, MXC daemon process, or ledger markers |

## Pre-Review Reconciliation

* Plan markers and task-local context: reconciled; all markers checked, implementation notes added to P02-T02, P03-T01, P03-T02, P05-T01, P06-T01
* Completed-work entries and handoff prose: reconciled
* Validation, blockers, remaining work, and follow-up items: reconciled
* Review readiness: ready for review

## Blockers

* None

## Remaining Work

* None in plan scope. Publishing (push and pull request) awaits user approval.

## Follow-Up Items

* Canonical plan list: [.copilot-tracking/plans/2026-12-28/issue-5-plan.md](../../plans/2026-12-28/issue-5-plan.md), `## Follow-Up Items`
* None yet

## Return-to-Caller State

* Implementation execution status: Complete
* Declared scope and markers: full plan; P01 to P06 complete
* Validation coverage: see Validation Record
* Blockers: none
* Current plan updates: executor kill is in-guest; proxied network control; Evaluation and agent adaptations; MCP read via `ListConfiguredAsync`
* Business alignment entries: none
* Planning and critique state: Ready
* Follow-up items: none
* Review readiness or no-handoff reason: ready for `/rpi-review`
* Continuation owner: user
