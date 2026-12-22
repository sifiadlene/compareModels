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
  image acquisition, and cleanup. Issue #5 must prove Copilot service
  connectivity, web paths, and MCP isolation on this architecture.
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
