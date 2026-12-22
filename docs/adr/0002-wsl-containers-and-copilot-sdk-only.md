---
title: "ADR 0002: Native WSL Containers and Microsoft Copilot SDK only"
description: Run all Tasks in native WSL containers with the Microsoft Copilot SDK; drop Microsoft MXC and Windows Tasks.
ms.date: 2026-12-19
---

## Status

Accepted on 2026-12-19. Supersedes
[ADR 0001](./0001-windows-and-linux-task-environments.md).

Superseded by [ADR 0003](./0003-mxc-wslc-and-copilot-sdk.md) on
2026-12-22.

## Context

ADR 0001 added Windows Tasks through MXC ProcessContainer alongside Linux
Tasks in native WSL containers. The MXC spikes produced these results:

| Backend | Result |
| --- | --- |
| WSLC (#31) | Uses the same WSL boundary as the native API; adds Required ETW diagnostics without a stronger boundary. |
| MicroVM (#32) | Blocked at privilege verification; no sample ran. |
| ProcessContainer (#35) | Protected Evaluation passed on one host, but it runs on the host kernel with the user's SID and no least-privilege option in MXC 1.1.0, and it has no image identity. |

The isolated Copilot Run (#3) and protected Evaluation (#4) were proven with
native `Microsoft.WSL.Containers` only.

GitHub Copilot SDK is becoming Microsoft Copilot SDK
([changelog](https://blog.github.com/changelog/2026-10-28-github-copilot-sdk-is-becoming-microsoft-copilot-sdk/)).
Version 2.x (`Microsoft.Copilot.SDK`) adds an Empty client mode and
host-owned tools that can replace built-in shell and file tools
([2.0 overview](https://commandline.microsoft.com/microsoft-copilot-sdk-2-0-github/)).

## Decision

* Run every Task in a native WSL container through
  `Microsoft.WSL.Containers`. Do not use Microsoft MXC.
* Native Windows task execution and Windows-only projects are out of scope
  for version 1.
* Use the .NET Microsoft Copilot SDK 2.x in Empty mode. Run the Copilot
  runtime in a token-holding WSL agent container, not in the application
  process. Execute every model tool through host-owned tools in a separate
  token-free WSL executor container.
* Enforce task networking at the WSL container boundary. SDK settings such
  as tool visibility, `allowedUrls`, or proxy callbacks are not accepted as
  network enforcement on their own.

## Consequences

* The MXC spike projects are removed. Their research notes remain as
  historical evidence.
* Windows-only projects cannot be compared in version 1.
* WSL Containers expose only `None` and `Bridged` networking, so an endpoint
  allowlist needs a separately proven mechanism (#5). Until proven, an
  allowlisted policy is Unsupported and blocks the Run.
* The isolated Run must migrate from SDK 1.0.34 / CLI 1.0.112 to SDK 2.x
  (#40) before network and MCP enforcement is proven (#5).
