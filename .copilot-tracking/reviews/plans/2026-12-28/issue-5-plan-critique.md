<!-- markdownlint-disable-file -->
# RPI Plan Critique: Prove network and MCP enforcement on MXC WSLc

## Metadata

* Task ID: sifiadlene/compareModels#5
* Critique date: 2026-12-28
* Plan: .copilot-tracking/plans/2026-12-28/issue-5-plan.md
* Critique execution: Complete
* Critique depth: standard
* Depth provenance: default (user asked to "critic it" without naming a depth)
* Critique type: initial
* Earlier critique: not applicable

## Inputs and Criterion Boundary

* Task context and caller requirements: issue #5 acceptance criteria AC1 through AC4; non-goals that belong to #70 and #11.
* Research and evidence considered: docs/adr/0003-mxc-wslc-and-copilot-sdk.md, docs/research/mxc-wslc-protected-evaluation.md, src/IsolatedCopilotRun, src/IsolatedCopilotRun.Tests, src/MxcTaskNetwork, src/MxcTaskNetwork.Tests, and the reflected public surfaces of Microsoft.Mxc.Sdk 1.3.0 and Microsoft.Copilot.SDK 2.0.16.
* Decisions, dependencies, task Goals, and task Requirements considered: D1 (user chose A), D2 and D3 (resolved by P01 evidence), D4, FR-001 through FR-004, NFR-001 through NFR-004, and P01 through P06.
* Assessment boundary: the plan and the supplied repository evidence. No live Windows/WSLc observations are available, so the critique cannot confirm MXC runtime behavior.

## Lens Assessments

