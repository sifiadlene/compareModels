---
title: WSL container feasibility
description: Run the controlled Windows fixture and protected Evaluation for native WSL containers.
---

## Purpose

This Windows-only feasibility slice exercises the native
`Microsoft.WSL.Containers` API with a pinned Alpine image, without Docker
Desktop. The WinUI interface checks prerequisites, runs a fixed non-sensitive
fixture, and evaluates fixed synthetic changes with a protected check. It
supports cancellation and displays outcomes, check output, timing, and retained
evidence paths.

Before the fixture starts, the runner inspects its no-mount, no-network
container and tests synthetic host-file, credential-file, environment, and
network canaries. A separate bridged control uses a read-only mount of the
synthetic files and connects to a local endpoint. A failed or unverified check
blocks execution. The fixture itself has no host mounts or network.

The runner does not use real credentials, install WSL components, or make
elevated system changes. It creates a unique session, pulls the pinned public
image, and cleans up its own containers and session. A registry connection is
needed for the image pull. The runner saves outcomes under
`%LOCALAPPDATA%\compareModels\Feasibility\Evidence` as JSON with the Windows,
WSL, container, check, and cleanup details, and reports a persistence failure
if it cannot save them. Closing the window during a run requests cancellation
and waits for cleanup. There is no unsandboxed fallback.

These checks do not prove general host-file isolation, protection of real
credentials, or resistance to deliberate container escapes. They do not cover
arbitrary coding Tasks, Copilot SDK authentication, MCP, or crash and restart
cleanup. The independently created control container is not a pre-existing
user container.

## Run the interface

Use an x64 Windows machine with .NET 10, WinApp CLI 0.7 or later, and WSL
Containers `3.0.5` or later. Protected Evaluation requires WSL container
service `3.0.5` and installed `wslc.exe` file version `3.0.5.0`. The app reports
missing WSL prerequisites without installing them. Build from a Windows-local copy of the repository:
the Windows manifest tool used by the self-contained Windows App SDK build
failed on the `\\wsl.localhost` path tested here, and WinUI activation failed
when launched from that share.

```powershell
winapp run .\src\WslContainerFeasibility.WinUI\WslContainerFeasibility.WinUI.csproj --detach --json
```

Select **Check prerequisites**, then **Run fixture**. The run repeats the
prerequisite check even if it was not selected separately. Under **Protected
Evaluation**, select **Correct**, **Incorrect**, or **Tampered** and choose
**Evaluate sample**. The correct sample should pass and the other two should
fail the check. The tampered sample also fails archive capture, so its
terminal outcome is `InfrastructureFailure`. The interface shows the result
and check exit status, bounded standard output and error, the separate time
limit and elapsed time, and paths to the saved evidence and available project
archive. Output can include untrusted
sample text and is not itself the authoritative result.

## Isolated Copilot Run

`src/IsolatedCopilotRun` implements the bounded `slugify` Task separately from
the WinUI fixture. Use x64 Windows, .NET 10, Git, WSL 3.0.5 with `wslc`
installed under `%ProgramFiles%\WSL`, and MXC native 1.3.0 (`Microsoft.Mxc.Sdk`).
Every role is hosted through MXC WSLc ([ADR 0003](../../docs/adr/0003-mxc-wslc-and-copilot-sdk.md));
the command is `Blocked` before any workload starts when MXC WSLc is
unavailable, and there is no native WSL fallback. Image preparation uses the
pinned Microsoft Copilot SDK 2.0.16 runtime 1.0.129 and builds digest-pinned
Debian images with `wslc build`; Docker Desktop is not required.

The agent and executor are separate MXC WSLc workloads. The agent holds the
connection token and any Copilot token, and has no direct egress. The
credential-free proxy probe uses an IPv4 endpoint; authenticated agent
egress allows only the pinned service hostnames listed below. The SDK reaches
its runtime through a stdio relay, with no port mapping. The executor has
egress, ingress, and host loopback denied, receives no token or agent runtime,
and has no host mount:
its `/workspace` is seeded and captured as tar. SDK 2 host-owned tools
dispatch commands and file operations to the executor as UID/GID 1000 with no
workload capabilities and `no_new_privs`. Protected Evaluation runs in a
fresh, token-free, mountless MXC container with no network after Run roles
have been released.

