---
title: "ADR 0003: MXC on WSLc and Microsoft Copilot SDK"
description: Use MXC with WSLc containment for Linux workloads and Microsoft Copilot SDK 2.x for agent sessions.
ms.date: 2026-12-22
---

## Status

Accepted on 2026-12-22. Supersedes
[ADR 0002](./0002-wsl-containers-and-copilot-sdk-only.md).

## Context

ADR 0002 rejected MXC after the MXC 1.1.0 spikes. Microsoft now documents
MXC as a policy-driven execution layer whose selected backend enforces the
workload boundary. MXC SDK `1.3.0` supports WSLc for Linux workloads on
Windows and requires WSL `3.0.5` or later
([platform support](https://learn.microsoft.com/en-us/windows/apps/develop/mxc/platform-support),
[WSLc guide](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/wslc/wsl-container-getting-started.md)).

The WSLc backend supports network `none`, bridged networking, and an egress
proxy. Without a custom proxy, it filters TCP by IPv4 CIDR and port, but DNS
lookups are outside those rules. With deny-by-default egress, no egress rules,
and `runtimeConfig.networkProxy`, the built-in proxy relays the workload only
to the configured proxy and refuses other DNS lookups. The custom proxy decides
which destinations are permitted
([network policy](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/wslc/wsl-container-getting-started.md#network-configuration)).

Microsoft Copilot SDK `2.0.16` supplies session, model, tool, permission, MCP,
context, event, cancellation, and usage APIs. SDK permissions, tool
visibility, URL approvals, network callbacks, and AI-credit limits are not
host isolation, network enforcement, or hard billing limits.

## Decision

* Use `Microsoft.Mxc.Sdk` with explicit `Containment.Wslc` for every Linux
  Task, executor, Copilot runtime, local MCP, and Evaluation workload.
* Use the WSLc built-in proxy only through policies the project has tested.
  Implement an allowlisted task-network policy as a deny-by-default workload
  relayed to an app-owned custom proxy. The proxy permits only declared
  destinations and records denied connection metadata without request
  contents or credentials.
* Amended by issue #70: the authenticated agent alone may also `CONNECT` on
  TCP 443 to a pinned list of exact Copilot service hostnames
  (`api.github.com`). The proxy resolves each name on the host and connects
  only to a public IPv4 answer, so the workload still has no DNS. Task
  endpoints stay IPv4 CIDR and port only, and the executor and Evaluation stay
  network-denied.
* Amended by issue #70: the runtime's model-layer requests are routed through
  the SDK request handler to a host-side inference guard, the only path to the
  account's Copilot API host. The guard forwards a request only to that pinned
  host over HTTPS and only when it offers nothing but the host-owned function
  tools. Provider-hosted web search and MCP are therefore unavailable whatever
  the account policy, which the project can't change. The account MCP
  entitlement and the web-search flag are recorded as evidence, not gates.
  Inference egress moves from the agent proxy to the host process; the runtime
  and executor stay isolated.
* Import validated image archives or use pre-warmed images so a cache miss
  cannot pull outside sandbox policy.
* Use the .NET Microsoft Copilot SDK 2.x in Empty mode. Host the Copilot
  runtime in a token-holding WSLc agent workload and run model tools in a
  separate token-free WSLc executor workload.
* Expose a capability only when the pinned SDK, runtime, MXC version, and
  backend behavior are verified. Unsupported or unverified restrictions block
  the Run.

## Consequences

* The Comparison application and its isolated Run path must migrate from
  direct `Microsoft.WSL.Containers` usage to MXC WSLc requests. Existing
  native WSL proofs remain historical evidence, not proof of the MXC path.
* Issue #49 must prove the custom-proxy allowlist, DNS handling, IPv6 denial,
  image acquisition, and cleanup. Issue #5 proves local executor network and
  credential isolation, the agent's proxy scope, and MCP isolation on this
  architecture. Issue #70 owns Copilot service connectivity through the
  allowlist and provider-hosted web paths.
* MXC Required ETW diagnostics, privilege identity, inspection, cancellation,
  and descendant termination must be revalidated for MXC `1.3.0`. No failed or
  unverified boundary may fall back to direct WSL, native Windows, or
  unsandboxed execution.

## Allowlist evidence (issue #49)

On 2026-12-22, Windows build 26300 with WSL 3.0.5 and MXC native 1.3.0 ran
`src/MxcTaskNetwork.Tests` against real WSLc workloads, without credentials or
inference:

* The policy denies egress, ingress, and host loopback and sets
  `runtimeConfig.networkProxy` to an app-owned host-loopback proxy.
* Allowlist entries are IPv4 CIDR and TCP port only. The proxy rejects
  hostnames and IPv6 literals, so no decision depends on DNS.
* Separate WSLc workloads stood in for a Task command, a host-owned tool
  command, and an MCP JSON-RPC client. Under this ADR, host-owned tool
  commands and local MCP servers run in WSLc workloads, so they inherit the
  same policy. The Task and MCP clients reached only the allowlisted endpoint
  through the proxy. Denied endpoints returned 403 and were never contacted.
* Clients that ignore the proxy could not connect directly to allowlisted,
  denied, or public IPv4 endpoints, or to a public IPv6 endpoint. The
  workload had no default route and no non-loopback IPv6 address, and MXC
  refused its DNS queries.
* An uncached image under denied egress is refused rather than pulled. Images
  must be pre-warmed during setup or imported from a validated archive.

The proxy records method, destination, decision, and reason only. Wiring the
allowlisted policy into Runs is part of issue #11; until then the Run path
continues to reject `allowlisted`.

## Task networking and local MCP evidence (issue #11)

On 2026-12-31, Windows 10.0.26300 with WSL 3.0.5.0 (kernel 6.18.58.1-1), MXC
native 1.3.0, Copilot SDK 2.0.16 and runtime 1.0.129 ran
`HostToolsNetworkTests` with `COMPAREMODELS_WSL_TESTS=1`:

* Allowlisted and unrestricted Task networking can't be enforced for the
  Task workload. The lifecycle executor that runs host-owned tools refused
  the allowlisted policy (`MxcException`: unknown field `runtimeConfig`), and
  an egress-allowed executor had no default route and reached neither a host
  listener nor a public address. Both policies are therefore offered only as
  Unsupported controls: a Configuration requesting one is refused before
  preparation with "not substituted", and nothing runs with the blocked
  policy instead. The allowlist proxy from issue #49 stays in use only for the
  agent's pinned service hosts.
* Web tools are a separate setting and are Unsupported, because the inference
  guard refuses provider-hosted tools. Remote MCP servers are Unsupported:
  there's no verified way to give a remote endpoint its own credential.
* Local MCP servers are offered. Each server runs in its own lifecycle
  workload from the Task image, network-denied and token-free, as the
  unprivileged workload user, with the prepared starting state seeded
  root-owned and read-only. The server never connects to the agent. The host
  runs a fixed Python driver (`python3 -I`, so Task modules can't shadow its
  imports) in that workload for every listing and call: initialize, one
  request or a paged tool list followed by cursor, then stop. Survivors are
  checked after every call. `python3` must be in the Task packages. Files the
  server writes under `/tmp` can persist for the Run. A server command that
  carries a credential option (such as `--token` or `API_KEY=value`) is
  refused, because commands are saved with the Configuration.
* Only allowlisted tools are exposed, as session functions named
  `mcp_<server>_<tool>`. A tool's input schema must be an object of at most
  32 string, integer, number or boolean properties. Arguments are checked
  against it before dispatch, and replies are parsed without trust: text
  content only, bounded, and scanned for registered secrets. MCP calls get the
  same Configuration check, stop signal, serialization and `tools.jsonl`
  record as host tools. Preparation records a SHA-256 contract of the admitted
  tools in the effective Configuration. Revalidation and every Run list the
  tools again and refuse a changed contract. Saved Tasks whose servers admit a
  different contract can't share a Comparison.
* Observed through the production bridge: uid 1000, no capabilities, no host
  shares, and an environment without token, proxy or canary variables. Task
  files weren't writable, and a marker in the agent executor wasn't visible.
  Connections to a host listener, a public IPv4 address and a public IPv6
  address failed, DNS failed, and there was no default route. An allowlisted
  proxy control reached the same listener before and after. The bridge refused
  malformed, crashing, oversize, missing-command and slow (60-second) servers,
  a missing allowlisted tool, and a changed contract. It answered the server's
  own sampling request with JSON-RPC error -32601. A cancelled call lost its
  role, and release was still verified.
* The SDK's own MCP configuration stays empty and is verified empty in every
  session. Ambient MCP definitions and credentials are never inherited.

## Enforcement evidence (issue #5)

On 2026-12-28, Windows 10.0.26300 with WSL 3.0.5.0 (kernel 6.18.58.1-1), MXC
native 1.3.0, `Microsoft.Copilot.SDK` 2.0.16, and runtime 1.0.129
(protocol 4) ran `src/IsolatedCopilotRun.Tests` (87 tests) and
`src/MxcTaskNetwork.Tests` (16 tests) with `COMPAREMODELS_WSL_TESTS=1`, with
no failures and no skips, and `IsolatedCopilotRun sdk-gate` passed, without
credentials or inference. `IsolatedCopilotRun` no longer references
`Microsoft.WSL.Containers`; it refuses to start any workload when MXC WSLc is
unavailable.

* Executor: an MXC lifecycle container with egress, ingress, and host loopback
  denied and no proxy. Each host tool runs as UID/GID 1000 with no
  capabilities and `no_new_privs`, bounded in the guest. It has no host mount;
  `/workspace` is seeded and captured as tar over exec stdio. MXC 1.3.0 gives
  no default route even when egress is allowed, and lifecycle provisioning
  rejects the proxy setting.
* Agent: a one-shot MXC workload under the #49 allowlisted policy with an
  app-owned proxy. The SDK reaches the runtime through a stdio relay to a
  single-accept Windows loopback listener, with no port mapping. The only host
  file MXC binds is its read-only gateway `resolv.conf`.
* Evaluation: a mountless, network-denied MXC container; only the candidate
  file is streamed in, root-owned and read-only.
* Executor network: through the `bash` host tool, the executor could not reach
  a test-owned listener on the host's IPv4 address, the proxy address, or a
  public address, and had no default route or non-loopback IPv6 address. A
  workload of the same image under the allowlisted proxy reached the same
  listener before and after, and the listener saw only those connections.
* Credential: a synthetic connection-token canary given only to the agent was
  found in the agent runtime's environment (positive control) and in no
  environment, process environment or command line, or file in the executor,
  its tool output, or an Evaluation run made while the agent held it.
* Agent proxy: from inside the running agent, the allowlisted fixture
  returned 200 through the proxy; an unconfigured IPv4 endpoint and
  `api.githubcopilot.com` and `api.github.com` returned 403 and were never
  contacted; direct IPv4, IPv6, and DNS attempts failed. The proxy allowed
  only the fixture.
* MCP and tools: before and after tool initialization, the session's
  effective MCP configuration (`ListConfiguredAsync`, enabled or disabled)
  was empty, and no MCP server was materialized afterward. The tools were
  exactly the six host-owned ones before and after initialization, with no
  runtime web tool. The gate observed no model-call event and no proxied
  destination. `GetConfigStateAsync` is internal in SDK 2.0.16 and was not
  used.
* Cleanup: every role was stopped and deprovisioned, with a later exec shown
  to fail; every proxy and listener was disposed; no WSLc container, MXC
  daemon process, or app role marker remained.

Evidence records versions, policies, decisions, and outcomes only, never
tokens, request bodies, or headers.

## Authenticated Run evidence (issue #70)

On 2026-12-29, on the same Windows, WSL, MXC 1.3.0, SDK 2.0.16, and runtime
1.0.129 (protocol 4, archive SHA-256 `1024a7b2…f9e03`), the user ran
`IsolatedCopilotRun sdk-preflight` and then one separately approved
`sdk-run`, both with `--model gpt-6.1-terra`, against a Copilot Enterprise
account (`copilotPlan: enterprise`, API host
`api.enterprise.githubcopilot.com`). The account's MCP entitlement and
third-party MCP were Enabled, and reading `NATIVE_WEB_SEARCH` failed with
RPC -32603. These settings were recorded only; nothing depended on them.

* Preflight: Passed with no model request. The only guarded request was
  `GET /meta`.
* Run: Passed with Evaluation passing all 5 protected checks. The exact
  model was used (`turnModelMismatch` false, matching usage observed),
  automatic continuation was disabled, and tool calls ran in the executor.
* Inference guard: 7 `POST /responses` each offered only `bash,create,edit,glob,grep,view`
  and were forwarded; 2 `GET /meta` were forwarded; 3 WebSocket attempts on
  `/responses` were refused, and the runtime fell back to HTTPS.
  `providerHostedToolEvents` and `nonHostToolRequests` were 0.
* MCP and tools: 0 MCP servers configured before and after initialization
  and 0 materialized; exactly the six host tools.
* Agent network: the proxy tunneled only `api.github.com:443`, resolved on
  the host. It refused the agent's own `api.enterprise.githubcopilot.com:443`
  CONNECTs and the probes for port 80, `example.com`, and an IPv4 literal.
  Direct IPv4, IPv6, and DNS failed.
* Task network: no proxy variables, default route, or IPv6 address; direct
  connections to the service address, a public address, and IPv6 failed; DNS
  failed.
* Cleanup: the agent, executor, and Evaluation roles were released and the
  work directory was removed; no app role marker remained.

Earlier attempts: preflight 1 was blocked by the former MCP policy gate,
which this design replaced. Preflight 2 was blocked by the unreadable
web-search flag, which is now recorded only. Run attempt 1 failed during
executor setup before any model request; the cause was likely an MXC daemon
restart, and it was not reproduced. Run attempt 2 reached the model but was
marked Failed by the guard's expected WebSocket refusal, which no longer fails
a Run.
