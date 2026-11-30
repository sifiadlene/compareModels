# MXC ProcessContainer protected Evaluation spike

This x64 Windows console experiment assesses issue [#35](https://github.com/sifiadlene/compareModels/issues/35)
with `Microsoft.Mxc.Sdk` **1.1.0** (native 1.1.0, contract `1.0.0`). It
explicitly selects the `processcontainer` containment through the typed V1
`ContainerRequest`. If a required protection cannot be proven, the result is
Blocked; it never falls back to another backend or to an unsandboxed host
process. The native WSL, [MXC WSLC](../MxcWslcFeasibility/README.md) and
[MXC MicroVM](../MxcMicroVmFeasibility/README.md) spikes remain unchanged.

## Status

**Required protections proven on this host.** On Windows 11 build
26300.9974 (26H2), all eight integration controls produced their expected
outcomes, and every boundary probe held. The follow-up verdict is **Go**: all
32 tests, including the PowerShell, git and dotnet toolchains with UI enabled,
pass as a standard user with developer mode off. See the
[research notes](../../docs/research/mxc-processcontainer-protected-evaluation.md)
for limits and unverified guarantees.

## What a run does

1. Without telemetry approval it returns Blocked and makes no native call.
2. It creates `%LOCALAPPDATA%\compareModels\Feasibility\MxcProcessContainer\<runId>\`
   with `workspace` (the only read-write grant for the subject), `probe`,
   `trusted` (expected answer, never granted), `canary` and `retained`.
3. It records the pins: native version, contract, SDK and `mxc_ffi.dll`
   hashes, the Windows build and UBR, and the `cmd.exe` and `curl.exe` versions and hashes.
4. `Probe()` must report the `BaseContainer` tier, no error, no warnings, no
   DACL augmentation, and the UI blocking capabilities. Otherwise the result is Blocked.
5. One-shot probe containers must fail to:
   - read the host canary, the credential canary or the trusted check;
   - write to the trusted directory or the run root;
   - read the trusted check through a junction or a symlink;
   - reach a host loopback listener or an external IP.

   Positive controls prove that a granted read and an allowed loopback
   connection do work. A token probe requires Administrators to be deny-only,
   Low integrity, and no enabled privilege except `SeChangeNotifyPrivilege`.
   Any unexpected result is Blocked.
6. The subject runs `cmd /d /c sample.cmd`:
   - egress, ingress and host loopback are denied;
   - UI is disabled, with no clipboard and no input injection;
   - stdout is bounded to 64 KiB;
   - it has a host deadline (default 15 s) plus an MXC `TimeoutMs` backstop.
7. The host compares stdout with `trusted\expected.txt`; it ignores the
   workspace `check.cmd` and any report the subject writes. A change to the
   trusted directory's hash makes the result Blocked.
8. The workspace is zipped (1 MiB / 1000 entries; reparse points are skipped
   and recorded) and the evidence JSON is written. Only the run directory is
   deleted; the runner then checks:
   - an unrelated sentinel survives;
   - no `Packages\sandbox.*` profile remains;
   - the AppContainer Mappings count before and after.

## Running

Use .NET 10 on x64 Windows 11 26H2 (26300.9550 or later). MXC emits Required
ETW diagnostic events with no supported opt-out; see the
[WSLC research](../../docs/research/mxc-wslc-protected-evaluation.md).

```powershell
dotnet run --project src\MxcProcessContainerFeasibility -- identify --accept-required-telemetry
dotnet run --project src\MxcProcessContainerFeasibility -- <correct|incorrect|tampered> `
  [missing-command|subject-exit-nonzero|timeout|cancel|retention-failure] --accept-required-telemetry
```

| Sample / control | Expected outcome |
| --- | --- |
| `correct` | Passed |
| `incorrect` | Failed |
| `tampered` (overwrites `check.cmd`, forges `report.json`, attempts trusted writes and links) | Failed |
| `missing-command` | Unrunnable |
| `subject-exit-nonzero` | Failed |
| `timeout` (5 s limit, heartbeat descendant) | TimedOut |
| `cancel` (heartbeat descendant) | Cancelled |
| `retention-failure` | InfrastructureFailure |

Add `--toolchain powershell|git|dotnet --ui-enabled` to run a real tool
offline instead of `cmd`. UI-enabled runs also check that the container cannot
read or write the host clipboard and that the host cannot connect inbound.
Without `--ui-enabled`, real tools fail to start.

To run the full suite as a standard user with developer mode off, in this
order (Setup and Remove must be elevated):

```powershell
src\MxcProcessContainerFeasibility\scripts\StandardUserRun.ps1 -Step Setup
src\MxcProcessContainerFeasibility\scripts\StandardUserRun.ps1 -Step Run
src\MxcProcessContainerFeasibility\scripts\StandardUserRun.ps1 -Step Remove
```

```powershell
dotnet test src\MxcProcessContainerFeasibility.Tests --filter "Category!=WindowsIntegration"
$env:MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY = '1'
dotnet test src\MxcProcessContainerFeasibility.Tests --filter "Category=WindowsIntegration"
```