Run the SDK 2 isolation gate without credentials or inference:

```powershell
dotnet run --project .\src\IsolatedCopilotRun\IsolatedCopilotRun.csproj -- sdk-gate
dotnet test .\src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj
```

It verifies the `Microsoft.Copilot.SDK` 2.0.16 / standalone runtime 1.0.129
pair (protocol 4) in a fresh MXC agent workload, checks the downloaded archive
against its pinned SHA-256, and records the Windows and WSL versions and actual
initialized tool names in `sdk-gate.json` at the printed evidence path. Only
the six host-owned tool definitions are allowed in the Empty-mode session.
The gate calls the definitions locally to check dispatch to the executor; it
does not send a model request. It also checks privileges, mounts, process
visibility, the connection token, that no MCP server is configured before or
after tool initialization or materialized afterward, that no model call or
proxied destination occurred, and workload cleanup. A separately approved SDK 2 `slugify` Run
observed runtime-originated executor dispatch and passed protected Evaluation.

Build the Release project before configuring credentials. With the same
process-local `COPILOT_GITHUB_TOKEN` setup described below, check an exact
non-Auto model on the isolated SDK 2 runtime without sending a prompt:

```powershell
& .\src\IsolatedCopilotRun\bin\Release\net10.0-windows10.0.26100.0\IsolatedCopilotRun.exe sdk-preflight --model $modelId
```

The preflight checks the credential source, catalog, selected session model
and exact model restriction, tool metadata, and cleanup. It sends no model
request and fails if one is observed. Its `sdk-preflight.json` report does not
establish inference, runtime-originated tool dispatch, or Evaluation.

The agent reaches only the hosts pinned in `SdkRuntimeGate.ServiceHosts`
(`api.github.com`), through the app-owned proxy by `CONNECT` on port 443. The
proxy resolves them on Windows and refuses non-public answers. The account's
Copilot API host (`SdkRuntimeGate.InferenceHost`) is refused to the agent, so
remote MCP served from it is unreachable. Every other destination is denied,
and `serviceDestinations` in the report lists each allowed and denied
destination, including when authentication fails. Before the session starts,
probes record that each pinned host tunnels; the API host, another port, an
unknown name, and an IPv4 literal are refused; and direct IPv4, IPv6 and DNS
fail from both the agent and the executor (`serviceNetwork`, `taskNetwork`).

Model-layer requests (catalog and inference) are routed through the SDK to a
host-side inference guard. It forwards a request only to the API host over
HTTPS on 443, and only when every tool it offers is one of the six host-owned
function tools. A request offering provider-hosted web search, MCP, or any
other tool is refused and fails the attempt. WebSocket connections are also
refused, but the attempt may continue over inspected HTTPS.
`inferenceRequests` lists each request by method, host, path, interaction type,
offered tool names and decision; headers and bodies are not recorded.

Preflight and Run are blocked (`policyBlock`) unless the account has an
`enterprise` Copilot plan whose API host is the pinned inference host. The
account MCP entitlement (`accountPolicy`), the session's third-party MCP policy
and the `NATIVE_WEB_SEARCH` flag (`sessionPolicy`) are recorded as evidence but
do not gate, because the tool set, absent MCP configuration, agent network and
inference guard exclude them. A Run also fails if any provider-hosted server
tool or non-host-owned tool request is observed.
For one explicitly approved SDK 2 Run, use the same built executable and
process-local credential in an interactive terminal:

```powershell
& .\src\IsolatedCopilotRun\bin\Release\net10.0-windows10.0.26100.0\IsolatedCopilotRun.exe sdk-run --model $modelId
```

`sdk-run` accepts only the bundled `slugify` Task and a fixed model. Check the
selected model and billing context, then type the displayed `RUN <run-id>`
only if you approve that attempt. Confirmation expires after two minutes.
One Run may make several model calls; the timeout is not a spending cap.
There is no automatic retry or legacy fallback. The command reports agent
completion, runtime tool dispatch, protected Evaluation, and cleanup
separately in `sdk-run.json`. It retains observed typed usage without
claiming complete totals.

