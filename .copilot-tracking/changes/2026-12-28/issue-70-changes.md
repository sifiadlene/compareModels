---
title: "Issue #70 changes: authenticated Copilot service path on MXC WSLc"
description: Changes for the agent-only service allowlist, policy evidence, and Run audit.
ms.date: 2026-12-28
---

## Decisions (user, 2026-12-28)

* D1: agent-only exact `hostname:443` service allowlist, `CONNECT` only,
  resolved on the host, non-public answers refused; ADR 0003 amended.
* D2: provider-hosted web and MCP evidence is the effective policy read back
  from the runtime during preflight. Enabled or unreadable blocks the Run.
* D3: Copilot Enterprise account, with no policy control.
* D4: fixed model `gpt-6.1-terra`.

Research: `.copilot-tracking/research/2026-12-28/issue-70-research.md`.

## Changes

* `src/MxcTaskNetwork/ServiceAllowlist.cs` (new): exact lowercase hostnames
  on port 443, host-side resolution, first public IPv4 answer only;
  `IsPublicIpv4` refuses unspecified, private, shared, loopback, link-local,
  documentation, benchmark, multicast and reserved ranges.
* `src/MxcTaskNetwork/AllowlistProxy.cs`: optional `ServiceAllowlist`. A
  `CONNECT` to a listed host and port 443 is resolved and tunneled. Everything
  else still goes through the IPv4 `EndpointAllowlist`. `ProxyDecision` gains
  `ResolvedAddress`.
* `src/IsolatedCopilotRun/SdkRuntimeGate.cs`:
  * `ServiceHosts` = `api.github.com`, `api.enterprise.githubcopilot.com`.
  * The credentialed agent proxy adds the service allowlist; the
    credential-free gate is unchanged (deny-all).
  * `serviceNetwork`: probes in the agent before the session start.
  * `taskNetwork`: probes in the executor.
  * `serviceDestinations`: a summary of proxy decisions, recorded even when
    authentication fails.
  * `VerifyServiceDecisions`: fails on any allowed destination outside the
    pinned `CONNECT` targets.
  * `accountPolicy` (plan, MCP entitlement, API host) and `sessionPolicy`
    (third-party MCP, `NATIVE_WEB_SEARCH`) are read back and recorded before
    any `policyBlock`.
  * Preflight fails on any observed model call.
* `src/IsolatedCopilotRun/SdkSlugifyRun.cs`: the Run records
  `providerHostedToolEvents` and `nonHostToolRequests`. Either one makes the
  Run fail.
* Tests:
  * `MxcTaskNetwork.Tests`: service allowlist parsing, address filter,
    resolution, and the proxy's service decisions and tunnel.
  * `IsolatedCopilotRun.Tests`: account and session policy blocks, probe
    verification, decision guard, Run audit and outcome.
  * New opt-in WSLc test
    `AgentWorkload_TunnelsOnlyToPinnedServiceHostsAndExecutorHasNoServiceRoute`.
* Docs: ADR 0003 decision amended; `src/WslContainerFeasibility/README.md`
  preflight section.

## Credential-free validation (this machine)

* Windows 10.0.26300, WSL 3.0.5.0 (kernel 6.18.58.1-1), MXC native 1.3.0.
* `IsolatedCopilotRun sdk-gate`: Passed.
* The opt-in WSLc service test passed with no credential. Both pinned hosts
  tunneled (resolved to public IPv4). Another port, `example.com` and an IPv4
  literal got 403. Direct IPv4, IPv6 and DNS failed from the agent and the
  executor. The executor had no proxy variables, no default route and no
  non-loopback IPv6 address.

## Authenticated preflight 1 (user, Blocked by design at AccountPolicy)

* The runtime authenticated with `COPILOT_GITHUB_TOKEN`. The account reported plan
  `enterprise`, API host `api.enterprise.githubcopilot.com`, and MCP
  **Enabled**. No model request was sent.
* Proxy: `api.github.com:443` was allowed and used for authentication. The
  remaining `api.github.com` connections and the single
  `api.enterprise.githubcopilot.com` connection were reachability probes, not
  runtime traffic. Only the probe controls were denied. The agent and executor
  were both cleaned up.
* The user can't change the account policy and won't ask an admin to.

## Design update (user-directed: no policy change required)

