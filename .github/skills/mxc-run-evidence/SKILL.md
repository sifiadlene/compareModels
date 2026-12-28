---
name: mxc-run-evidence
description: >-
  Classify what existing evidence proves for compareModels MXC WSLc isolation
  and Copilot Run admission. Use for SDK gates, authenticated preflight,
  protected Evaluation isolation, or live Windows smoke requirements.
---

# MXC Run evidence

Identify the smallest check that can prove the requirement, and distinguish
observed evidence from the next proposed check. This is a read-only brief:
do not start workloads, handle credentials, or launch an authenticated Run.

1. Read the relevant issue and check native dependencies if readiness is in
   question. Start with the [current platform decision](../../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md)
   and the [isolated Run guide](../../../src/WslContainerFeasibility/README.md#isolated-copilot-run).
   Open only sections and evidence relevant to the requested claim. Use prior
   native WSL results as historical context, not MXC WSLc evidence.
2. Classify each requirement by the evidence it needs:

   | Evidence | What it can establish |
   | --- | --- |
   | Offline controlled-adapter tests | Comparison workflow behavior, not live boundaries. |
   | Credential-free Windows/WSLc tests and `sdk-gate` | Observed local controls, SDK setup, and cleanup for the tested configuration, not authenticated service behavior. |
   | Authenticated `sdk-preflight` | Service contact and exact model admission without inference, not a completed Run or protected Evaluation. |
   | Separately approved live Run and protected Evaluation | Observed outcomes for that configuration only; verify required provider-side restrictions independently. |

3. Report each claim as observed, missing, or unverified, with a source and
   revision or versions if recorded. Where relevant, report accepted and
   denied controls and cleanup separately. Seeing no tool or network request
   is not proof that a provider-hosted capability is unavailable. If a
   required boundary remains unverified, mark the live work blocked without
   suggesting a fallback. Identify any offline work that can still proceed.
