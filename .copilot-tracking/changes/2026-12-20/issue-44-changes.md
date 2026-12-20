<!-- markdownlint-disable-file -->
# Changes: issue-44

* Plan: `.copilot-tracking/plans/2026-12-20/issue-44-plan.md`
* Critique: `.copilot-tracking/reviews/plans/2026-12-20/issue-44-plan-critique.md` (Revise -> Pass)

## Implemented

### P01-T01 Executor process primitive

* `src/IsolatedCopilotRun/Wsl.cs`: `RunExecutorToolAsync` always runs `/opt/sandbox/drop-workload` + argv with the fixed `WorkloadEnvironment` from `/workspace`; one deadline covers stdin and execution; output from both streams is byte-bounded and an overflow reports `oversize` with no partial output. A stdin pipe closed by an early-exiting script is non-fatal.

### P01-T02 Host-owned handlers

* `src/IsolatedCopilotRun/HostTools.cs` (new): `HostToolHandlers` with `BashAsync`, `ViewAsync`, `CreateAsync`, `EditAsync`, `GrepAsync`, `GlobAsync`. Host lexical path check plus in-container `realpath -m` check; serialised calls; all UID 1000 processes killed and verified after every `bash` call and after any timeout, oversize, cancellation, or executor failure; failed cleanup poisons the instance; final argv and stdin checked for registered secrets before dispatch and outputs checked before return; bounded `tools.jsonl` evidence (`time`, `tool`, `argsSha256`, `status`, `reason`, `exitCode`, `outputBytes`, `durationMs`).

### P02-T03 Direct handler tests

* `src/IsolatedCopilotRun.Tests/HostToolHandlersTests.cs` (new): fake-runner tests for dispatch shape, path resolution, escape rejection before and after dispatch, oversize/timeout rejection with cleanup, secret isolation, poisoning, executor exceptions, bounded evidence, and timeout range.

### P02-T04 Live executor test

* `src/IsolatedCopilotRun.Tests/HostToolsExecutorTests.cs` (new, opt-in with `COMPAREMODELS_WSL_TESTS=1`): real network-less executor; proves UID/GID 1000, all capability sets zero, `NoNewPrivs: 1`, working directory `/workspace`, no token-like environment, `/workspace` as the only host mount, write outside `/workspace` fails, all six tools work, symlink and `..` escapes rejected, oversize and timeout rejected, no surviving workload after a backgrounded command, a canary argument never dispatched, and 22 matching `tools.jsonl` records.

### RF-001 Kernel-enforced workspace confinement (follow-up PR)

* `src/IsolatedCopilotRun/images/confine-workspace` (new) is added to the executor image (`executor.Dockerfile`, `RunImages.cs`). Every handler argv is prefixed with `confine-workspace bash|files`; a Landlock ruleset permits writes only beneath `/workspace`, and in `files` mode reads only from `/usr` and `/workspace`. If Landlock is unavailable the wrapper fails closed and the handler records `workspace confinement unavailable`.

## Implementation-Time Plan Updates

* The workspace secret scan was dropped from the live test: `EvidenceStore.ScanTree` cannot open WSL-created symlink reparse points on Windows (pre-existing behaviour, unrelated to this issue; the gate scans the workspace before the agent runs).

## Validation Record

| Check | Scope | Status | Evidence |
|---|---|---|---|
| Release build | `IsolatedCopilotRun.csproj` | Passed | 0 warnings, 0 errors |
| Unit + live tests | `IsolatedCopilotRun.Tests` with `COMPAREMODELS_WSL_TESTS=1` | Passed | 68 passed, 0 failed, 0 skipped |
| Unit + live tests after RF-001 | `IsolatedCopilotRun.Tests` with `COMPAREMODELS_WSL_TESTS=1` | Passed | 69 passed, 0 failed, 0 skipped |
