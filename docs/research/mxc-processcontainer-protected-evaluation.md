# MXC ProcessContainer protected Evaluation research

## Plan and decision

Issue [#35](https://github.com/sifiadlene/compareModels/issues/35) asks whether
MXC ProcessContainer can run the same protected Evaluation as the native WSL
baseline. Windows Tasks stay blocked under
[ADR 0001](../adr/0001-windows-and-linux-task-environments.md) until this is shown.
The spike ([`src/MxcProcessContainerFeasibility`](../../src/MxcProcessContainerFeasibility/README.md))
uses the following design:

- It explicitly selects `processcontainer`, and any protection it cannot prove makes the result Blocked.
- The evaluator gets one read-write grant: its workspace.
- The check stays on the host, which compares stdout with an expected answer the container cannot reach.
- One-shot probe containers verify each boundary before the Evaluation runs. Each probe has a positive control.

## Pinned environment

| Item | Value |
| --- | --- |
| SDK | `Microsoft.Mxc.Sdk` 1.1.0+c66201839d63 |
| Native | MXC 1.1.0, contract `1.0.0` |
| Windows | 26300.9974 (26H2), x64 |
| Toolchain | `cmd.exe` 10.0.26100.1, `curl.exe` 8.22.0 (hashes in each evidence file) |
| Backend | ProcessContainer, `Probe()` tier `BaseContainer`, no DACL augmentation, no warnings |

## Findings

| Area | Observed result and consequence |
| --- | --- |
| Selection | `Containment.ProcessContainer` is set explicitly. `Probe()` must return `BaseContainer` with no error or warnings, and anything else is Blocked. |
| Filesystem | Reading the host canary, the credential canary and the trusted check is denied ("Access is denied"). Writes to the trusted directory and run root are denied, and the host confirms no file landed. The positive control reads the canary once it is granted read-only. |
| Links | Junction creation is denied. Symlinks can be created (developer mode is on), but reading through them is denied. The tampered sample's link is skipped when the workspace is archived. |
| Network | With egress, ingress and host loopback denied, curl to a host loopback listener fails and the listener sees no connection. curl to `1.1.1.1` also fails. The positive control (egress allowed, `hostLoopback: allow`) does connect, which shows the probe can detect a leak. |
| UI | `ui.disable` with no clipboard and no input injection. `Probe()` reports that every UI block capability is available. |
| Privilege | `processContainer.leastPrivilege` (LPAC) is not exposed in 1.1.0. Contrary to the capability summary in ADR 0001, no least-privilege option is available. The token keeps the host user's SID, here the built-in Administrator (`-500`). However, Administrators and the local-admin group are deny-only, the integrity level is Low, and only `SeChangeNotifyPrivilege` is enabled. The runner checks this on every run. |
| Tamper resistance | The tampered sample rewrites `check.cmd` to always pass, forges `report.json`, prints `CHECK_PASSED`, and tries to write the trusted directory and link to it. The host compare still says Failed, and the trusted directory's hash is unchanged. |
| Outcomes | Correct gives Passed and incorrect gives Failed. A missing root command (`CreateProcessW` error 2, `BackendError`) gives Unrunnable, and so does cmd's exit 9009. A non-zero exit gives Failed. The host deadline gives TimedOut, cancellation gives Cancelled, and a retention failure gives InfrastructureFailure while the summary keeps the earlier outcome. |
| Descendants | `MxcProcess.Id` is the host PID. The runner observes the child `cmd` tree by parent PID. After `Kill()` (timeout or cancel) every observed PID with the same start time is gone and the heartbeat file stops. An MXC `TimeoutMs` expiry also ends the descendants, which is consistent with a kill-on-close job. |
| Cleanup | Only the run directory is deleted, without following links. An unrelated sentinel survives, no `Packages\sandbox.*` profile remains, and the AppContainer Mappings count was unchanged at 122. |
| Telemetry | Same Required ETW diagnostics as the earlier spikes. Native calls need `--accept-required-telemetry` or `MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1`. |

## Comparison

| Concern | WSL baseline | MXC ProcessContainer |
| --- | --- | --- |
| Isolation unit | WSL container in the shared WSL VM | AppContainer-style process container on the host kernel |
| Image | Pinned image digest | None; uses host binaries (pinned by version and hash only) |
| Host files | Granted mounts | Explicit grants; ACL'd paths readable by `ALL APPLICATION PACKAGES` (such as `C:\Windows`) stay readable |
| Network | `none` | Policy deny, verified by loopback and external probes |
| Identity | Container user | Host user SID, filtered: Administrators deny-only, Low integrity |
| Start-up | Seconds | About 0.1 s per Evaluation |
| Tooling | Linux userland | `cmd` only: with Win32k disabled, `whoami`, `timeout`, `waitfor` and `powershell` hang until the deadline |

## Status

**The required protections are proven on this host.** All eight integration
controls produced their expected outcomes, and all 13 boundary checks held on
every run. The decision to unblock Windows Tasks belongs in ADR 0001 and is
not changed here.

## Unverified guarantees and open risks

- **Ingress**: ingress is only denied by policy. No listener inside the container was tested.
- **Fixed sample**: the subject is a fixed `cmd` sample. Other tools, especially GUI or Win32k-dependent ones, are untested and may hang rather than fail.
- **Readable host paths**: any host path whose ACL grants `ALL APPLICATION PACKAGES` is readable. Secrets must never live in such paths.
- **Shared ownership**: the AppContainer Mappings count is system-wide, so a per-run leak can only be inferred from its delta.
- **Single host**: results come from one developer-mode host. Behaviour without developer mode, on other builds, or under a non-admin user was not measured.
- **Descendant scope**: descendant detection follows parent PIDs. A process that re-parents or escapes the job would need a separate test.
