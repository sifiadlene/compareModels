# MXC ProcessContainer protected Evaluation research

> Historical. Superseded by
> [ADR 0002](../adr/0002-wsl-containers-and-copilot-sdk-only.md); the spike
> code was removed and remains at commit
> [`c0ea42f`](https://github.com/sifiadlene/compareModels/tree/c0ea42f4790f96f06d16ccd2660b64429104b07c/src/MxcProcessContainerFeasibility).

## Plan and decision

Issue [#35](https://github.com/sifiadlene/compareModels/issues/35) asks whether
MXC ProcessContainer can run the same protected Evaluation as the native WSL
baseline. Windows Tasks stay blocked under
[ADR 0001](../adr/0001-windows-and-linux-task-environments.md) until this is shown.
The spike ([`src/MxcProcessContainerFeasibility`](https://github.com/sifiadlene/compareModels/blob/c0ea42f4790f96f06d16ccd2660b64429104b07c/src/MxcProcessContainerFeasibility/README.md))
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
| Privilege | `processContainer.leastPrivilege` (LPAC) is not exposed in 1.1.0. Contrary to the capability summary in ADR 0001, no least-privilege option is available. The token keeps the host user's SID, here `adlene`, a UAC-filtered administrator at Medium integrity on the host. However, Administrators and the local-admin group are deny-only, the integrity level is Low, and only `SeChangeNotifyPrivilege` is enabled. The runner checks this on every run. |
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
| Tooling | Linux userland | With UI disabled, only `cmd`; other tools hang or fail with `0xC0000142`. With UI enabled, PowerShell, git and offline dotnet work |

## Status

**The required protections are proven on this host.** All eight integration
controls produced their expected outcomes, and all 13 boundary checks held on
every run. The decision to unblock Windows Tasks belongs in ADR 0001 and is
not changed here.

## Follow-up: real toolchains and a Go/No-go verdict

The follow-up adds `--toolchain powershell|git|dotnet` and `--ui-enabled`.

| Area | Observed result and consequence |
| --- | --- |
| UI disabled | Real tools cannot start: `powershell.exe` exits at once with `0xC0000142` (STATUS_DLL_INIT_FAILED) because Win32k is unavailable. Toolchain Evaluations must enable UI. This is an accepted weakening, and the clipboard and input-injection probes below compensate for it. |
| UI enabled | PowerShell (about 23 s), git init/commit/log (about 24 s) and an offline `dotnet build` plus run of a seeded `net10.0` app (about 36 s) all return Passed. The incorrect dotnet sample returns Failed. Tools are pinned by path, version and SHA-256, and HOME, APPDATA, TEMP and the NuGet and dotnet caches point into the workspace. |
| No restore | The workspace `nuget.config` clears every source. Because test frameworks need a package restore, the Evaluation runs `dotnet build` and then the app rather than `dotnet test`. Grants are never widened to make a tool work. |
| Clipboard | A container write fails with `ClipboardPolicy.None` and succeeds with `Write`, which is the positive control. A container read fails even with `Read` or `All`, so the read positive control runs on the host. The read denial may come from the OS rather than the policy. |
| Input injection | Stays blocked when UI is enabled. The unit test asserts the request. |
| Inbound | A `TcpListener` inside the container cannot be reached from the host by default; the connection times out. With host loopback ingress allowed, the host connects and the container prints `accepted`. |
| Host identity | Each evidence file records the host user, whether it is elevated, and the developer-mode value. |

**Go criteria:** under a standard user with developer mode off, every
boundary check holds (including the clipboard and inbound checks), every
toolchain step finishes within its deadline, and all eight outcome cases
classify correctly. Anything else is No-go.

**Verdict: Go**, for this host and these pins, with UI enabled for real
toolchains and the documented-only risks below. Run with
[`scripts\StandardUserRun.ps1`](https://github.com/sifiadlene/compareModels/blob/c0ea42f4790f96f06d16ccd2660b64429104b07c/src/MxcProcessContainerFeasibility/scripts/StandardUserRun.ps1)
as `mxcspike`, a local standard user (BUILTIN\Users only, Medium integrity,
not elevated) with developer mode set to 0:

- all 32 tests passed (4 min 55 s), and the 13 evidence files record that user and developer mode 0;
- all 19 boundary checks held in every Evaluation, including the clipboard and inbound checks;
- the 8 outcome cases classified as expected;
- PowerShell (1.3 s), git (0.4 s) and dotnet (about 5 s per Evaluation) finished within the 180 s deadline.

The same 32 tests also pass as the filtered admin `adlene` with developer mode on.

A first standard-user attempt failed 14 tests with access denied to
`C:\Users\adlene\AppData`. `Start-Process -Credential` had passed the
launching user's environment to the new process. That was a launcher defect,
not an isolation result. The script now takes the profile paths from the
running account's SID. Whether to unblock Windows Tasks is still a decision
for ADR 0001.

## Unverified guarantees and open risks

- **LPAC**: least privilege is not exposed in 1.1.0 (documented only).
- **No image**: host binaries are pinned by hash, but there is no image to pin (documented only).
- **Readable host paths**: any host path whose ACL grants `ALL APPLICATION PACKAGES` is readable. Secrets must never live in such paths.
- **Shared ownership**: the AppContainer Mappings count is system-wide, so a per-run leak can only be inferred from its delta.
- **Single host**: results come from one host. Other builds were not measured.
- **Descendant scope**: descendant detection follows parent PIDs. A process that re-parents or escapes the job would need a separate test.