| Lens | Scope | Reasoning effort and source | Status | Candidates |
|---|---|---|---|---|
| Coverage | All phases | low (selected) | Complete | 4 adopted (PC-001 through PC-004); 0 rejected |
| Evidence | All phases | medium (selected) | Complete | 7 adopted (PC-009 through PC-014; EV-02 merged into PC-007, keeping its severity because the user-owned #5 body already rescopes); 0 rejected |
| Executability | All phases | medium (selected) | Complete | 10 candidates: 1, 2 and 8 merged into PC-015; 3 to PC-016; 4 to PC-017; 5 to PC-018; 6 and 7 to PC-019; 9 to PC-020; 10 to PC-021; 11 duplicates PC-014 |
| Risk | All phases | medium (selected) | Complete | 4 adopted (PC-005 through PC-008; candidate 1 downgraded from High to Medium, candidates 2 and 5 merged into PC-006); 1 rejected: Required ETW telemetry was already accepted by ADR 0003 and exercised in #49, so it is not a new user decision |

## Coverage Assessment

| Requirement, research, phase, or task ID | Coverage | Evidence or concern |
|---|---|---|
| FR-001 (AC1) | Partial | PC-003, PC-017 |
| FR-002 (AC2) | Partial | PC-015, PC-016 |
| FR-003 (AC3) | Partial | PC-004, PC-009 |
| FR-004 (AC4) | Partial | PC-001, PC-002, PC-018, PC-019 |
| NFR-001 through NFR-003 | Covered | |
| NFR-004 | Partial | PC-006 |
| P01 | Partial | PC-005, PC-010, PC-020, PC-021 |

## Verdict

* Verdict: Revise
* Rationale: five High findings (PC-009, PC-015, PC-016, PC-017, PC-018) would make implementation fail or miss an AC as written. All of them have direct planner corrections.

## Findings

<!-- rpi:critique id=PC-001 -->
### PC-001 [Medium]: No task proves the no-fallback rule

* Related IDs: FR-004, NFR-003, P02, P06-T01
* Evidence: issue #5 AC4; P06-T01 asserts only the passing path.
* Concern: no task exercises the path where WSLc is unavailable or the version is unsupported, so nothing shows the command stops without native WSL or a host process.
* Impact: the "no fallback" half of AC4 is claimed but never shown.
* Smallest useful change: add a unit-level check that `GetUnsupportedReason` being non-null makes the command stop with `Blocked` before any workload is created. Add a structural check that `IsolatedCopilotRun` has no `Microsoft.WSL.Containers` reference.
* Action owner: planning parent
* Exact resolving evidence: P02-T02 or P06-T01 Requirements name both checks.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-002 -->
### PC-002 [Medium]: Cleanup of test workloads and proxies is not required

* Related IDs: FR-004, NFR-004, P03-T01, P04-T01, P06-T01
* Evidence: P06-T01 checks only WSLc sessions and runtime ports.
* Concern: the P03 and P04 tests create MXC workloads and `AllowlistProxy` instances, but no task requires them to be deprovisioned and disposed, or that the cleanup be recorded.
* Impact: AC4's "cleanup of workloads and proxies" evidence would be incomplete.
* Smallest useful change: P06-T01 requires deprovision and proxy-disposal assertions in every integration test and the cleanup record.
* Action owner: planning parent
* Exact resolving evidence: the P06-T01 Requirements line.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-003 -->
### PC-003 [Medium]: Evaluation credential absence is not exercised by any run

* Related IDs: FR-001, P03-T02, P02-T02
* Evidence: P03-T02 names the Evaluation but no task runs it in the credential-free path. The Evaluation is one-shot, so a later probe cannot observe it.
* Concern: the Evaluation half of AC1 has no concrete observation.
* Impact: AC1 is only partly evidenced.
* Smallest useful change: P03-T02 runs `ProtectedSlugifyEvaluation` while the agent holds the canary, with in-workload probes, and checks the Evaluation's environment, process table, and outputs.
* Action owner: planning parent
* Exact resolving evidence: P03-T02 Goals and Details.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-004 -->
### PC-004 [Medium]: The pre-initialization tool check accepts an empty set without saying why

* Related IDs: FR-003, P05-T01
* Evidence: P05-T01 Details: "Accept 'empty or exactly the six'".
* Concern: the before-initialization half of AC3 never asserts that no web or MCP tools are present at that point.
* Impact: a weaker reading of AC3.
* Smallest useful change: the before-check must also show no non-host-owned tool, no web tool, and zero MCP servers. State that an empty set is accepted because the runtime has not yet materialized tools.
* Action owner: planning parent
* Exact resolving evidence: the P05-T01 Requirements line.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-005 -->
### PC-005 [Medium]: The workspace share has no in-share escape canaries

* Related IDs: P01-T03, D3, NFR-002
* Evidence: the Filesystem row of docs/research/mxc-wslc-protected-evaluation.md documents junction, hard-link, and TOCTOU limitations.
* Concern: P01-T03 tests only a canary outside the grant. It does not test whether guest-created symlinks or hard links inside the share expose host files.
* Impact: an executor that the model drives could read or write host paths outside the grant.
* Smallest useful change: P01-T03 Option A must also show that guest-created symlink and hard-link attempts to a host canary outside the grant fail to expose it. Otherwise D3 takes Option B.
* Action owner: planning parent
* Exact resolving evidence: the P01-T03 Requirements line.
* Decision route: direct planner correction. The current native design already grants a read-write host workspace, so this is not a new user decision.

<!-- rpi:critique id=PC-006 -->
### PC-006 [Medium]: Cleanup is not scoped to app-owned resources, and leftovers from a crashed run go undetected

* Related IDs: NFR-004, P02-T01, P06-T01
* Evidence: P06-T01 checks "no app-owned sessions" without defining ownership; the research says crash recovery is not established.
* Concern: the tests run against the developer's shared WSL service. With a long-lived executor, a crashed host process can leave a container or session behind.
* Impact: cleanup could touch unrelated containers, or stale workloads could go unnoticed.
* Smallest useful change: every MXC container and storage path uses a unique run-ID prefix, and cleanup and checks filter by that prefix only. At startup, the gate reports any existing app-prefixed WSLc resource and returns `Blocked` instead of reusing or deleting it.
* Action owner: planning parent
* Exact resolving evidence: the P02-T01 and P06-T01 Requirements lines.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-007 -->
### PC-007 [Medium]: ADR 0003 still assigns service connectivity and web paths to #5

* Related IDs: P06-T02, Scope and Non-Goals
* Evidence: ADR 0003 Consequences: "Issue #5 must prove Copilot service connectivity, web paths, and MCP isolation." The current #5 body moves service routing and provider exclusions to #70.
* Concern: the plan's non-goals conflict with the accepted ADR text, and P06-T02 does not update that consequence.
* Impact: the ADR and the issue would disagree after #5 closes.
* Smallest useful change: P06-T02 updates the ADR 0003 consequence to name #70 for service connectivity and provider-hosted web, and #5 for local executor, agent-proxy, and MCP enforcement.
* Action owner: planning parent
* Exact resolving evidence: the P06-T02 Goals.
* Decision route: direct planner correction. The user-owned issue body already sets the new scope.

<!-- rpi:critique id=PC-008 -->
### PC-008 [Medium]: The mountless fallback for D3 is unplanned

* Related IDs: D3, P01-T03, P02-T01, P05-T01
* Evidence: Risks row: "Fall back to the mountless capture, which changes local dispatch verification".
* Concern: no task describes how the gate and P03 adapt if P01-T03 chooses Option B.
* Impact: rework without a plan.
* Smallest useful change: state that choosing Option B makes `VerifyLocalDispatchAsync` read from a capture, and that the plan is revised before P02 starts.
* Action owner: planning parent
* Exact resolving evidence: the P01-T03 and P02-T01 Details.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-009 -->
### PC-009 [High]: `Rpc.Mcp.ListAsync` can start the MCP servers the gate is meant to detect

* Related IDs: FR-003, P05-T01
* Evidence: SDK 2.0.16 XML docs: `ListAsync` says "Cache misses may start and wait for MCP servers"; `ListConfiguredAsync` and `GetConfigStateAsync` read state "without starting" servers.
* Concern: the planned zero-server check could itself start servers.
* Impact: the gate could cause the side effect it is meant to rule out.
* Smallest useful change: gate on `ListConfiguredAsync` and `GetConfigStateAsync`. Call `ListAsync` only after both show zero, and only as a confirming observation.
* Action owner: planning parent
* Exact resolving evidence: the P05-T01 Goals and Requirements.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-010 -->
### PC-010 [Medium]: The preferred port-mapping transport conflicts with earlier research

* Related IDs: D2, P01-T02
* Evidence: the Network row of docs/research/mxc-wslc-protected-evaluation.md says to "Deny ingress and host loopback too; request no proxy or port mappings."
* Concern: D2 prefers Option A and cites no evidence that port mappings work under denied ingress.
* Impact: the default choice could weaken the agreed policy.
* Smallest useful change: cite the research row, and make the stdio relay (Option B) the default. Use port mapping only if it passes with ingress and host loopback denied and adds no other host listener.
* Action owner: planning parent
* Exact resolving evidence: P01-T02 Details and the D2 row.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-011 -->
### PC-011 [Medium]: P06-T02 targets the wrong stale documents

* Related IDs: P06-T02, FR-004
* Evidence: README.md already names MXC WSLc as the backend. docs/project-overview.md still describes the native WSL session architecture and the `Microsoft.WSL.Containers` API row.
* Concern: the planned doc update misses the actually stale text.
* Impact: the docs would still describe native WSL as current.
* Smallest useful change: retarget P06-T02 to docs/project-overview.md and the `src/IsolatedCopilotRun` guide text.
* Action owner: planning parent
* Exact resolving evidence: the P06-T02 Goals and References.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-012 -->
### PC-012 [Low]: The `Container.Inspect` claim overstates the mount dependency

* Related IDs: What You May Not Know
* Evidence: `Wsl.VerifyHostMountsAsync` already probes `/proc/self/mountinfo` in the guest.
* Smallest useful change: say that privilege and network-mode checks use Inspect, and mounts are already probed in-guest.
* Action owner: planning parent
* Exact resolving evidence: the corrected bullet.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-013 -->
### PC-013 [Low]: The `EvidenceStore` behavior is misdescribed

* Related IDs: P03-T02
* Evidence: `EvidenceStore` registers and detects secrets and rejects writes that contain one; it does not redact. Secrets must be at least 8 characters.
* Smallest useful change: correct the P03-T02 Details.
* Action owner: planning parent
* Exact resolving evidence: the corrected text.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-014 -->
### PC-014 [Low]: The SDK factory list and the #49 image list are incomplete

* Related IDs: D2, What You May Not Know
* Evidence: SDK XML also documents `RuntimeConnection.ForDefault`, and `WslcAllowlistTests` also uses `busybox:1.37`.
* Smallest useful change: correct both statements.
* Action owner: planning parent
* Exact resolving evidence: the corrected text.
* Decision route: direct planner correction
<!-- rpi:critique id=PC-015 -->
### PC-015 [High]: The transport and network policy are attached to the wrong MXC API types

* Related IDs: D2, P01-T02, P02-T01, FR-002
* Evidence: type reflection of Microsoft.Mxc.Sdk 1.3.0. `PortMappings` exists only on `Containment.Wslc`, the one-shot `ContainerRequest` path. `WslcProvisionRequest` has only `Filesystem`, `Network`, `Image`, and `ImageTarPath`. `WslcPortMapping` has no bind address. `ExecutionRequest.Network` is a `ProcessNetworkPolicy` that carries only `RuntimeConfig`.
* Concern: Option A cannot be configured on the lifecycle path, and it cannot express a loopback-only bind. The plan never says which API family hosts the agent, or where `TaskNetworkPolicy.Allowlisted` is applied.
* Impact: P01-T02 results may not carry over to P02, and the contract "no ingress path usable without the token" cannot be tested.
* Smallest useful change: host the one-shot agent with `MxcContainer.Spawn` (a `ContainerRequest` with `Network = TaskNetworkPolicy.Allowlisted(...)`) and the executor with `MxcLifecycle` (a `WslcProvisionRequest.Network` that denies everything). Make the stdio relay (D2 Option B) the default. If Option A is tried at all, it must also show that it cannot be reached from a non-loopback host address, and the listen address must be recorded.
* Action owner: planning parent
* Exact resolving evidence: P01-T02, P02-T01, and the D2 row name the API family and policy placement.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-016 -->
### PC-016 [High]: The P04 probes need tools the agent image does not contain

* Related IDs: FR-002, P04-T01
* Evidence: src/IsolatedCopilotRun/images/sdk-agent.Dockerfile installs only `ca-certificates` and `socat` on Debian. The #49 probes use busybox `wget`, `nc`, and `nslookup`.
* Concern: the probes would exit 127, and the negative checks would pass for the wrong reason.
* Impact: AC2 would not actually be proven.
* Smallest useful change: write the probes with bash `/dev/tcp` and `getent hosts`, as P03 does, without changing the agent image. Assert the specific failure separately from "command not found".
* Action owner: planning parent
* Exact resolving evidence: P04-T01 Details.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-017 -->
### PC-017 [High]: The mountless Evaluation has no way to receive the candidate

* Related IDs: FR-001, P02-T01, P02-T02
* Evidence: src/IsolatedCopilotRun/ProtectedSlugifyEvaluation.cs mounts the candidate read-only at /workspace.
* Concern: "no mounts" removes the only way the candidate file gets in.
* Impact: Evaluation cannot run.
* Smallest useful change: deliver the single candidate file to the one-shot Evaluation through stdin into an in-container path, keeping it mountless as the research prefers. Verify that the Evaluation sees exactly that file and no host share.
* Action owner: planning parent
* Exact resolving evidence: P02-T02 Details and Requirements.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-018 -->
### PC-018 [High]: `Microsoft.WSL.Containers` still flows in through `WslContainerFeasibility.Core`

* Related IDs: D1, FR-004, P02-T02
* Evidence: src/IsolatedCopilotRun/IsolatedCopilotRun.csproj has a `ProjectReference` to WslContainerFeasibility.Core, which brings in the `Microsoft.WSL.Containers` package. Shared types such as `EvaluationOutcome`, `WslFixtureRunner`, and `ContainerOperations` come from it.
* Concern: D1's "no native WSL" outcome is impossible while that reference stays.
* Impact: AC4 and D1 are unmet.
* Smallest useful change: remove the project reference, move the few shared non-container helpers into `IsolatedCopilotRun`, and check with `dotnet list src/IsolatedCopilotRun package --include-transitive`.
* Action owner: planning parent
* Exact resolving evidence: the P02-T02 Requirements line.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-019 -->
### PC-019 [Medium]: The `Wsl.*` replacements and the `wslc` CLI boundary are undefined

* Related IDs: P02-T01, P06-T01, FR-004
* Evidence: about 15 `Wsl.*` members are used in `IsolatedCopilotRun`. `RunImages` uses `wslc build` and `save`; `IsolationChecks` uses `wslc system session run`.
* Concern: there is no mapping for `OutputLimit`, `CountWorkloadProcesses`, `KillWorkloadAsync`, and the rest. It is also unclear whether using the `wslc` CLI counts as forbidden direct WSL.
* Impact: the implementer would have to make design decisions with no guidance, and could violate AC4.
* Smallest useful change: P02-T01 lists which constants and scripts are kept and which members `MxcRoles` replaces. State that `wslc build` and `save` are allowed only for preparing images, and that `wslc system session run` (role hosting or inspection) is removed.
* Action owner: planning parent
* Exact resolving evidence: P02-T01 Details.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-020 -->
### PC-020 [Medium]: No time budgets are set for MXC roles

* Related IDs: P02-T02, P06-T01
* Evidence: the gate has an 8-minute overall limit, 45-second session limits, and 20-second cleanup limits, all tuned for native WSL.
* Smallest useful change: P01 records the measured durations for provisioning, spawning, and teardown. P02 sets the time limits from those measurements.
* Action owner: planning parent
* Exact resolving evidence: P01 Requirements.
* Decision route: direct planner correction

<!-- rpi:critique id=PC-021 -->
### PC-021 [Medium]: P01 has no pass criteria and no place to record results before P02

* Related IDs: P01-T01, P01-T02, P01-T03, P02
* Evidence: P01-T01 sends its results to P06-T02, which runs last.
* Concern: the feasibility gate's outcome is not saved, and nothing can be checked, before P02 starts.
* Smallest useful change: record P01 outcomes and the D2 and D3 choices in the changes record and the plan's decision rows before P02 starts. P01 tasks run as opt-in tests gated by `COMPAREMODELS_WSL_TESTS`, with explicit pass and fail outcomes.
* Action owner: planning parent
* Exact resolving evidence: P01 Requirements.
* Decision route: direct planner correction

## Strengths and Residual Risk

* The gap analysis is grounded in code. The phase order (spike, migrate, then prove each AC) matches the dependencies, and the existing `ExecutorToolRunner` seam keeps the `HostToolHandlers` change small.
* MXC runtime behavior remains unobserved until P01 runs. That is inherent to the plan and is covered by the P01 gate.

## Questions or Blocking Evidence Gaps

* None that need the user. P01 supplies the platform evidence.

## Limitations

* Read-only assessment. No MXC or WSLc calls were run, and lenses checked SDK types by reflection only.

## Recommended Next Action

* Highest-impact finding: PC-015
* Action owner: planning parent
* Smallest next action: apply direct corrections for PC-001 through PC-021.
* User response required: no