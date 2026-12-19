# MXC MicroVM protected Evaluation research

> Historical. Superseded by
> [ADR 0002](../adr/0002-wsl-containers-and-copilot-sdk-only.md); the spike
> code was removed and remains at commit
> [`c0ea42f`](https://github.com/sifiadlene/compareModels/tree/c0ea42f4790f96f06d16ccd2660b64429104b07c/src/MxcMicroVmFeasibility).

Issue: [#32](https://github.com/sifiadlene/compareModels/issues/32).
Follows the native WSL baseline (`WslProtectedEvaluationRunner`) and the
[MXC WSLC spike](mxc-wslc-protected-evaluation.md) (#31).

## Plan and decision

Keep this a separate console spike with its own tests, reusing the native
baseline's synthetic samples, acceptance check and digest-pinned Debian image
from `WslContainerFeasibility.Core`. Select MXC's experimental `microvm` (NVX)
backend explicitly through the `1.1.0-alpha` Dev lifecycle contract
(provision, start, exec, stop, deprovision). Verify the boundary with trusted
in-guest execs before any sample code runs. An unavailable backend or an
unverified protection is **Blocked**; there is no fallback to WSLC, process
containment or an unsandboxed path.

Pins: `Microsoft.Mxc.Sdk` 1.1.0 (nupkg SHA256
`3dc3d802bbf7eff1b2360725f4f63c5ba403725ceef1b62091a9e23a5293fb59`),
`Microsoft.Mxc.Sdk.Nvx.Runtime` 1.1.0, and release source
[`c66201839d63cae2239db5e92f1f1d6076cf5181`](https://github.com/microsoft/mxc/tree/c66201839d63cae2239db5e92f1f1d6076cf5181).
Do not derive this release's behavior from newer `main` documentation.

## Primary-source findings

| Area | Release finding and implementation consequence |
| --- | --- |
| Contract | MicroVM is only reachable through the experimental Dev JSON contract `1.1.0-alpha` ([schema](https://github.com/microsoft/mxc/tree/c66201839d63cae2239db5e92f1f1d6076cf5181/schemas)); every object sets `additionalProperties: false`. Provision takes `containment: "microvm"`, `microvm.image` and `microvm.provision.memoryMib`; start/stop/deprovision take only `sandboxId`; exec takes `process.commandLine` and `timeout`. Requests are serialized from `JsonObject` and unit-tested for shape. |
| Runtime bundle | The NVX runtime package stages `aci-edge-sandboxes` (openvmm, guest kernel 6.18.38, initramfs) with a `SHA256SUMS` manifest and runtime ABI `microvm-abi-v2-edge-ramfs-v7`. The runner re-hashes all 147 files and five pinned digests before any native call. `bundle-manifest.json` SHA256 is `8b6ae22abca74a0b9651890a396fc3eb9343eec6264b9d709ebb8d2f010e3f52`. |
| Host prerequisite | NVX runs openvmm on the Windows Hypervisor Platform. On Windows x64 build 26300, WHP is enabled and a MicroVM booted after restarting. |
| Image | `microvm.image` is an OCI reference resolved by NVX on the host, so the first provision pulls the pinned Debian image from its registry. Provisioning with the digest-pinned reference succeeded and the VM booted; independent guest image-identity verification remains outstanding. Guest egress is denied separately. |
| Filesystem | No `filesystem` grant is requested, so the guest should have no host share. The runner verifies this in the guest by rejecting 9p, virtiofs, FUSE, SMB, NFS and drvfs mounts. |
| Network | Egress, ingress and host loopback are denied. The runner requires `lo` to be the only guest interface; a NIC is treated as Blocked rather than relying on policy. |
| Privileges | The contract has no workload user or capability setting. A trusted root exec attempts to run the sample through `setpriv` (UID/GID 65534, cleared groups and capability sets, `NoNewPrivs`) and verifies the effective state and denied writes first. On this guest the bounding set remained nonzero, so the sample did not run. |
| Cancellation | `SpawnInContainerJsonAsync` returns an `MxcProcess`; the host enforces its own deadline and calls `Kill`, then a trusted exec looks for surviving sample descendants by a run-specific marker. |
| Telemetry | Same Required ETW diagnostics as the WSLC spike; native calls are gated behind `--accept-required-telemetry` / `MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1`. |

## Comparison

| Concern | WSL baseline | MXC WSLC | MXC MicroVM |
| --- | --- | --- | --- |
| Isolation unit | WSL container in the shared WSL VM | Same as WSL, through MXC | Dedicated openvmm VM per Evaluation |
| Host-side inspection | Debug WSLC CLI inspect | Debug WSLC CLI inspect | None; in-guest evidence plus host `openvmm` process checks |
| Host files | Granted mounts | None for the evaluator | None requested; verified in guest |
| Network | `none` | `none` | Policy deny; `lo`-only verified in guest |
| Contract maturity | Native | Stable `1.0.0` one-shot | Experimental `1.1.0-alpha` lifecycle |

The MicroVM uses a separate guest kernel rather than a shared-VM container, but
has weaker host-side verification: no supported interface reports the guest's
effective network or mounts. Boundary checks therefore rely on trusted root
execs inside the guest. The full boundary remains unverified on this host.

## Status

**Blocked before sample execution.** On Windows x64 `10.0.26300`, WHP reports
installed and the hypervisor present. With explicit Required-telemetry
acceptance, `identify` listed MicroVM without a tier or capabilities. MXC's
separate consent remained `Undetermined` and its policy was `Unrestricted`;
the acceptance flag does not change either setting. Provisioning with
`docker.io/library/debian@sha256:734a72b3d6142a71993b4bc580ca01d8ca687f77a2c422d96a961d3376b179bc`
succeeded and the VM booted.

The guest's trusted setup ran as root, observed `lo` as its only interface,
found no known host-share filesystem mount, and did not see the synthetic host
credential canary. After switching to UID/GID 65534 with `NoNewPrivs=1`, the
capability bounding set was still `00000000200004fb`, not the all-zero set
required by the WSL baseline. Separate guest probes found that root lacked
`CAP_SETPCAP`; [Linux requires it](https://man7.org/linux/man-pages/man2/PR_CAPBSET_DROP.2const.html)
to drop bounding capabilities. `setpriv --bounding-set=-all` did not clear
the set, and user-namespace creation failed with `Invalid argument`; the
bundled kernel configuration has `CONFIG_USER_NS` disabled. These observations
block this pinned setup, not necessarily every possible MicroVM configuration.

All seven real Windows controls returned **Blocked** at
`PRIVILEGE_DROP_UNVERIFIED`; their assertions for distinct Evaluation outcomes
failed. No candidate or acceptance check ran, so correct/incorrect behavior,
tamper resistance, timeout, cancellation, project capture and check output
remain unverified. All seven VMs were stopped and deprovisioned, their stale IDs
were rejected, and there were no new retained sandbox records or running
`openvmm` processes afterwards.

Initially the runner looked for a top-level sandbox ID, while this release
returns it in `result.sandboxId`; the runner and regression tests now use the
envelope. A second issue, an oversized setup command, was addressed by passing
the encoded trusted script in a guest process environment variable. MXC
dry-run validation accepted the fixed requests for all controls.

Eight older sandbox records have creation times matching the initial failed
provisions. The failed parser did not record their IDs, and timestamps alone
do not establish ownership in a shared environment, so these records were
left untouched. Do not delete shared state or guess opaque IDs; establish
ownership and use a supported cleanup path first.

The 31 managed tests pass with the integration category excluded, and
`verify-bundle` verified all 147 files and the expected ABI. The next step is
to investigate a supported guest/backend configuration that can meet the
existing zero-bounding-set requirement, then repeat the controls and cleanup
checks; do not weaken the boundary or fall back.

## Open risks

- The pinned guest did not permit the required zero capability bounding set;
  another supported configuration has not been demonstrated.
- Protected check writes, project capture, outcomes, and timeout/cancellation
  have not been exercised past the blocked boundary.
- `Kill` might not terminate guest descendants; the collection exec requires
  a completed scan and reports detected survivors as an infrastructure failure.
- If a provision response cannot be parsed, the runner has no ID to
  deprovision. Eight earlier records have unconfirmed ownership and remain.
- In-guest checks cannot independently prove host-side isolation, and the
  full image identity has not been independently verified inside the guest.
