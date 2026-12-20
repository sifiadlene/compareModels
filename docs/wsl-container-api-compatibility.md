---
title: WSL container API compatibility
description: Findings on WSL Containers 3.0.5 image commands and effective privileged-mode verification.
---

# WSL container API compatibility

## Version and source

The test pins `Microsoft.WSL.Containers` 3.0.5. The corresponding WSL source tag
is [`3.0.5`](https://github.com/microsoft/WSL/tree/3.0.5), commit
`e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee`. The installed `win-x64`
`wslcsdk.dll` is byte-identical between the NuGet package and the test output
(SHA-256
`B17D70B14C0ADE45B1430F01FAD8433269F0536F7DEE90C019B5F2DAF3BC46C2`).
Local disassembly matches the source flag mask, but the DLL has not been
independently mapped to that source commit.

## Findings

- **`Privileged` has no runtime effect in 3.0.5.** The WinRT setter toggles
  `WSLC_CONTAINER_FLAG_PRIVILEGED`
  ([ContainerSettings.cpp:159-172](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/WslcSDK/winrt/ContainerSettings.cpp#L159-L172)).
  The SDK's `ConvertFlags` mask only retains auto-remove and GPU and marks
  privileged as having no runtime value
  ([wslcsdk.cpp:51-59, 86-91](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/WslcSDK/wslcsdk.cpp#L51-L59)).
  The service's Docker `HostConfig` schema has no `Privileged` member
  ([docker_schema.h:398-424](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/inc/docker_schema.h#L398-L424)).
  Thus `Privileged = false` is not what makes the container non-privileged;
  the value is dropped before container creation.
- **SDK inspection cannot report that value.** The WSL inspection schema
  exposes `CapAdd` and `CapDrop`, but not `Privileged`
  ([wslc_schema.h:90-101](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/inc/wslc_schema.h#L90-L101)).
  A missing property is unreported, not `false`.
- **Effective daemon state has a direct, debug-only check.** While each
  container is alive, the Windows test calls the Docker daemon in that exact
  WSL session with
  `wslc --session <session-display-name> system session run docker inspect`.
  WSL's service IDL describes this process-execution interface as meant for
  debugging
  ([wslc.idl:788](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/service/inc/wslc.idl#L788));
  it is not a supported public inspection API. The test queries the exact ID
  returned by SDK inspection and requires the daemon's ID and name to match
  and `HostConfig.Privileged` to be `false`. Missing CLI/session, timeouts,
  failed commands, malformed output, identity mismatch, missing values, or
  `true` fail the test. This verifies the daemon's effective record, not that
  the SDK property caused it.
- **Kernel evidence checks workload confinement.** The test's Linux probes
  require UID/GID 1000, zero effective, bounding, inheritable, and ambient
  capabilities, and `NoNewPrivs=1`; the meanings of these `/proc` fields are
  documented in [`proc_pid_status(5)`](https://man7.org/linux/man-pages/man5/proc_pid_status.5.html).
  Init capability and seccomp state are recorded as supporting evidence, not
  as proof that the SDK setting was honored.
- **Image entrypoints are not overridden.** WSL sends
  `InitProcess.CommandLine` as the container `Cmd`, while the image entrypoint
  remains active
  ([WSLCContainer.cpp:2777-2785](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/wslcsession/WSLCContainer.cpp#L2777-L2785)).
  The test image therefore has no `ENTRYPOINT`; callers explicitly invoke the
  privilege-drop wrapper for workload processes.

## Verification result

On Windows 10.0.26300 with WSL Containers 3.0.5.0, the Windows integration test
passed with the same-session daemon check for all seven containers. Each
daemon-reported ID matched the corresponding SDK inspection ID, and every
daemon record reported `Privileged=false`. The SDK still reported no
`HostConfig.Privileged` field. The recorded false is the daemon's effective
default, not an effect of `ContainerSettings.Privileged`.

The same run recorded init-state capabilities and seccomp, confirmed the
workload wrapper's zero-capability/`no_new_privs` state, and observed the
`ContainerVolume` workspace as `fuseblk`. The raw directory mounted `0:0`
mode `0777`; trusted provisioning changed it to `1000:1000` mode `0770`,
UID 1001 was denied workspace access, and both UID-1000 roles shared files
with mode `0660`.

The same-session `wslc` check is suitable only as an explicit, version-pinned
maintainer test. Do not expose it to workloads or describe it as a supported
application API. If it is unavailable or changes, fail closed. The milestone's
acceptance of the missing supported query rests on the version-pinned
criterion below, not on this check.

## First-party CLI capture spike

On 2026-11-30, `wslc 3.0.5.0` help exposed `cp` and `export`; both accept
`--session`. The 3.0.5 source registers these commands and the service export
rejects a running container
([`WSLCContainer::Export`](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/wslcsession/WSLCContainer.cpp#L2153-L2160)).
The shipped CLI is first-party, but its `cp`/`export` behavior is not described
in the public WSL container overview. Do not infer a production support
guarantee from source or command help.

The focused [`WslCliCaptureSpikeTests`](../src/WslContainerFeasibility.Tests/WslCliCaptureSpikeTests.cs)
passed against an SDK-created 3.0.5 session on Windows `10.0.26300.9974` and
WSL `3.0.5.0`. `wslc export` rejected the running container; after it was
stopped, `wslc cp <id>:/workspace -` returned a tar stream containing the
expected file and the symlink as a link, without extracting it. Stopped
`wslc export` also worked, but captured the entire container filesystem.
These assertions cover a controlled synthetic tree only; they do not establish
general archive safety or production compatibility.

The focused capture test passed, and a combined run of the protected-Evaluation
and capture tests passed all 13 cases. The NuGet index still lists 3.0.5 as
the latest released SDK. The current default-branch
[`InspectHostConfig`](https://github.com/microsoft/WSL/blob/639f6adc83f85f062679d9a952cbf60758454c27/src/windows/inc/wslc_schema.h#L82-L101)
also omits `Privileged`; this source snapshot is not a released SDK contract.
The test also confirmed that a missing project path returns nonzero and that
the local `wslc exec` process is killed on timeout/cancellation before
container teardown. It did not verify cancellation of an exec request already
accepted by the WSL service.

## Protected evaluator and upgrade gate

The protected evaluator now requires container service `3.0.5` and the installed
`wslc.exe` file version `3.0.5.0`. It does not use debug commands. It records the
pinned release's lack of privileged creation, not a daemon-observed `false`.
The workload and isolation checks still run independently.

The evaluator uses `wslc --session <name> cp --quiet <id>:/workspace -` against
the exact stopped container without following links. It limits binary stdout
to 16 MiB, stderr to 64 KiB, and transport to 20 seconds plus up to five seconds
for local process termination. It retains only complete USTAR archives with
ordinary files and directories under `workspace`, unique portable paths, at
most 4,096 entries, and at most 8 MiB per file. It publishes by rename after
validation and never extracts the archive. An unsafe boundary that blocks the
check from starting also prevents workspace copy. A capture error does not
erase a recorded check result.

An abnormal copy goes straight to termination of its dedicated WSL session
instead of requesting container deletion first. The released
[`WSLCSession::Terminate`](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/wslcsession/WSLCSession.cpp#L3709-L3787)
signals the session, cancels I/O, and shuts down its runtime. Timing in the
integration control is not a general service deadline. On unconfirmed
termination the runner records the cleanup error and preserves session storage.

Before raising the pin, inspect the candidate release's `ConvertFlags` in
`wslcsdk.cpp`, Docker `HostConfig` in `docker_schema.h`, and `InspectHostConfig`
in `wslc_schema.h`. If privileged creation is available, require a supported
effective-state query that confirms it is off; missing evidence still blocks
execution. Repeat the live stopped `cp`/`export`, copy interruption,
descendant-stop, unrelated-session, and protected-check controls on the
candidate release. Microsoft's [public WSL container overview](https://learn.microsoft.com/en-us/windows/wsl/wsl-container)
does not specify the stopped `cp`/`export` contract. The pin and integration
controls mitigate, but do not remove, that compatibility risk.
