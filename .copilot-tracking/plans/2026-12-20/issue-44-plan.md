<!-- markdownlint-disable-file -->
# RPI Plan: Run host-owned tool handlers only in the executor container

## Task Metadata

* Task ID: `sifiadlene/compareModels#44`
* Task slug: `issue-44`
* Plan date: 2026-12-20
* Parent: `#40` (SDK 2 migration). Siblings `#43` and `#45` are merged; `#47` wires these handlers into the end-to-end Run.

## Executive Summary

* Bottom line: Add the six host-owned tool handler entry points (`bash`, `view`, `edit`, `create`, `grep`, `glob`). Every filesystem or process effect runs as one argv in the token-free executor container through `drop-workload` (UID/GID 1000, no capabilities, `no_new_privs`), with `/workspace` as the working directory and as the canonical-path boundary. Path escape, oversize output, timeout, and secret-bearing arguments or outputs are rejected and recorded as bounded evidence.
* Scope: Handlers, the executor process primitive, direct handler tests with a fake runner, and one opt-in no-inference WSL integration test that calls the handler entry points against a real executor. Wiring the handlers into `CreateSessionOptions` for a live Run, removing the mailbox relay, and usage telemetry stay with `#47` and `#46`.
* Confinement definition (PC-001, revised by RF-001): `/workspace` is the only host path mounted into the executor and the working directory of every handler. Every handler argv runs under `/opt/sandbox/confine-workspace`, a kernel-enforced Landlock ruleset applied after `drop-workload`: writes are permitted only beneath `/workspace` (plus `/dev/null`); `bash` may read and execute the token-free image; file tools may read and execute only `/usr` and `/workspace`. If Landlock is unavailable the wrapper fails closed and the call is rejected and recorded.
* Confidence: High for host-side validation and the executor identity (reuses the proven `drop-workload` boundary). High for confinement: Landlock enforces the write boundary for every handler and the read boundary for file tools in the kernel; `realpath` checks remain as early, specific rejections.

## Requirements

| ID | Requirement (issue #44) | Planned evidence |
|---|---|---|
| R1 | Handlers execute only in the executor as UID/GID 1000, no capabilities, `no_new_privs`, confined to `/workspace` | `Wsl.RunExecutorToolAsync` always prefixes `/opt/sandbox/drop-workload` and sets working directory `/workspace`; the live test reads `/proc/self/status` and the mount table through `bash`, and proves writes outside `/workspace` fail |
| R2 | Path escape, oversize output, and timeout are rejected and recorded | Host lexical check plus in-container `realpath -m` check (exit 86); output byte limit with workload kill; timeout with workload kill; every call appends a bounded `tools.jsonl` record |
| R3 | Executor, its commands, and evidence never receive the Copilot token | Fixed `WorkloadEnvironment` (PATH/HOME/LANG only); arguments containing a registered secret are rejected before dispatch; outputs containing one are dropped; `EvidenceStore` refuses secret writes; the live test checks the executor environment and scans the evidence tree for a canary |
| R4 | Tests exercise handler entry points directly, without inference | `HostToolHandlersTests` drive each entry point with a fake executor runner; the opt-in live test (`COMPAREMODELS_WSL_TESTS=1`) drives them against a real executor without any Copilot session |

## Design

* `HostTools.cs` (new)
  * `ExecutorProcessResult(Status, ExitCode, Output)` with `Status` in `completed`, `timeout`, `oversize`.
  * `ExecutorToolRunner` delegate `(argv, stdin, timeout, ct)`; the production binding is `Wsl.RunExecutorToolAsync(executor, ...)`.
  * `HostToolResult(Status, Output, ExitCode, Reason)` with `Status` in `completed`, `failed`, `rejected`.
  * `HostToolHandlers(ExecutorToolRunner run, EvidenceStore evidence)` with `BashAsync(command, timeoutSeconds)`, `ViewAsync(path)`, `CreateAsync(path, fileText)`, `EditAsync(path, oldStr, newStr)`, `GrepAsync(pattern, path)`, `GlobAsync(pattern, path)`.
  * Calls are serialised with a semaphore. After every `bash` call, and on any timeout or oversize, all UID 1000 processes are killed and their absence verified. A failed verification poisons the instance; later calls are rejected (`executor cleanup unverified`).
  * One dispatch point checks the final argv and stdin for registered secrets before the runner is called.
  * Paths: relative paths resolve against `/workspace`; the host lexical check uses `PermissionPolicy.IsInsideWorkspace`; the in-container script re-checks `realpath -m` and exits 86 on escape. `glob` patterns must be relative without `..` segments and every match is re-canonicalised in the container.
  * `edit` is one executor operation: canonical check, then an exact-once byte replacement in place with Debian's essential `perl-base`, bounded to 1 MiB files; only a short status is returned.
  * Limits: arguments 16 KiB (command, pattern, path, old/new strings) and 1 MiB file text; output 64 KiB (`Wsl.OutputLimit`); `bash` timeout 1-600 s (default 120); file tools 30 s.
  * Evidence `tools.jsonl`: `time`, `tool`, `argsSha256`, `status`, `reason`, `exitCode`, `outputBytes`, `durationMs` only; no raw arguments or output.
* `Wsl.cs`: `RunExecutorToolAsync` runs `["/opt/sandbox/drop-workload", ..argv]` with `WorkloadEnvironment`, working directory `/workspace`, optional stdin, and one deadline over stdin and execution; it counts raw bytes from both streams and reports `oversize` without returning partial output.
* `HostToolsExecutorTests` (new, opt-in): builds the executor image, starts one network-less executor with `/workspace` bind-mounted to a fresh directory, runs positive and negative cases through the six handlers, asserts each specific rejection reason and its `tools.jsonl` record, no unintended mutation, no surviving workload, no token in the executor environment, and cleans up.

## Phases

### P01 - Executor primitive and handlers

* T01: Add `Wsl.RunExecutorToolAsync`. Validation: Release build.
* T02: Add `HostTools.cs` handlers. Validation: Release build.

### P02 - Direct tests and live check

* T03: Add `HostToolHandlersTests` (fake runner): relative path resolution; host path escape and glob `..` rejected without dispatch; in-container exit 86 mapped to rejected; oversize and timeout rejected with cleanup; secret in argv or stdin rejected without dispatch and secret outputs dropped; poisoned instance after failed cleanup; bounded evidence fields. Validation: `dotnet test` filtered to the new class.
* T04: Add `HostToolsExecutorTests` and run it with `COMPAREMODELS_WSL_TESTS=1`. Validation: UID/GID 1000, `CapEff`/`CapPrm`/`CapBnd` zero, `NoNewPrivs: 1`, and each negative case rejected for its specific reason.

## Risks and Mitigations

* Concurrent tool calls killing each other's processes or racing path checks: serialised with a semaphore; `bash` survivors killed after every call.
* Exit-code collision: codes 86-88 are interpreted only for file tools whose scripts are fixed; `bash` exit codes are passed through.
* Output events after exit: the result is finalised at exit; the buffer never exceeds the limit, so late events cannot leak unbounded output.

## Out of Scope

* Registering these handlers as SDK tool definitions for a live session, retiring `MailboxRelay`, and the end-to-end `slugify` Run (`#47`).