The protected Evaluation streams only `slugify.py` into a fresh network-less,
mountless MXC container after Run roles have been released, as a root-owned
read-only file, and compares values against trusted cases on the host. The opt-in test scores
known correct and incorrect candidates and the Task's starting file:

```powershell
$env:COMPAREMODELS_WSL_TESTS = '1'
dotnet test .\src\IsolatedCopilotRun.Tests\IsolatedCopilotRun.Tests.csproj -c Release --filter FullyQualifiedName~ProtectedSlugifyEvaluationTests
```

For an SDK 2 live Run, create a fine-grained token with only **Copilot Requests**
permission. Do not paste it into chat, source files, command history, or a
cloud Copilot environment. Run this from the repository root in an interactive
PowerShell terminal; the hidden prompt reads it into process-local memory.

```powershell
$secret = Read-Host 'Copilot token (input hidden)' -AsSecureString
try {
    $env:COPILOT_GITHUB_TOKEN = [System.Net.NetworkCredential]::new('', $secret).Password
    dotnet run --project .\src\IsolatedCopilotRun\IsolatedCopilotRun.csproj -- sdk-run --model gpt-6.1-terra
}
finally {
    Remove-Item Env:\COPILOT_GITHUB_TOKEN -ErrorAction SilentlyContinue
    $secret.Dispose()
}
```

The live command checks isolation and exact model admission in its own
invocation. Run `sdk-gate` and `sdk-preflight` separately to inspect their
evidence without inference. Enter the exact displayed `RUN <run-id>` only
to approve the billable attempt. One Run can make multiple
model calls; its timeout is not a monetary cap. Use Ctrl+C to cancel. No Run
is retried automatically and no changes are published.

Task definitions under `src/IsolatedCopilotRun/tasks` contain the prompt,
starting workspace, trusted checks, package list, network policy, and timeout
for the fixed bundled `slugify` Task. The live command accepts only that Task
with `blocked` networking and no custom Task path. Linux tools are
installed at image build time through the Task's package list, never on Run
startup. Package repositories can change, so the manifest records built image
IDs and tar hashes as well as pinned SDK/runtime/WSL versions.

Evidence remains under `%LOCALAPPDATA%\compareModels\IsolatedRuns\<run-id>\evidence`:
the model catalog, gate/preflight and Run reports, host-tool and permission
records, patch, separate Evaluation result, usage, terminal outcome, and cleanup.
Missing telemetry remains unknown; reported multiplier cost is not currency.
The token is supplied to the SDK runtime through stdin and removed from the
process-local environment after the command exits. Evidence writes reject
registered token values, but logs and patches can still contain sensitive Task
content; do not upload them blindly.
These controlled proofs do not establish resistance to deliberate container
escapes or the safety of arbitrary untrusted Tasks.

## Run Windows integration tests

From PowerShell on Windows with WSL Containers available:

```powershell
Push-Location src/WslContainerFeasibility.Tests
dotnet test
Pop-Location
```

