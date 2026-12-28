<!-- markdownlint-disable-file -->
# RPI Changes: Prove network and MCP enforcement on MXC WSLc

## Metadata

* Task ID: issue-5 (sifiadlene/compareModels#5)
* Related plan: [.copilot-tracking/plans/2026-12-28/issue-5-plan.md](../../plans/2026-12-28/issue-5-plan.md)
* Implementation date: 2026-12-28

## Execution Status

* Status: Partial
* Declared invocation scope: full plan
* Completed scope markers: P01, P01-T01, P01-T02, P01-T03
* All remaining active-plan markers: P02, P02-T01, P02-T02, P03, P03-T01, P03-T02, P04, P04-T01, P05, P05-T01, P05-T02, P06, P06-T01, P06-T02
* Status basis: implementation in progress.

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

## Implementation-Time Plan Updates

### Executor kill is in-guest and execs are serialized

* Affected plan area or markers: P02-T01 (`Guidance:` added)
* What changed: P02-T01 must not use `MxcProcess.Kill()` for tool timeouts. Each tool exec is wrapped in-guest as `timeout -s KILL <limit> drop-workload …; rc=$?; drop-workload kill -KILL -1` so the exec always ends by itself, and host-side cancellation or an exec that overruns its host deadline tears down the whole executor (stop plus deprovision) and poisons the handlers. Execs stay serialized.
* Why: the P01-T01 observations above; the plan's "survives a killed process" goal is met by the in-guest bound, not by a host kill.
* Triggering evidence: P01-T01 runs (Kill/Wait timeout, `BackendError` on concurrent exec).
* User answer or decision: none; evidence-backed clarification within FR-001 and NFR-003.
* Reconciliation performed: P02-T01 Guidance block.
* Planning and critique state: not needed.

## Business Alignment

* None

## Validation Record

| Check | Scope | Status | Evidence or reason |
|---|---|---|---|
| `dotnet test src\MxcTaskNetwork.Tests` (WSL tests on) | baseline | Passed | 16/16 on rerun; first run failed on cold image pull |
| `MxcRoleFeasibilityTests` (WSL tests on) | P01-T01 to P01-T03 | Passed | four spike tests; see entries above |

## Pre-Review Reconciliation

* Plan markers and task-local context: in progress
* Completed-work entries and handoff prose: in progress
* Validation, blockers, remaining work, and follow-up items: in progress
* Review readiness: not ready, implementation in progress

## Blockers

* None

## Remaining Work

* P02 onward, in plan order.

## Follow-Up Items

* Canonical plan list: [.copilot-tracking/plans/2026-12-28/issue-5-plan.md](../../plans/2026-12-28/issue-5-plan.md), `## Follow-Up Items`
* None yet

## Return-to-Caller State

* Implementation execution status: Partial
* Declared scope and markers: full plan; P01 complete
* Validation coverage: see Validation Record
* Blockers: none
* Current plan updates: executor kill is in-guest and execs are serialized
* Business alignment entries: none
* Planning and critique state: Ready
* Follow-up items: none
* Review readiness or no-handoff reason: implementation in progress
* Continuation owner: user
