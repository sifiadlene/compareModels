---
title: "ADR 0001: Windows and Linux Task environments"
description: Add Windows Tasks through MXC ProcessContainer alongside Linux Tasks in native WSL containers.
ms.date: 2026-11-28
---

## Status

Accepted on 2026-11-28. Windows Task execution remains blocked until a
ProcessContainer protected-Evaluation spike proves the required protections.

## Context

Version 1 previously limited Task execution to Linux containers through the
native `Microsoft.WSL.Containers` API, and excluded native Windows task
execution and Windows-only projects. Some Tasks need neither a Linux image nor
a separate kernel; they need selected Windows tools and project paths.

The stable [MXC containment contract 1.0.0](https://github.com/microsoft/mxc/blob/main/docs/containment-policy/1.0.0/policy.md#backend-selection-and-settings)
offers these backends on a Windows host:

| Backend | Assessment |
| --- | --- |
| ProcessContainer | Enforces filesystem grants, directional network policy, and UI policy, with least-privilege and capability options and denial capture. Create-and-run only; no image or digest concept; runs near the host. Candidate for Windows Tasks. |
| WSLc | Runs Linux images with filesystem grants and all-deny or bridged networking, and supports lifecycle operations. It uses the same underlying WSL boundary as the native API (#31). |
| IsolationSession | Requires egress, ingress, and host loopback all set to `allow` and rejects filesystem and UI policy. Rejected. |
| MicroVM, Hyperlight, Windows Sandbox | Not selectable in the stable contract. MicroVM was blocked at privilege verification (#32). |

Bubblewrap, LXC, and Seatbelt run only on Linux or macOS hosts.

## Decision

* Support two Task environment kinds:
  * **Linux**: a container image or build recipe in a native WSL container,
    unchanged from the existing requirements.
  * **Windows**: a Windows process sandbox using MXC ProcessContainer with a
    pinned, recorded host toolchain.
* Select the environment kind explicitly per Task. Never substitute one kind,
  backend, or an unsandboxed path for another.
* Windows containers and Windows Sandbox remain out of scope.
* Windows Tasks stay blocked until a dedicated spike demonstrates the same
  protected-Evaluation guarantees required of Linux Tasks.

## Consequences

* Windows Tasks lack image-digest reproducibility. Record the toolchain
  identity and versions as the prepared environment, and show this limitation
  rather than claiming equivalent reproducibility.
* ProcessContainer runs near the host. Host-file, credential, network, and
  process-termination boundaries need negative tests; a successful launch is
  not evidence of isolation.
* The V1 lifecycle APIs do not support ProcessContainer. Execution, Evaluation,
  and result capture must use create-and-run requests with deliberately
  granted output locations.
* A proxy for ProcessContainer requires `network.ingress.default: "allow"`;
  allowlisted task networking must be verified separately.
* MXC adds Required ETW diagnostics that need review and approval.