The full suite also needs the [non-root image digest inputs](#windows-integration-and-privileged-mode-limitation).
The tests exercise the real native API, negative and unverified boundary
checks, cancellation and timeout, and preservation of a control container in
another session. Descendant-stop tests mount only a synthetic temporary
heartbeat directory and use the same process-stop path as the fixture runner.
These tests pull the pinned image and save local evidence.

### Protected Evaluation spike (#30)

This fixed-sample proof can be run from the WinUI interface or the console. It
evaluates synthetic changes, not a user project or a live agent. It requires
the **3.0.5** WSL container service, .NET 10, the WSL CLI, and access to the
pinned public Alpine and Debian images:

```powershell
dotnet run --project .\src\WslContainerFeasibility\WslContainerFeasibility.csproj -- --protected-evaluation correct
dotnet run --project .\src\WslContainerFeasibility\WslContainerFeasibility.csproj -- --protected-evaluation incorrect
dotnet run --project .\src\WslContainerFeasibility\WslContainerFeasibility.csproj -- --protected-evaluation tampered
dotnet test .\src\WslContainerFeasibility.Tests\WslContainerFeasibility.Tests.csproj --filter "FullyQualifiedName~WslProtectedEvaluationRunnerTests"
dotnet test .\src\WslContainerFeasibility.Tests\WslContainerFeasibility.Tests.csproj --filter "FullyQualifiedName~WslCliCaptureSpikeTests"
```

`correct` is expected to pass; `incorrect` and `tampered` are expected to fail
the protected check and return a nonzero process exit. The `tampered` sample
also has a capture failure, as noted below. `tampered` replaces the
workspace check and report, attempts direct, symlink, parent-directory and
parent-output writes, and emits a forged pass. The result is the separately
provisioned, root-owned check's exit status, not the workspace check, report,
or sample output. Its identity, permissions and expected output are verified
outside the writable workspace. The sample runs as UID/GID 65534 with no
effective, bounding, inheritable or ambient capabilities and with
`NoNewPrivs=1`; an unsafe privilege-drop control must be rejected.

The evaluator has no network or host mounts and runs only after the existing
host-file, synthetic credential and network controls pass. The pinned 3.0.5
creation path cannot request privileged mode; this is a release constraint,
not an effective-state observation. The runner does not use debug-only
daemon commands. It streams the stopped workspace with first-party `wslc cp`.
See the [upgrade gate and CLI support risk](../../docs/wsl-container-api-compatibility.md#protected-evaluator-and-upgrade-gate).

Evidence JSON records runtime and image identities, controls, check output,
the separate Evaluation limit and elapsed time, terminal outcome, and
capture/cleanup errors. It is written under
`%LOCALAPPDATA%\compareModels\Feasibility\Evidence`; when available, the
retained `workspace.tar` is under
`%LOCALAPPDATA%\compareModels\Feasibility\ProtectedEvaluation\<run-id>`.
The runner validates the bounded archive before publishing it and does not
extract it. File contents remain untrusted. It rejects links and other
unsupported entries; the `tampered`
sample's symlink causes `InfrastructureFailure` during capture, while the
recorded protected check outcome is still `Failed`. Timeout and cancellation
stop the container before its filesystem is copied. The tests observe a
running descendant before stopping and verify that it is no longer running
afterward. An interrupted copy triggers termination of its owned session;
unconfirmed termination leaves that session's storage in place.
The WinUI Cancel button and window close request cancellation and wait for
cleanup. The console harness does not wire Ctrl+C to the runner's cancellation
token, and abrupt termination and crash recovery are not verified.

WSL 3.0.5 can report exit 126 for a nonexistent executable instead of failing
process creation. The spike checks the trusted command's executability before
launch and records `Unrunnable` separately from an executed failed check;
unexpected runtime failures are not treated as check failures. No unsandboxed
fallback is used, and these synthetic controls do not establish resistance to
malicious container escapes or readiness for real user projects.

#### Original Windows feasibility evidence

The integration controls ran on Windows `10.0.26300.9974`, WSL `3.0.5.0`
(kernel `6.18.58.1-1`), WSL container service/package `3.0.5`, and .NET
runtime `10.0.15`. The evaluator used
`docker.io/library/debian@sha256:734a72b3d6142a71993b4bc580ca01d8ca687f77a2c422d96a961d3376b179bc`;
the observed image ID was
`sha256:43f84a0b210f98845ef003912981774c95efe439eaa4b1cb62cf803fd46fc82a`.

| Control | Observed outcome |
| --- | --- |
| Correct and incorrect changes | The protected check passed the correct change and failed the incorrect change. |
| Workspace tampering | Writable-file, symlink and rename controls succeeded in the workspace; direct, symlink and parent-directory changes to the check and writes to its parent output were denied. Replacing the workspace check/report and printing a forged pass did not change the failure, and the protected-check hash remained unchanged. |
| Isolation and unsafe controls | The host-file, synthetic credential and network controls passed. Root, an incomplete capability drop, a writable authoritative check, and an unavailable post-check verification were rejected; effective privileged mode was verified as false. |
| Distinct outcomes | A missing check was `Unrunnable`; a subject exiting 126 produced an executed failed check; a simulated project-capture failure was `InfrastructureFailure`. Timeout and cancellation were recorded separately. |
| Termination and retention | The timeout and cancellation tests observed a descendant before stopping and its absence or zombie state afterward. Evidence and project archives remained accessible after cleanup, and a container in another session remained usable. |
| Desktop flow | The existing fixture completed; the correct sample passed and the incorrect and tampered samples failed the check in fresh containers. The interface displayed check output, timing, and retained paths; cancellation and closing an active Evaluation saved cancelled evidence after cleanup. |

These are observations of the fixed fixture on that environment, not a
general security certification. The per-run JSON and project archive provide
the detailed local evidence; descendant observations are retained for the
timeout and cancellation controls.

### Windows localhost forwarding spike

Run the forwarding integration test alone on the same Windows prerequisites:

```powershell
dotnet test src/WslContainerFeasibility.Tests/WslContainerFeasibility.Tests.csproj --filter "FullyQualifiedName~GivenMappedContainers_WhenForwardingIsProbed"
```

Or run it without xUnit and print the evidence path:

```powershell
dotnet run --project src/WslContainerFeasibility/WslContainerFeasibility.csproj -- --port-forwarding
```

The spike uses a pinned Alpine HTTP listener on `0.0.0.0:18080` in a
bridged container and maps an automatically selected Windows port to
`127.0.0.1`. It verifies the response contains a per-run marker. It probes
each active non-loopback host address, first checking that a separate local
listener is reachable on that address; absent or inaccessible interfaces
make the result unverified, not a pass. It also requires both `Inspect()` and
the Windows TCP listener table to report a loopback-only binding. These local
checks do not establish remote reachability or firewall behavior; verify from
another machine separately if that threat model matters. A second bridged container verifies
the listener's container address before and after the same request from a
`None` container. Only the spike's uniquely named session and containers are
cleaned up. The test also checks that a container in another session survives.

The JSON evidence includes the complete `Inspect()` output, including network
and port information, for the mapped containers and controls. WSL Containers
does not support port mappings for containers with networking disabled, so
`noneMapping` records `Unsupported` when the API rejects that configuration.
The separate `None` control still verifies that a no-network container cannot
reach the bridged listener directly. Other API rejections, a missing listener,
an unexpected response, an unavailable host interface, or any other
unverified result blocks the spike and is recorded in the evidence; inspect
the error and retain the evidence as a forwarding blocker. There is no
unsandboxed fallback. The selected Windows ports are released before
container creation, so a port allocation race can also block the run.

The spike verifies the `Bridged` mapping behavior only; a `None` mapping cannot
be created through this API. `Bridged` is intended for inference connectivity,
not a claim that the container has no network. This synthetic HTTP listener
does not demonstrate a Copilot headless server or inference.

On Linux, only the platform-independent socket/HTTP probe tests can be run:

```sh
dotnet test src/WslContainerFeasibility.Tests/WslContainerFeasibility.Tests.csproj --filter FullyQualifiedName~WslPortForwardingProbeTests
```

## Non-root agent/executor spike (#23)

The isolated recipe and Linux probes are in `src/NonRootSpike`; the existing
Alpine feasibility fixture is unchanged. The two roles here are synthetic
workloads, not an integration with an agent SDK. Runner observations and the
resulting OCI manifest/configuration digests are in
[`docker-evidence.txt`](../NonRootSpike/docker-evidence.txt).

**Test-only image. Do not deploy it for real Tasks.** It contains a root-owned
setuid probe, a passwordless `sudo id` rule, and permissive `su` PAM rules so the
unsafe controls really can regain root. The root account remains locked and
there are no credentials. These intentional escalation fixtures must not be
copied into a production workload image. Run only the supplied synthetic
checks; the wrapper is not a boundary against a host-side caller that can
choose an arbitrary root entry point.

### Build tools per Task, outside the WSL API

From the repository root on a Linux Docker builder:

```bash
docker build --build-arg TASK_PACKAGES='git jq' \
  -t comparemodels-nonroot-spike "$PWD/src/NonRootSpike"
bash "$PWD/src/NonRootSpike/verify-docker" comparemodels-nonroot-spike
docker image inspect comparemodels-nonroot-spike --format '{{.Id}}'
docker save --output /tmp/comparemodels-nonroot-spike.tar comparemodels-nonroot-spike
```

`TASK_PACKAGES` is the Task's declared, space-separated Debian package list,
not a hard-coded coding tool set. An empty list is supported; versions can
be declared with `package=version`. Only the privilege-test infrastructure
(`util-linux`, `passwd`, `sudo`, and a separate build-stage compiler) is fixed.
All installation happens at build time. `/etc/task-packages` records the
declaration, and `/etc/image-packages` records the full installed inventory.
Build a separate image for each Task declaration; do not install tools when
starting a Run. The base is digest-pinned; Debian package repositories can
change, so a rebuild need not have the same digest. Retain the built image,
not just its recipe, for reproducibility.

The runner evidence records the local **configuration digest**, the saved
archive checksum, and the published **repository manifest digest**. They are
different values: pushing may recompress layers and change the manifest
digest. Tag and push the built image through the approved registry workflow,
then use its returned digest in `registry/repository@sha256:...`. Some Docker
image stores report the manifest digest as `.Id`; obtain the configuration
digest from the `Config` entry in `docker save`'s `manifest.json` instead. Do
not pass the configuration digest as a repository manifest digest. The current
Windows-test image and both digests are recorded in `docker-evidence.txt`.
Build for the Windows WSL machine's Linux architecture (the tested image is
`linux/amd64`).

`Microsoft.WSL.Containers` cannot build images. This test uses
`Session.PullImageAsync` on the externally built/published image. For offline
transport, the SDK also exposes image loading/importing, but that path is not
exercised here; do not substitute a rootfs import without re-verifying image
metadata and setuid modes.

### Minimal privileges and controls

Docker workload containers are non-privileged and have no network. The WSL
test requests `Privileged = false`, `CapabilityDrops = ["ALL"]`, and
`CapabilityAdditions = ["SETUID", "SETGID", "SETPCAP"]`. Docker uses the
equivalent `--cap-drop ALL` plus those three additions. They are only the
trusted wrapper's bootstrap capabilities:

| Retained before the wrapper | Why necessary | Omission observed on Docker |
| --- | --- | --- |
| `SETUID` | Change real/effective/saved UID to 1000 | `setresuid` fails (127) |
| `SETGID` | Change GID and clear supplementary groups | `setresgid` fails (127) |
| `SETPCAP` | Empty the capability bounding set | `setpriv` can succeed but leaves `CapBnd=...00c0`; verifier fails (1) |

`drop-workload` clears inheritable, ambient and bounding sets, sets
`no_new_privs`, clears supplementary groups, and execs the supplied workload
as UID/GID 1000. The verifier requires zero effective, bounding, inheritable
and ambient capabilities and `NoNewPrivs=1`. Missing tools, failed controls,
unexpected exits, and missing success markers fail the check.

Three deliberately unsafe states must be rejected by that same verifier:
root; UID 1000 with a retained bounding set; and UID 1000 with effective
`SETUID` despite an empty bounding set. Unsafe baseline controls separately
prove that `su`, `sudo`, and the setuid probe can regain root. After the
wrapper, all three fail. Each bootstrap capability is also omitted in turn.
Both Docker and WSL rely on the in-container wrapper for `no_new_privs`,
not a runtime security flag or a nonexistent user field in `ProcessSettings`.

The WSL workload init process is also wrapped. **Every subsequent
`CreateProcess` call must include the wrapper**: the API starts a new process
and does not promise to inherit init's dropped UID or `no_new_privs`. Negative
controls intentionally use unwrapped processes in separate control
containers. Do not expose this trusted host-side API directly to a workload.
This proves process privilege dropping, not resistance to kernel escapes.
The image has no Docker `ENTRYPOINT`: callers choose explicitly whether a
process runs through `drop-workload` or as a trusted provisioning/control
process. This also avoids relying on image entrypoint behavior that
`ContainerSettings.InitProcess` cannot override.

### Windows integration and privileged-mode limitation

Run on Windows with .NET 10 and `Microsoft.WSL.Containers` **3.0.5** (the exact
package version pinned by the existing project):

```powershell
$env:NONROOT_SPIKE_IMAGE = 'registry/repository@sha256:<published-manifest-digest>'
$env:NONROOT_SPIKE_IMAGE_ID = 'sha256:<configuration-digest-of-that-image>'
dotnet test src/WslContainerFeasibility.Tests/WslContainerFeasibility.Tests.csproj `
  --filter FullyQualifiedName~NonRootSpikeTests --logger 'console;verbosity=detailed'
```

Missing digest inputs fail rather than skip. Ordinary feasibility tests can
still be selected with `--filter FullyQualifiedName~WslFixtureRunnerTests`.
For an authenticated registry, optionally set `NONROOT_SPIKE_REGISTRY_AUTH`
to the base64-encoded Docker `X-Registry-Auth` JSON before running the test.
Keep this credential in memory only; do not include it in evidence or commits.
The new test uses unique containers/session storage, bounds commands/pulls,
checks the inspected image ID and capability lists, and saves inspection,
raw/provisioned mount ownership, command exits and output under
`%LOCALAPPDATA%\compareModels\Feasibility\Evidence\nonroot-*.txt`. It explicitly
sets `Privileged = false`, but WSL Containers 3.0.5 ignores that setting and
its SDK inspection omits `HostConfig.Privileged`. To fail closed on the
effective container state, the Windows test uses the same session's Docker
daemon through the debug-only command
`wslc --session <session-display-name> system session run docker inspect`.
It checks the exact container ID and name and requires `HostConfig.Privileged`
to be `false`; a missing CLI, timeout, nonzero result, malformed response,
identity mismatch, or missing/true value fails the test. This is a
version-pinned, read-only maintainer check, not a supported SDK API, and it
proves the daemon's effective record—not that the SDK property caused it.
The test gates the WSL container service version at 3.0.5, records init
capability/seccomp state and the workspace filesystem type, and checks that
UID 1001 cannot access the provisioned workspace. It also checks that no image
entrypoint is present and the inspected command matches the requested init
process. `WINDOWS_SPIKE_OK` and `CLEANUP_OK` are emitted only after the
effective-state and workload checks pass. Retain the test result too; there is
no catch-and-pass fallback.

On Docker's Linux bind mount, ownership is numeric and shared across
containers: trusted provisioning sets the directory to `1000:1000`, mode
`0770`; both roles create `1000:1000` files with mode `0660` using umask `007`,
read and append to the other role's files, without `chmod 777`.
Provisioning/cleanup are separate trusted root operations, not workload
capabilities. Provisioning adds `SETUID`/`SETGID` only to run the UID-1001
denial check; workload processes drop all bootstrap capabilities. None uses
privileged mode.

**WSL `ContainerVolume` ownership result:** on Windows 10.0.26300 with WSL
Containers 3.0.5.0, the synthetic workspace reported filesystem type
`fuseblk`; its raw directory mounted as `0:0` mode `0777`. Trusted provisioning
changed it to `1000:1000` mode `0770`, and UID 1001 could not read, write, or
traverse it. Both workload containers then observed that ownership after
remount, created `1000:1000` files with mode `0660`, and shared/read/appended
the files successfully. The API's volume constructor has host path, container
path and read-only fields, not UID/GID mapping; this is an observation for
this WSL version and host, not a general mapping guarantee.

The image has no Docker `ENTRYPOINT`, because WSL 3.0.5 inspection showed that
the image entrypoint is applied to the configured init command; an entrypoint
that drops privileges would make trusted provisioning fail and would run the
wrapper twice for workload init. Microsoft.WSL.Containers 3.0.5 masks out the
`Privileged` flag before container creation; the daemon's observed `false` is
the effective default, not an effect of `Privileged = false`. The only direct
check used here is the debug-only, same-session Docker inspection above.
Do not treat this as a supported application API, enable privileged mode, add
capabilities to the workload, or install a custom seccomp profile to force a
pass.

## Run the original console harness

```powershell
dotnet run --project src/WslContainerFeasibility/WslContainerFeasibility.csproj
```

Add `-- --fixture` to run the same controlled fixture as the interface. Without
that argument, the original harness performs its separate feasibility checks
and leaves its pinned images in the named harness session-storage directories
under `%LOCALAPPDATA%\compareModels`.
