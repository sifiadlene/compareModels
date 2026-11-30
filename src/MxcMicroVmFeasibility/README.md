# MXC MicroVM protected Evaluation spike

This x64 Windows console experiment assesses issue [#32](https://github.com/sifiadlene/compareModels/issues/32)
with `Microsoft.Mxc.Sdk` **1.1.0** and `Microsoft.Mxc.Sdk.Nvx.Runtime` **1.1.0**,
explicitly selecting the experimental `microvm` (NVX) containment through the
`1.1.0-alpha` Dev lifecycle contract. It does not adopt MXC for the
application, and it never falls back to WSLC, process containment, or an
unsandboxed host path. The native WSL and [MXC WSLC](../MxcWslcFeasibility/README.md)
spikes remain unchanged.

## Status

**Blocked: the required privilege boundary could not be established.** After
WHP was enabled and Windows restarted, the pinned MicroVM booted. All seven
integration controls stopped before executing a sample because the guest's
capability bounding set remained nonzero after the privilege drop. The tests
therefore failed their expected-outcome assertions; none demonstrated a passed
or failed Evaluation. See the
[research notes](../../docs/research/mxc-microvm-protected-evaluation.md).

The seven VMs were stopped and deprovisioned, their stale IDs were rejected,
and no new sandbox records or `openvmm` processes remained. Eight older
sandbox records have timestamps matching earlier attempts that failed to
parse the provision response. Their ownership is unconfirmed, so they were not
removed.

## Prerequisites and telemetry

Use .NET 10 on x64 Windows with WHP enabled. The NVX runtime package stages the
`aci-edge-sandboxes` bundle (openvmm, guest kernel and initramfs) next to the
executable. The runner re-hashes all of its files against `SHA256SUMS`, checks
pinned digests and the runtime ABI `microvm-abi-v2-edge-ramfs-v7`, and blocks on
any mismatch.

The packaged MXC binary emits Required ETW diagnostic events and has no
supported opt-out; see the [WSLC research](../../docs/research/mxc-wslc-protected-evaluation.md)
for the documented scope. The runner reads MXC consent/policy state without
changing it. No live agent, token, user project, or inference is used. Only the
supplied synthetic samples are supported.

## Run

The managed bundle check needs no native MXC call or telemetry acceptance:

```powershell
dotnet run --project .\src\MxcMicroVmFeasibility\MxcMicroVmFeasibility.csproj -- verify-bundle
```

After accepting Required diagnostics and the host-side image pull, and enabling
WHP, these commands exercise the spike. On the observed guest they remain
Blocked until the privilege boundary can be established:

```powershell
$p = '.\src\MxcMicroVmFeasibility\MxcMicroVmFeasibility.csproj'
dotnet run --project $p -- identify --accept-required-telemetry
dotnet run --project $p -- correct --accept-required-telemetry
dotnet run --project $p -- incorrect --accept-required-telemetry
dotnet run --project $p -- tampered --accept-required-telemetry
dotnet run --project $p -- correct timeout --accept-required-telemetry
```

Other controls are `missing-check`, `subject-exit-126` and `cancel`. Only a
`Passed` outcome exits zero. Missing prerequisites, an unavailable backend,
unverified protections and infrastructure failures are never passes. Ctrl+C
requests cancellation; cleanup still runs.

## Boundary

Each Evaluation provisions its own MicroVM (512 MiB) from the native baseline's
digest-pinned Debian image. Egress, ingress and host loopback are denied, and **no filesystem grants** are
requested. The guest is checked for host-share filesystem mounts.

1. A trusted root exec verifies, before any sample code runs, that it is root,
   that `lo` is the only network interface, that `/proc/self/mountinfo` has no
   host-share filesystem, and that a host-only synthetic credential canary
   environment variable is absent. Any failure is **Blocked**.
2. It writes the acceptance check under root-owned `/opt/comparemodels-evaluation`,
   keeps the authoritative status and logs in root-only `/run/comparemodels-evaluation`,
   and verifies that UID/GID 65534 without capabilities and with `NoNewPrivs=1`
   cannot modify the check, the state directory or the status file.
3. The evaluator runs the sample and check with `setpriv` privilege dropping.
   All candidate output is redirected to root-only files. The MXC process
   timeout and a host deadline both apply; the host calls `Kill` on deadline or
   cancellation.
4. A trusted collection exec reads the status, re-runs check integrity
   (required for a Passed or Failed outcome), looks for surviving sample
   descendants and base64-encodes the check log, so candidate output cannot
   inject trusted marker lines. An incomplete descendant scan or a surviving
   sample descendant is an infrastructure failure, including after timeout or
   cancellation.
5. A size-limited tar of `/workspace` is validated (contained, unique paths;
   1 MiB) and retained. A passing check is an infrastructure failure if the
   archive or check log is unavailable. Then the VM is stopped and
   deprovisioned, a stale-ID start must be rejected as `StaleId`, and no
   `openvmm` process started by the run may remain. Cleanup failures downgrade
   a pass to an infrastructure failure.

## Retained evidence

JSON Run evidence is written to
`%LOCALAPPDATA%\compareModels\Feasibility\Evidence\<run-id>.json`; MXC error
details are not recorded, only codes and operations. The workspace archive is
`%LOCALAPPDATA%\compareModels\Feasibility\MxcMicroVm\<run-id>\workspace.tar`.
It is **untrusted and may contain Linux symlinks**; the runner does not extract
it.

## Tests

```powershell
dotnet test .\src\MxcMicroVmFeasibility.Tests\MxcMicroVmFeasibility.Tests.csproj --filter "Category!=WindowsIntegration"
```

These unit tests need no approval. The `WindowsIntegration` controls run real
MicroVMs and fail fast unless `MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1` is set
as an explicit acceptance action. On the observed guest all seven currently
fail because the boundary is Blocked before the samples run.

## Limitations

The Windows host cannot independently inspect the guest as WSLC inspection
did; the boundary evidence comes from trusted in-guest execs, from the request
having no filesystem grants, and from host process checks. `microvm` is an
experimental, alpha contract. A native lifecycle call cannot be cancelled: if
one overruns its bound, the run records a cleanup error (never a pass), waits
again during cleanup, and releases any late VM or process in a best-effort
completion handler that only works while the host process is alive. These fixed controls do not prove resistance to
malicious guest-to-host escapes or readiness for arbitrary projects.
