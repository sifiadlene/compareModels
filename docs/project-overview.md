# Project overview

## Status and purpose

`compareModels` is intended to become a local Windows application for comparing
coding-agent configurations on reproducible repository-editing tasks. The
approved version-one product scope is described in
[requirements.md](requirements.md).

**The repository is not the finished application.** It contains a fake-driven
Comparison core and controlled experiments for Windows/WSL container behavior,
Copilot SDK connectivity, Linux workload privilege dropping, and a bounded
isolated Copilot coding Run with protected Evaluation. The core schedules and
persists repeated Runs. A separate one-Run WinUI app checks pinned inputs,
runs a protected baseline, and uses the guarded Enterprise profile from
[#70](https://github.com/sifiadlene/compareModels/issues/70). One separately
approved WinUI smoke passed protected Evaluation and reopened the same saved
result after cleanup. The controlled proofs do not establish that arbitrary
untrusted coding work is safely isolated.

Canonical product vocabulary is in the root [glossary](../GLOSSARY.md).

## Implemented components

| Component | Purpose and current behavior |
| --- | --- |
| `src/ComparisonCore` | Platform-neutral public workflow for declaring a Comparison, scheduling Runs through injected adapters, and inspecting retained outcomes and artifacts. SQLite stores snapshots and results; reopening the history marks unfinished Runs interrupted without retrying them. |
| `src/ComparisonCore.Tests` | Tests the public workflow with controlled adapters and temporary SQLite and artifact storage. No live SDK, WSL, or WinUI dependency. |
| `src/CompareModels.WinUI` | One-Run setup and local history. Preflight verifies a pinned Git commit, a protected Python check, and the fixed Enterprise strategy without submitting a prompt. |
| `src/WslContainerFeasibility.WinUI` | WinUI 3 desktop interface for checking WSL container prerequisites, running the controlled fixture, viewing progress and JSON evidence location, cancelling, and waiting for cleanup when closing. |
| `src/WslContainerFeasibility.Core` | Shared Windows-targeted implementation. `WslFixtureRunner` checks the container setup and synthetic boundaries; `WslPortForwardingRunner` probes Windows forwarding. `WslProtectedEvaluationRunner` separately evaluates fixed synthetic changes with a protected check and retains local evidence. |
| `src/WslContainerFeasibility` | Console feasibility harness. The default path runs additional boundary and cleanup checks. `--fixture` runs the UI fixture, `--port-forwarding` runs the forwarding probe, and `--protected-evaluation` runs one fixed Evaluation sample. |
| `src/WslContainerFeasibility.Tests` | xUnit coverage that uses the native Windows WSL Containers API for fixture, boundary, forwarding, protected Evaluation, cancellation/timeout, cleanup, and non-root spike tests. These integration tests require the Windows/WSL prerequisites and may pull pinned images. |
| `src/CopilotHeadlessFeasibility` | Separate .NET console experiment using the official Copilot SDK to connect to a headless Copilot CLI, inspect SDK/runtime compatibility, and initialize a restricted tool configuration with a non-executing MCP stub. It sends no prompt and performs no inference. |
| `src/CopilotHeadlessFeasibility.Tests` | Tests the headless server connection-token behavior and the SDK/tool initialization experiment. The live test requires a separately supplied, verified CLI binary and is not part of the WSL test suite. |
| `src/IsolatedCopilotRun` | SDK 2 console harness for the bounded `slugify` Run and shared WSLc primitives for WinUI preflight, guarded execution, candidate capture, and protected Evaluation. The desktop does not launch the console fixture or use it as an execution fallback. |
| `src/IsolatedCopilotRun.Tests` | Focused SDK 2 permission, host-tool, MCP, evidence, and missing-telemetry checks; opt-in MXC WSLc integration coverage exercises executor network and credential isolation, the agent's proxy scope, and protected Evaluation. |
| `src/NonRootSpike` | Test-only Debian image recipe and Linux probes for workload privilege dropping. It is exercised by a WSL integration test using an externally built image. The test image intentionally contains unsafe privilege-escalation controls; it is not a Task image or production base image. |

The Copilot SDK experiment and the WSL interface are independent prototypes;
the interface does not launch Copilot or submit coding work to a model.

## Architecture

The WSL executable paths share the feasibility core. The isolated Run console
integrates the pinned SDK/CLI with separate MXC WSLc agent, executor, and
Evaluation workloads ([ADR 0003](adr/0003-mxc-wslc-and-copilot-sdk.md)); it
does not use the feasibility core or the native WSL API. Its flow and commands
are in the
[isolated Run guide](../src/WslContainerFeasibility/README.md#isolated-copilot-run).
The following diagram covers only the original native-WSL fixture and spike
paths, which are historical evidence and remain separate from the desktop
coding workflow.

```mermaid
flowchart LR
    User[Developer]

    subgraph WSL[Historical native WSL feasibility application]
        UI[WinUI 3 interface]
        Console[Console harness]
        Core[WslContainerFeasibility.Core]
        Fixture[WslFixtureRunner]
        Forwarding[WslPortForwardingRunner]
        Evaluation[WslProtectedEvaluationRunner]
        API[Microsoft.WSL.Containers API]
        Session[App-owned WSL session]
        Alpine[Pinned Alpine container]
        Debian[Pinned Debian evaluator]
        HostProbe[Windows loopback endpoint]
        Evidence[Local evidence and project archive]

        UI --> Core
        Console --> Core
        Core --> Fixture
        Core --> Forwarding
        Core --> Evaluation
        Fixture --> API
        Forwarding --> API
        Evaluation --> API
        API --> Session
        Session --> Alpine
        Session --> Debian
        Fixture --> HostProbe
        Forwarding --> HostProbe
        Fixture --> Evidence
        Forwarding --> Evidence
        Evaluation --> Evidence
    end

    subgraph SDK[Separate Copilot SDK experiment]
        Headless[CopilotHeadlessFeasibility]
        SDKClient[GitHub.Copilot.SDK]
        CLI[Headless Copilot CLI]
        MCP[Non-executing MCP stub]
        Headless --> SDKClient
        SDKClient --> CLI
        CLI --> MCP
    end

    subgraph NonRoot[Separate Linux privilege-drop spike]
        Recipe[NonRootSpike image recipe]
        Checks[Privilege and shared-workspace probes]
        Recipe --> Checks
    end

    User --> UI
    User --> Console
    User -. separate compatibility experiment .-> Headless
    User -. separate image/test workflow .-> Recipe
```

### Controlled fixture flow

The fixture fails closed: the runner does not start the synthetic task until
the required container configuration and canary checks pass. The positive
controls use explicitly bridged containers; the fixture container itself is
expected to have no mounts and no network.

```mermaid
sequenceDiagram
    actor User
    participant UI as WinUI or console
    participant Runner as WslFixtureRunner
    participant WSL as WSL Containers API
    participant Probe as Synthetic Windows endpoint
    participant Evidence as Local evidence file

    User->>UI: Start fixture
    UI->>Runner: RunAsync(progress, cancellation)
    Runner->>Runner: Check Windows and WSL prerequisites
    Runner->>WSL: Start a unique session and pull pinned Alpine image
    Runner->>WSL: Create no-network, no-mount task container
    Runner->>WSL: Inspect configuration and probe synthetic canaries
    Runner->>WSL: Run bridged positive controls
    WSL->>Probe: Connect from bridged control container
    Runner->>WSL: Verify no-network task container cannot connect
    alt Every required check passes
        Runner->>WSL: Run fixed arithmetic fixture
        WSL-->>Runner: Exit status and RESULT=42
    else Any check fails or cannot be verified
        Runner->>Runner: Block fixture execution
    end
    Runner->>WSL: Stop/delete owned containers and terminate session
    Runner->>Evidence: Persist outcome, checks, versions, and errors
    Evidence-->>UI: Evidence path and terminal outcome
    UI-->>User: Show result and evidence location
```

## Feasibility features and boundaries

| Experiment | Demonstrated by this repository | Not established by the experiment |
| --- | --- | --- |
| WSL fixture and boundary probes | A fixed Alpine fixture computes `19 + 23`; the runner checks container inspection settings, synthetic host-file and credential-file/environment canaries, and a synthetic network endpoint. It records blocked, failed, cancelled, timed-out, and completed outcomes, then cleans up its own resources. | General protection of host files or real credentials, resistance to deliberate container escapes, arbitrary project transfer, or isolation sufficient for untrusted coding agents. |
| Windows port forwarding | A bridged container listener is probed through a Windows loopback mapping; the runner inspects the binding, checks active host interfaces, and uses bridged/no-network controls. | Remote reachability or firewall behavior from another machine, Copilot inference connectivity, or a no-network port mapping supported by the API. A `None`-network mapping may be reported unsupported. |
| Copilot SDK/headless CLI | A version-pinned SDK connects to a compatible headless CLI and initializes a requested tool configuration without inference. The test checks valid, invalid, and missing connection-token behavior. | Authenticated model discovery in the unauthenticated fixture, effective permission policy, complete support for every requested tool, sandboxing, credential isolation, or working integration with the WSL application. |
| Non-root workload spike | A test-only image and probes check UID/GID dropping, capability clearing, `no_new_privs`, blocked escalation controls, and a synthetic shared workspace under the tested Docker/WSL configuration. | A general kernel/host security boundary, a production-ready workload image, or integration with an agent SDK. The image includes deliberate escalation fixtures and must not be used for real Tasks. |

For version-specific observations, test prerequisites, and complete procedures,
see the [WSL feasibility guide](../src/WslContainerFeasibility/README.md) and
the evidence and caveats in [spec.md](spec.md). A passing controlled check is
limited to its stated configuration; an unverified check is not a pass.

## Technology stack

| Area | Technology | Repository pin or target |
| --- | --- | --- |
| Language/runtime | C# and .NET | .NET 10; Windows projects target `net10.0-windows10.0.26100.0`. |
| Desktop UI | WinUI 3 and Windows App SDK | `Microsoft.WindowsAppSDK` `1.8.260921001`; Windows SDK package `10.0.26100.80`; self-contained `win-x64` app. |
| Linux container API | MXC WSLc (`Microsoft.Mxc.Sdk`) for the isolated Run; native `Microsoft.WSL.Containers` only in the historical feasibility projects | `Microsoft.Mxc.Sdk` `1.3.0` (ADR 0003). The feasibility projects use NuGet package `Microsoft.WSL.Containers` `3.0.5` and require WSL container runtime `3.0.5` or later. Neither is a Docker Desktop dependency. |
| Fixture image | Alpine Linux | Image reference is pinned to manifest digest `sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f`. |
| Copilot integration experiment | `GitHub.Copilot.SDK` and headless Copilot CLI | SDK package `1.0.34`; the experiment/test evidence targets CLI `1.0.112` and protocol `3`. This is not yet a production integration. |
| Test framework | xUnit and Microsoft Test SDK | xUnit `2.9.3`; `Microsoft.NET.Test.Sdk` `17.14.1`; Visual Studio runner `3.1.5`. |
| Privilege-drop image experiment | Dockerfile, Debian, Linux utilities | Digest-pinned Debian Bookworm base; an externally built image is consumed by the WSL integration test. The recipe is test-only. |
| Evidence format | JSON files on the local machine | WSL runner evidence is stored under `%LOCALAPPDATA%\compareModels\Feasibility\Evidence`. Session storage is cleaned after the runner has confirmed session termination. |

## Source layout

```text
.
├── README.md
├── GLOSSARY.md
├── docs/
│   ├── project-overview.md
│   ├── requirements.md
│   ├── spec.md
│   └── research/ and agents/
└── src/
    ├── WslContainerFeasibility.Core/
    ├── WslContainerFeasibility.WinUI/
    ├── WslContainerFeasibility/
    ├── WslContainerFeasibility.Tests/
    ├── CopilotHeadlessFeasibility/
    ├── CopilotHeadlessFeasibility.Tests/
    └── NonRootSpike/
```

The main WSL implementation is split between UI/console entry points and the
shared Core project. `ContainerOperations` centralizes common container
creation, cleanup, and Windows-to-WSL path conversion. `FixtureResults` defines
the fixture outcome and result records. Runner evidence records include
environment/version details, per-check results, process output where
appropriate, and cleanup errors.

## Build and verification

Build the WinUI interface from a Windows-local checkout:

```powershell
dotnet build src/WslContainerFeasibility.WinUI/WslContainerFeasibility.WinUI.csproj
```

Run the WSL integration tests on Windows with WSL Containers available:

```powershell
dotnet test src/WslContainerFeasibility.Tests/WslContainerFeasibility.Tests.csproj
```

The tests exercise the real native API and may pull the pinned image and write
local evidence. The test-only non-root spike requires the external image
digest inputs described in the
[WSL feasibility guide](../src/WslContainerFeasibility/README.md).

The Copilot headless live test has different prerequisites: a verified CLI
binary must be provided through `COPILOT_CLI_PATH`. Its Linux x64 reproduction
steps and expected unverified/authentication outcomes are recorded in
[spec.md](spec.md#copilot-sdk-to-headless-cli-feasibility). These test tracks
should not be interpreted as proof that the full product is ready.

## Product scope still to build

The isolated Run is a bounded proof, not the general Comparison workflow.
The approved requirements still call for arbitrary repository preparation,
reusable Configurations, repeated Runs, product-level Correctness and usage
reporting, local history, and explicit exports. General crash recovery and
comparison persistence remain open engineering work. The console proof does
not add these features to the WinUI interface.

Continue to use [requirements.md](requirements.md) for intended behavior and
[spec.md](spec.md) for the evidence and feasibility gates. Do not weaken a
required boundary or fall back to unsandboxed execution when a restriction
cannot be verified.
