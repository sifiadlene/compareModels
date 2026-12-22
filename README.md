# compareModels

`compareModels` is an early-stage Windows project for comparing coding-agent
configurations. The repository has a fake-driven Comparison core alongside
feasibility experiments for a bounded isolated Copilot Run and protected
Evaluation. It does not yet have a production Comparison runtime, model
configuration UI, or production evaluator.

Start with the [project overview](docs/project-overview.md) for the implemented
components, architecture, technology stack, and verification boundaries. The
approved product scope is in [requirements](docs/requirements.md) and its
technical status and evidence are in the [specification](docs/spec.md).

The Windows desktop feasibility interface and its run instructions are
documented in [`src/WslContainerFeasibility/README.md`](src/WslContainerFeasibility/README.md).
That guide also describes the [isolated Copilot Run](src/WslContainerFeasibility/README.md#isolated-copilot-run)
console harness, private token entry, and billable-work confirmation.

The public `ComparisonWorkflow` in [`src/ComparisonCore`](src/ComparisonCore/)
keeps history in a local SQLite database and Run artifacts in a sibling folder.
The core's tests use controlled adapters only (no SDK, WSL, or billing):

```powershell
dotnet test .\src\ComparisonCore.Tests\ComparisonCore.Tests.csproj -c Release
```

The selected backend is Microsoft MXC with WSLc containment
([ADR 0003](docs/adr/0003-mxc-wslc-and-copilot-sdk.md)). Existing native WSL
and earlier MXC spike results remain historical evidence in
[`docs/research`](docs/research/).
