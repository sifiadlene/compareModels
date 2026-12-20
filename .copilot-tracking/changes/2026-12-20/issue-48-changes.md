<!-- markdownlint-disable-file -->
# RPI Changes: Prove executor-container task-network enforcement

## Metadata

* Task ID: `sifiadlene/compareModels#48`.
* Plan: [.copilot-tracking/plans/2026-12-20/issue-48-plan.md](../../plans/2026-12-20/issue-48-plan.md).

## Execution Status

* Complete; P03-T01 and P03-T02 are verified. Ready for acceptance review.

## Completed Work

### P03-T01: Explicit unsupported-policy diagnostic

* The Task loader reports `allowlisted` as Unsupported before startup and still rejects unknown policies. See [src/IsolatedCopilotRun/TaskDefinition.cs](../../../src/IsolatedCopilotRun/TaskDefinition.cs) and [src/IsolatedCopilotRun.Tests/HostControlsTests.cs](../../../src/IsolatedCopilotRun.Tests/HostControlsTests.cs).

### P03-T02: Live network behavior through the host tool

* The opt-in test inspects both executor modes and calls `HostToolHandlers.BashAsync` at two controlled loopback listeners. The denied target is reached with the same numeric address and port from `Bridged` both before and after `None` returns a TCP network-unreachable error and the listener sees no connection. See [src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs](../../../src/IsolatedCopilotRun.Tests/HostToolsNetworkTests.cs).

## Business Alignment

* None.

## Validation Record

* Passed: the focused Release `TaskLoad_RejectsAllowlistedNetworkAsUnsupported` regression test.
* Passed: Release suite, 71 passed and 2 opt-in WSL tests skipped. Passed: opted-in `HostToolsNetworkTests`, 1 passed, 0 skipped.
* Passed: no-inference `sdk-gate`; test-copy and gate executable assembly hashes matched. Paired records agree on WSL `3.0.5.0`, kernel `6.18.58.1-1`, Windows `10.0.26300.10248` (process API version `10.0.26300.0`). The companion gate observed SDK `2.0.16`, runtime `1.0.129`, protocol `4`.
* Retained `release.trx`, `executor-network.trx`, and `sdk-gate.json` in the session's `files/issue-48-validation` directory.

## Blockers and Remaining Work

* None within P03. Selective allowlisting and live inference are out of scope.
