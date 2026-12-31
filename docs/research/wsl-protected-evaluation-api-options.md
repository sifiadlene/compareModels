# WSL protected Evaluation API options

Research and Windows spike results, 2026-11-30.

## Decision

No released WSL Containers SDK exposes effective `Privileged` state. However,
the 3.0.5 normal creation path cannot request privileged mode at all: the SDK
[masks the flag](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/WslcSDK/wslcsdk.cpp#L51-L59)
("has no associated runtime value"), and the serialized Docker `HostConfig`
has no `Privileged` member. Privileged containers remain an open feature
request ([microsoft/WSL#41181](https://github.com/microsoft/WSL/issues/41181)).

**Revised criterion (2026-12-03):** the feasibility milestone accepts this
version-pinned constraint in place of a per-run supported privileged-state
query. The debug-only daemon inspection remains as feasibility test evidence.
Guest controls are still required: non-root execution, all capabilities
dropped, `NoNewPrivs`, protected-check integrity, and the network/mount
controls. On every WSL upgrade, the constraint must be re-verified against the
released source. It applies only to native WSLC; Docker Engine inside an
ordinary WSL distribution is a different path and can run privileged
containers.

The installed first-party `wslc` CLI provides a promising stopped-container
capture route. A focused Windows integration test verified `wslc cp` and
`wslc export` against an SDK-created synthetic container. This is a feasibility
observation, not a documented production contract. At the time of the spike,
the runner still used its debug-only operations. See the
[current evaluator and upgrade gate](../wsl-container-api-compatibility.md#protected-evaluator-and-upgrade-gate)
for the implementation that followed.

**Recommendation from the spike:** treat the WSL boundary as established for the
fixed-sample feasibility proof. The recommended follow-up was to replace the
debug-only capture and inspection, validate archives, check service-side
cancellation, and re-check the version pin.

## Primary-source findings

- The [NuGet version index](https://api.nuget.org/v3-flatcontainer/microsoft.wsl.containers/index.json)
  and [Microsoft WSL releases](https://github.com/microsoft/WSL/releases)
  listed 3.0.5 as the latest released `Microsoft.WSL.Containers` package /
  WSL release when checked.
- The [3.0.5 SDK flag conversion](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/WslcSDK/wslcsdk.cpp#L51-L91)
  drops the `Privileged` flag, and the [inspection schema](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/inc/wslc_schema.h#L90-L101)
  does not expose an effective `Privileged` value. The [service process
  execution interface](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/service/inc/wslc.idl#L788)
  used by the current same-session Docker inspection is explicitly for
  debugging. See the [existing compatibility findings](../wsl-container-api-compatibility.md).
- The current default-branch source, indexed at
  [`639f6adc83f85f062679d9a952cbf60758454c27`](https://github.com/microsoft/WSL/commit/639f6adc83f85f062679d9a952cbf60758454c27),
  still defines `InspectHostConfig` with network, resource, restart-policy,
  and capability fields, but no `Privileged` field
  ([source](https://github.com/microsoft/WSL/blob/639f6adc83f85f062679d9a952cbf60758454c27/src/windows/inc/wslc_schema.h#L82-L101)).
  This supports the finding that neither the latest release nor the inspected
  default branch exposes the required SDK inspection value; it does not rule
  out an unpublished future interface.
- The installed `wslc 3.0.5.0` help lists `cp` and `export`, and both accept
  the global `--session` option. The [copy command source](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/wslc/commands/ContainerCpCommand.cpp#L15-L24)
  exposes archive and follow-link options. The [service export
  implementation](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/wslcsession/WSLCContainer.cpp#L2153-L2160)
  rejects an export while its container is running. The CLI source is
  first-party, but these operations are not described in the
  [public WSL container overview](https://learn.microsoft.com/en-us/windows/wsl/wsl-container);
  first-party source/help is not evidence of a documented support guarantee.

## Windows spike

`WslCliCaptureSpikeTests` creates a disposable WSL session through the 3.0.5
SDK, creates an unmounted synthetic container, and addresses it through
`wslc --session <name>`. On Windows `10.0.26300.9974`, WSL `3.0.5.0` (kernel
`6.18.58.1-1`), and .NET SDK `10.0.404`, the focused test passed:

| Operation | Observation |
| --- | --- |
| `wslc export` while running | Rejected, as expected from the 3.0.5 source. |
| `wslc cp <id>:/workspace -` after stop | Returned a tar stream for the SDK-created container's workspace. The test verified its sample file and preserved `/etc/passwd` symlink entry without extracting the archive. |
| `wslc export --output <file> <id>` after stop | Produced a tar of the container filesystem, including the sample workspace file and symlink. This is broader than project-only capture. |
| Failure and cleanup | A missing project path returned nonzero. Explicit session selection addressed the SDK-created container; the test deleted the container/session and its temporary files. |
| Host command timeout/cancellation | The test terminated the local `wslc exec` process on timeout and cancellation, then stopped the container. It did not independently verify cancellation of an exec request already accepted by the WSL service. |

The focused capture test passed with the failure, timeout, and cancellation
controls, and the combined protected-Evaluation and capture filter passed all
13 tests.

The archive assertions cover a controlled synthetic tree only. They are not a
general archive sanitizer or proof that arbitrary captured data is safe to
extract. `cp` without `--follow-link` preserved the fixture symlink; do not
assume equivalent behavior for other CLI versions without testing them.

Re-run the spike with:

```powershell
dotnet test .\src\WslContainerFeasibility.Tests\WslContainerFeasibility.Tests.csproj --filter "FullyQualifiedName~WslCliCaptureSpikeTests"
```

## Remaining work and limits

This is the follow-up recorded at the time of the spike. The later
[compatibility gate](../wsl-container-api-compatibility.md#protected-evaluator-and-upgrade-gate)
describes the implemented capture and its remaining support limits.

1. Production hardening (follow-up): replace the debug-only capture with
   `wslc cp` and replace the debug inspection. Add hostile-archive validation
   and verify service-side cancellation. Confirm the CLI support contract.
2. On each WSL upgrade, re-check that the SDK still cannot request privileged
   mode. If a release adds privileged support, require a supported effective
   query before relying on it.
3. Alternative backends are not needed for this milestone. Existing evidence
   is in the [WSLC](mxc-wslc-protected-evaluation.md),
   [MicroVM](mxc-microvm-protected-evaluation.md), and
   [ProcessContainer](mxc-processcontainer-protected-evaluation.md) notes.