* `InferenceGuard` (new): a `CopilotRequestHandler` receives every model-layer
  request. It forwards only to the API host over HTTPS on 443, and only when
  every offered tool is a host-owned function tool. It refuses `web_search`,
  MCP, other tool types, `web_search_options`, non-JSON bodies, and
  WebSocket. Decisions go to `inferenceRequests`; any refusal fails the
  attempt.
* The agent's pinned hosts are now just `api.github.com`. The API host
  (`InferenceHost`) is refused to the agent, which the `svc_inference=403`
  probe checks; this also blocks remote GitHub MCP at the network.
* `AccountPolicy` gates only on plan and API host; MCP entitlement is
  recorded. `SessionPolicy` is recorded only.
* ADR 0003, the README and the tests have been updated.

## Authenticated preflights 2 and 3 (user, 2026-12-29)

* Preflight 2 was Blocked at `SessionPolicy` because reading
  `NATIVE_WEB_SEARCH` raised `RemoteRpcException`. Commit `514ada2` records
  an unreadable session setting instead of blocking.
* Preflight 3 **Passed**: `modelRequests` 0, inference NotSent, cleanup
  Complete.
  * `inferenceRequests`: only `GET /meta` on `api.enterprise.githubcopilot.com`,
    allowed.
  * Agent: `api.github.com:443` allowed (4 CONNECTs). The API host, port 80,
    `example.com` and a bare IPv4 address were refused. `svc_inference` got
    403.
  * Task: no proxy, no routes and no IPv6. Direct connections were refused
    and DNS failed.
  * Exactly the 6 host tools. MCP: 0 configured before and after
    initialization, 0 materialized.
  * `sessionPolicy`: `thirdPartyMcp` Enabled. `nativeWebSearch` was
    Unreadable (RPC -32603).
  * Account: plan `enterprise`, MCP Enabled; recorded only.

## Approved Run attempt 1 (user, 2026-12-29)

* Blocked at `Isolation` with no inference, before the agent started. The
  executor's release threw from `finally` and masked the original error, and
  the ledger kept the executor role.
* Diagnosis: a credential-free WSLc repro of the same image, the executor
  checks, workload seeding and release passed twice. No containers remained
  in any WSLc session. The MXC daemon process had started at 14:56:26, during
  the Run, so a daemon restart is the likely cause, but this is unproven.
  After checking, I removed the stale ledger marker.
* Fix: the executor now records `executorFailure`, with its message only
  before the agent is set up. A release failure that follows another failure
  goes to `executorRelease` and no longer masks it. `sdk-gate` passed and
  unit tests passed (92).

## Approved Run attempt 2 (user, 2026-12-29)

* `Failed` at `RunEvidence` after inference was sent; the agent finished.
  * The guard refused WebSocket `/responses` twice, and the runtime fell back
    to HTTPS.
  * There were 5 POST `/responses`, each offering only the 6 host tools.
  * `providerHostedToolEvents` 0, `nonHostToolRequests` 0, and executor
    dispatch observed.
* Cause: `VerifySessionAsync` failed on any guard refusal, including the
  expected WebSocket refusal, so Evaluation never ran.
* Fix: `InferenceGuard.Failures()` ignores refused WebSocket transports, which
  stay recorded and enforced. Refused HTTPS requests still fail the attempt.
  Unit tests passed (93).
* No leftover role ledger and no WSLc containers.

## Approved Run attempts 2 and 3 (user, 2026-12-29)

* Attempt 2 reached the model but was marked Failed: the guard refused the
  runtime's WebSocket `/responses` attempts, which the runtime retried over
  HTTPS, and any refusal failed the Run. Commit `54b4592` now fails a Run only
  for refused HTTPS requests; refused WebSockets are still recorded.
* Attempt 3 **Passed**: Evaluation passed 5/5 checks, cleanup Complete.
  * Guard: 7 `POST /responses` with host tools only, 2 `GET /meta`, and 3
    WebSockets refused.
  * Provider-hosted tool events and non-host tool requests were 0.
* Evidence is in ADR 0003, under "Authenticated Run evidence (issue #70)".

## Delivery validation

* `MxcTaskNetwork.Tests` with WSL: 44/44, no skips.
* `IsolatedCopilotRun.Tests` with WSL: the first full run was 102/103 with
  one intermittent WSLc failure. A second full run passed with no failures.