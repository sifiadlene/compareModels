<!-- markdownlint-disable-file -->
# Review: issue-44

* Reviewer: independent code-review agent (acceptance review of the uncommitted diff)
* Verdict: one material finding, fixed; no remaining findings

| ID | Severity | Finding | Resolution |
|---|---|---|---|
| RV-001 | Medium | Non-cancellation exceptions from the executor (process start, stdin pipe closed by an early-exiting `create`) bypassed the `tools.jsonl` record, workload cleanup, and poisoning. | `HostToolHandlers.ExecuteAsync` now catches executor exceptions, runs cleanup (poisoning on failure), and returns a recorded `executor failure` rejection. `Wsl.RunExecutorToolAsync` treats a closed stdin pipe as non-fatal so the script's exit code (for example `path already exists`) is reported. Regression test `ExecutorException_IsRecordedAndCleanedUp` added. |

## Acceptance Criteria

| Criterion | Status | Evidence |
|---|---|---|
| Handlers execute only in the executor as UID/GID 1000, no capabilities, `no_new_privs`, confined to `/workspace` | Met | `RunExecutorToolAsync` always prefixes `drop-workload`; live test asserts identity, `/workspace` cwd and sole host mount, and failed write outside it |
| Path escape, oversize output, and timeout rejected and recorded | Met | Unit and live tests assert specific reasons and matching `tools.jsonl` records |
| Executor, its commands, and evidence never receive the token | Met | Fixed environment; secret argv/stdin never dispatched; secret output dropped; evidence scan clean |
| Tests exercise handler entry points directly, without inference | Met | Both test classes call the handlers with no Copilot session |

Validation after fixes: 68/68 tests passed, including the live WSL executor test.
