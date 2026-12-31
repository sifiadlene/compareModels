---
title: Compare coding-agent configurations on Windows
description: Version-one specification synthesized from the approved design interview.
ms.date: 2026-11-11
---

## Problem Statement

A developer wants to compare the coding capabilities of the model strategies
available through their GitHub Copilot account. Comparing chat responses alone
does not establish whether an agent can complete a real coding Task, produce
correct changes, or use time and tokens efficiently.

Existing ad hoc comparisons can mix different starting code, permissions,
memory, tools, and environments. A fast answer can be incorrect, a reported
cost field can represent nonmonetary units, and a single successful attempt can
hide repeated failures. Automatic or composite model strategies also make
attribution to a single model misleading.

The developer needs a local Windows application that runs controlled
Comparisons, safely executes generated commands, and retains enough evidence
to understand the results without overstating Correctness or actual spend.

## Solution

Provide a single-user WinUI 3 desktop application using C#/.NET, the official
Microsoft Copilot SDK (formerly GitHub Copilot SDK), and Microsoft MXC with
WSLc containment for task execution
([ADR 0003](./adr/0003-mxc-wslc-and-copilot-sdk.md)).

Users define reproducible Tasks and reusable Configurations, select model
strategies including Auto and Fusion when supported, and launch repeated,
unattended Runs. Every Run receives fresh state and a disposable sandbox.
Protected acceptance checks evaluate its resulting code separately.

Present Correctness, timing, tokens, reported usage, and Estimated cost as
separate measurements. Show configuration differences, failures, unavailable
metrics, and routing uncertainty explicitly. Preserve local Run evidence and
provide user-initiated exports.

A Windows feasibility milestone must establish SDK compatibility, enforceable
isolation, credential separation, and process termination before full
application development. Failed guarantees require a design decision, not an
unsandboxed fallback.

## User Stories

1. As a developer, I want a local Windows desktop application, so that I can
   manage Comparisons without deploying a shared service.
2. As a developer, I want to sign in through the official Copilot flow, so that
   I do not have to paste access tokens into the application.
3. As a developer, I want to see missing prerequisites and compatibility
   problems before execution, so that failed setup is not confused with model
   performance.
4. As a developer, I want approval prompts before automatic prerequisite
   installation or elevated changes, so that I control changes to my machine.
5. As a developer, I want to select a local Git repository and starting commit,
   so that every competitor receives the same project state.
6. As a developer, I want uncommitted changes excluded from the Task snapshot,
   so that unfinished work does not accidentally affect a Comparison.
7. As a developer, I want to supply a coding prompt and acceptance checks, so
   that Task success is defined before any competitor attempts it.
8. As a developer, I want to supply a Linux container image or build recipe,
   so that Tasks have the dependencies their projects require.
9. As a developer, I want prepared environments pinned to recorded image
   digests, so that mutable image tags do not silently change the experiment.
10. As a developer, I want to declare setup commands and resource limits, so
    that competitors operate under the same execution conditions.
11. As a developer, I want baseline Evaluation checked before launch, so that
    unrunnable checks are distinguished from checks that correctly fail on
    unfinished code.
12. As a developer, I want to select any available Copilot model strategy,
    including Auto and Fusion when supported, so that I can compare the
    inference options my account actually offers.
13. As a developer, I want unavailable strategies rejected rather than
    substituted, so that the application measures the competitor I selected.
14. As a developer, I want requested and reported model identifiers retained,
    so that automatic or composite routing is not misrepresented as one fixed
    model.
15. As a developer, I want undisclosed routing or constituent usage marked
    unknown, so that missing attribution is not replaced with a guess.
16. As a developer, I want reusable Configurations combining a model strategy
    and capability settings, so that I can compare both model-only changes
    and complete agent setups.
17. As a developer, I want configuration differences displayed, so that I can
    recognize when a result cannot be attributed solely to the model.
18. As a developer, I want controls for supported tools, MCP servers, memory,
    skills, instructions, and other documented optional capabilities, so that
    I can test their effect on the same Task.
19. As a developer, I want supported reasoning settings exposed per strategy,
    so that I do not request settings the selected strategy cannot honor.
20. As a developer, I want unsupported, experimental, and unverified settings
    identified, so that I know which restrictions are established.
21. As a developer, I want unenforceable requested restrictions to block a
    Run, so that the application never silently weakens my Configuration.
22. As a developer, I want web-tool availability separate from task network
    permissions, so that disabling one tool is not mistaken for blocking all
    external information access.
23. As a developer, I want blocked, allowlisted, and unrestricted task network
    policies, so that external access is an explicit comparison condition.
24. As a developer, I want local MCP processes confined to the sandbox and
    remote MCP endpoints explicitly permitted, so that MCP does not silently
    bypass the execution boundary.
25. As a developer, I want warnings about remote MCP information access and
    external side effects, so that I understand the consequences of enabling
    a service.
26. As a developer, I want fresh conversation and contextual state for every
    Run, so that earlier attempts do not benefit later competitors.
27. As a developer, I want memory to start empty or from an explicit fixed
    seed, so that memory-enabled Runs have reproducible initial conditions.
28. As a developer, I want repository instructions, skills, and MCP definitions
    explicitly selected and captured, so that ambient host configuration does
    not influence results.
29. As a developer, I want task commands denied access to host credentials,
    so that generated code cannot read my Copilot or other host secrets.
30. As a developer, I want disposable isolated execution without a host
    fallback, so that a failed sandbox does not result in unrestricted command
    execution.
31. As a developer, I want repository-push and publishing capabilities absent
    by default, so that coding attempts do not publish their changes.
32. As a developer, I want unattended Runs with fixed permissions, so that
    selective coaching or approval does not distort the Comparison.
33. As a developer, I want denied actions and requests for human help retained,
    so that I can explain why a competitor could not continue.
34. As a developer, I want a warning before running a Configuration without an
    editing mechanism, so that I can intentionally include a no-tools baseline.
35. As a developer, I want text-only answers retained without automatic patch
    application, so that the app does not perform coding work on behalf of
    one competitor.
36. As a developer, I want three fresh sequential repetitions by default with
    rotated competitor order, so that results do not depend on one attempt
    or an always-first competitor.
37. As a developer, I want to configure repetitions and confirm the planned
    Run count, so that I understand the amount of potentially billable work.
38. As a developer, I want setup excluded from timed agent execution, so that
    dependency preparation is not reported as coding-agent latency.
39. As a developer, I want a configurable execution timeout with a ten-minute
    default, so that an unattended attempt cannot run indefinitely.
40. As a developer, I want live status and available execution events, so that
    I can see what a Run is doing.
41. As a developer, I want cancellation to terminate descendant task processes,
    so that stopping the agent also stops its ongoing local work.
42. As a developer, I want completion, error, timeout, cancellation, and
    interruption distinguished, so that unsuccessful attempts remain visible.
43. As a developer, I want protected checks evaluated in a separate clean
    environment without a live agent, so that the competitor cannot change
    the scoring criteria while being evaluated.
44. As a developer, I want withheld checks identified, so that results show
    which criteria the agent could inspect during execution.
45. As a developer, I want command-level checks and JUnit XML results
    supported, so that I can inspect both simple acceptance commands and
    individual test outcomes.
46. As a developer, I want failed checks distinguished from checks that could
    not execute, so that infrastructure problems are not reported as ordinary
    correctness failures.
47. As a developer, I want optional human review alongside check results, so
    that I can assess qualities the automated checks do not cover.
48. As a developer, I want Correctness presented without claims of proof or
    invented LLM accuracy percentages, so that the result reflects the actual
    evidence.
49. As a developer, I want agent elapsed time, API duration, setup time, and
    Evaluation time separated, so that timing comparisons have clear meanings.
50. As a developer, I want token counts and cache or reasoning subsets
    identified without double-counting, so that token comparisons are
    interpretable.
51. As a developer, I want missing or partial telemetry explicitly marked, so
    that absent measurements do not look like zero consumption.
52. As a developer, I want reported usage units separated from Estimated cost,
    so that a premium-request or credit value is not mislabeled as money.
53. As a developer, I want monetary estimates to retain their documented
    pricing source and timestamp, so that I can understand their basis.
54. As a developer, I want warnings that time limits and cancellation do not
    guarantee a hard dollar cap, so that I do not confuse execution controls
    with an invoice guarantee.
55. As a developer, I want individual Runs and summaries with explicit
    denominators and included outcomes, so that failures and unsuccessful
    attempts are not hidden by averages.
56. As a developer, I want separate quality and resource measurements rather
    than a universal winner score, so that a fast incorrect answer is not
    automatically ranked best.
57. As a developer, I want code diffs, check output, configuration snapshots,
    and execution evidence retained locally, so that I can explain and audit
    a result after container cleanup.
58. As a developer, I want JSON and CSV result exports and patch export, so
    that I can analyze or inspect results outside the application.
59. As a developer, I want credentials omitted and known secrets redacted
    from exports, with residual sensitivity warnings, so that exporting does
    not imply the evidence is safe to share.
60. As a developer, I want saved Comparisons deletable without automatic
    upload, so that I control local evidence retention.
61. As a developer, I want unfinished Runs marked interrupted after restart,
    so that a crash is not reported as success.
62. As a developer, I want reruns to require approval and start fresh, so that
    recovery does not silently incur charges or reuse an old conversation.
63. As a developer, I want cleanup restricted to app-owned resources, so that
    unrelated WSL workloads and files remain untouched.

## Implementation Decisions

### Application and execution boundary

* Build a Windows-only WinUI 3 application using C#/.NET and the Windows App
  SDK. WPF is not the selected UI framework.
* Use the official .NET Microsoft Copilot SDK 2.x (`Microsoft.Copilot.SDK`)
  in Empty mode and `Microsoft.Mxc.Sdk` with explicit WSLc containment. Do
  not require Docker Desktop.
* Run the Copilot runtime in a token-holding WSLc agent workload, not in the
  application process. The host dispatches Task tools to a separate token-free
  WSLc executor and local MCP calls to their own token-free workloads. Never
  fall back to direct WSL, native Windows, or an unsandboxed path.
* Separate desktop presentation from the public Comparison workflow. That
  workflow is the primary behavioral contract for orchestration, terminal
  outcomes, persisted evidence, and exports.
* Keep SDK communication, container execution, Evaluation, and local evidence
  persistence behind that workflow. Their exact internal decomposition is not
  prescribed by this spec.
* Require the Windows feasibility milestone before full application
  development. SDK/runtime placement and authenticated inference without
  exposing credentials to task processes must be proven, not assumed.

### Domain and persistence contracts

* A Task combines a fixed starting commit, prompt, prepared environment,
  resource limits, and acceptance checks. Exclude uncommitted project changes.
* A Model strategy identifies a fixed model, Auto, or Fusion when actually
  supported. A Configuration adds capabilities, permissions, and initial
  contextual inputs.
* Strategy discovery reads the signed-in account's runtime catalog through the
  pinned SDK without sending a prompt or model request; it opens one session
  without a model only to read the session catalog's endpoint data. A fixed
  model is selectable only when the account policy does not disable it, it
  states tool-call support and is not a utility model, and the session
  catalog states that it is served on `/responses`, the only inference route
  the host guard verifies; preflight admission rechecks the same route before
  every Run. Auto and Fusion are reported with the account's status but are
  refused for protected Runs, because the guard admits only exact fixed-model
  requests. Nothing is substituted for a refused strategy.
* A Run is one independent attempt by one Configuration on one Task. A
  Comparison fixes the participating Tasks, Configurations, and conditions.
* Persist local history in SQLite with separate Run artifact files.
  Comparison Core migrates version 1 history to version 2 on open and refuses
  a database written by a newer version.
* Retain effective Configuration and Task inputs, runtime/environment
  identifiers, requested and reported model identifiers, terminal outcomes,
  Evaluation outcomes, code changes, telemetry completeness, and available
  execution events.
* Keep execution outcomes separate from Correctness. Agent-finished, error,
  timeout, cancelled, and interrupted must remain distinguishable from
  acceptance-check outcomes and Evaluation infrastructure failures.
* Resolve container images to immutable digests and record the prepared
  environment identity. Do not
  claim that a pinned snapshot makes nondeterministic inference or external
  services reproducible.

### Capabilities and external access

* Discover available model strategies and validate selections against the
  installed runtime and account. Do not substitute unavailable strategies.
* Capture observed underlying-model usage where available. Unknown routing,
  composite constituents, or usage remain unknown.
* Expose documented, verified optional controls supported by the pinned
  .NET SDK/runtime. Include tools, MCP, memory and retrieval, skills and
  instructions, agent delegation, supported reasoning settings, tool search,
  context management, and optional telemetry-related features where supported.
* Mark unsupported, experimental, and unverified settings explicitly.
  Unsupported requested restrictions fail preflight rather than being ignored.
* Distinguish tool availability, permission decisions, and network policy.
  Disabling reasoning summaries does not disable reasoning; hiding a web tool
  does not prevent shell or MCP network access.
  The protected MXC backend exposes each host-owned tool (`bash`, `view`,
  `create`, `edit`, `glob`, `grep`) as a verified visibility setting, tool
  permission denial as a separate verified setting (a denied tool stays
  visible; denial wins), and reasoning effort as experimental, offered only
  from the model's catalog list. Reasoning summaries are marked unsupported,
  and memory follows the advanced SDK matrix below. Preflight and every Run
  verify the initialized tool set and the requested reasoning effort;
  otherwise the Configuration is refused, never substituted.
* Provide blocked, allowlisted, and unrestricted task network policies.
  Necessary inference-service connectivity is distinct from task internet
  access. Unsupported combinations fail preflight. On MXC 1.3.0 only blocked
  is verified for the Task workload; allowlisted, unrestricted and web tools
  are shown as unsupported and refused, never run as blocked (ADR 0003,
  issue #11).
* Start local MCP processes inside the sandbox. Require explicit permission
  for remote MCP endpoints and warn about their external information access
  and side effects. Local MCP servers are off by default. Each runs in its own
  token-free, network-denied workload with read-only Task files. Only its
  allowlisted tools are registered as host functions; the runtime's native MCP
  configuration stays empty. Remote MCP servers are unsupported.
* Use explicit contextual inputs rather than ambient host configuration.
  Each Run uses a fresh agent workload and a new session. Memory cannot be
  enabled: every protected session requests it off, and runtime memory
  suppression is unverified, so the app records only what it observes rather
  than claiming memory cannot carry over. Every protected session explicitly
  requests that the runtime turn off host config discovery, custom instruction
  files, skills, repository and host hooks, memory, the cross-session store,
  embedding retrieval, tool search and session telemetry. The runtime does not
  report these settings back, so they are requested, not guaranteed; the
  effective Configuration records this. Only agent delegation off and tool
  search off are verified restrictions, and only in the sense the exact
  initialized tool-set check proves: no delegation, sub-agent, deferred or
  search tool is exposed. This does not verify custom-agent discovery or the
  suppression of instruction files. A Configuration may also request
  advanced SDK controls explicitly. Before preparation, the workflow refuses
  any request not marked Verified in the adapter's capability matrix. The
  adapter checks it again at revalidation.
  The capability matrix for SDK 2.0.16, runtime 1.0.129 and the fixed-model
  protected strategy is below (issue #12). A test checks its control names
  and support statuses against `ComparisonPreflight.DescribeControls`:

<!-- advanced-sdk-matrix -->
| Control | Support | Basis |
| --- | --- | --- |
| Memory off | Unverified | Requested off; no memory tool; fresh workload per Run; no readback or independent check of suppression |
| Memory on | Unsupported | No supported empty or fixed-seed start in the Task workload; the memory store callback is experimental |
| Skills off | Unverified | Requested off with no skill directories; no skill tool; no readback or independent check of suppression |
| Skills on | Unsupported | No verified explicit skill selection in the Task workload |
| Agent delegation off | Verified | The exact initialized tool-set check, in preflight and every Run, shows no delegation or sub-agent tool is exposed; custom agents and agent discovery are not claimed disabled |
| Agent delegation on | Unsupported | Sub-agents would act outside the host-owned tool verification |
| Retrieval off | Unverified | Embedding retrieval skipped and cross-session store off as requested; fresh workload; no readback or independent check |
| Retrieval on | Unsupported | Could carry content from earlier attempts |
| Tool search off | Verified | Requested off; the exact tool-set check refuses deferred or search tools |
| Tool search on | Unsupported | Deferred tools defeat the exact tool-set verification |
| Context management off | Unverified | Runtime default; compaction is not reported |
| Context management on | Unverified | Runtime default; compaction is not reported |
| Citations off | Unverified | Not set or reported |
| Citations on | Experimental | `EnableCitations` is experimental in the SDK; never enabled |
| Telemetry off | Unverified | Always requested off, but not reported back |
| Telemetry on | Unsupported | Not offered |
| File tracking off | Unverified | Runtime default, not reported; changes come from the workspace patch |
| File tracking on | Unverified | Runtime default, not reported |
| Selected instructions | Unverified | Custom instruction files are requested off, suppression unverified; no check confirms a session applied selected text |

### Credentials and safety

* The product target is official Copilot sign-in and OS-backed storage where
  available, not an application token-entry flow. The current bounded desktop
  app reads `COPILOT_GITHUB_TOKEN` from its launch environment and removes it
  from that environment before starting workload subprocesses.
* Keep credentials separate from exported Configurations and inaccessible
  through the task filesystem and command environment. MCP credentials are
  explicit separate grants.
* Require a disposable sandbox without an unsandboxed fallback. A working
  directory or Git worktree alone does not establish a security boundary.
* Fix permissions before launch. Deny and record out-of-policy actions without
  prompting for selective mid-Run approval or coaching. The protected backend
  approves only host function requests for visible, undenied Task tools or
  admitted local MCP tools; every other request, including one needing human
  approval or arriving after the Run ended, is rejected and recorded in
  `permissions.jsonl` and as a `PermissionDenied` Run event. The executor
  independently refuses hidden or denied tools, even without an SDK permission callback.
* Grant no repository-push or publishing capability by default. Require
  approval before publishing, automatic prerequisite installation, or elevated
  system changes.
* Require explicit Windows verification of host-file restrictions, task-network
  restrictions, credential separation, and process termination across tools,
  commands, and MCP.

### Scheduling and Evaluation

* Default to three fresh sequential repetitions per Task and Configuration.
  Rotate Configuration order across repetitions and allow the repetition
  count to be set before launch. Comparison Core requires the confirmed
  planned Run count to match the saved Comparison before it starts. The
  desktop app prepares the edited Task and any selected saved Tasks, shows
  Tasks × Configurations × repetitions for approval (at most 1,000 Runs),
  and revalidates every Task before the first Run. A Run that never starts
  after a cancellation, unverified cleanup, or unexpected failure is still
  recorded.
* Complete dependency setup before timed execution and verify that baseline
  Evaluation can run. Expected failing checks on the starting commit are
  allowed; an unrunnable evaluator is a different outcome.
* Default to a configurable ten-minute agent execution limit. End on agent
  completion, user cancellation, execution error, or timeout.
* Cancellation and timeout handling must terminate descendant task processes.
  An SDK abort request alone is insufficient evidence of termination.
* Evaluate resulting code separately in a clean environment without a live
  agent. Restore protected checks from trusted definitions rather than trusting
  agent-modified scoring files.
* Treat each acceptance command as one check unless it provides supported
  structured results. Support JUnit XML for individual test outcomes. Record
  command outcomes alongside check results and distinguish checks that could
  not run. The protected MXC backend supports one frozen command per Task:
  `python-line` gives a command-level result, and `python-lines` gives one
  host-scored JUnit result per expected output line. Candidate-provided
  JUnit files are not authoritative.
* Give Evaluation its own time limit and timing measurement. Identify withheld
  checks separately and allow optional human review. Comparison Core stores a
  human review note on a terminal Run separately from automated Correctness.
* For a Configuration with no editing mechanism, warn before execution, retain
  the response, and evaluate the unchanged project. Do not apply a generated
  patch on the competitor's behalf. The protected backend keeps the final
  agent response as the Run transcript (text containing a registered secret withheld,
  long text truncated after 65,536 characters).
* Never retry automatically. On restart, mark unfinished Runs interrupted,
  preserve available evidence, and clean up only app-owned containers.
  Explicit reruns always start fresh.

### Metrics, presentation, and export

* Measure agent elapsed time from prompt submission to its terminal outcome.
  Record setup and Evaluation separately; summed API duration is not elapsed
  wall-clock time. For the pinned Copilot SDK, Run API duration sums the
  reported API call durations only when each captured call gives a valid
  measurement. First-token latency is shown only for a single captured call
  that reports it. These measures describe recorded calls, not complete Run
  coverage, and neither is inferred from elapsed time.
  Comparison Core measures Evaluation elapsed time around the protected
  Evaluation, including one that ends in an infrastructure failure; a Run
  that never reached Evaluation keeps it unavailable. Setup runs once in
  preflight and its duration is not yet recorded, so summaries show it as
  unavailable.
* Keep Correctness, timing, tokens, usage units, and Estimated cost separate.
  Do not compute a composite winner score.
* Preserve token categories without adding cache or reasoning subsets twice.
  Missing optional telemetry remains unavailable, never zero.
  Comparison Core preserves executor-supplied Run timings and attributed token
  counts in history. Attributed counts are not added to Run totals, and an
  unreported Model is not inferred from the Configuration.
* Persist ephemeral usage events as received and retain attributable
  delegated-agent usage where available. Failed or cancelled Runs may have
  partial telemetry that must remain visible.
  The SDK 2 gate records usage, Auto resolution, and usage checkpoints as
  they arrive at its callback, preserving the SDK event and its reported
  fields rather than the original wire payload. The gate's probe uses
  `usage.jsonl`; Comparison Runs use `comparison-usage-events.jsonl`, also record
  model observations from turn-end events, and ignore replayed event IDs.
  Recovery reads this journal without launching a Run; if it encounters a damaged
  record it keeps the preceding evidence and adds a warning to any existing
  diagnostic. The paired `session.json` identifies the observed SDK
  and runtime versions (currently 2.0.16 and 1.0.129). The Comparison adapter
  labels these counts partial because the session does not prove complete
  routing or delegated usage; no requested Model fills a missing identity.
* Interpret cost-shaped runtime fields using their documented units. Show
  monetary estimates only when a documented conversion is available, with
  pricing source, timestamp, and completeness. Comparison Core retains a
  runtime quantity only with its supplied unit name, independently of token
  counts and without converting it to currency. The
  [SDK usage documentation](https://docs.github.com/en/copilot/how-tos/copilot-sdk/features/usage-and-billing)
  identifies `totalNanoAiu` as nano-AI units but asks consumers to verify the
  actual conversion before showing currency. The published price per AI
  credit does not establish that conversion for this runtime. Estimated cost
  remains unavailable, including for a reported zero.
* Do not infer precise per-Run spend from account-wide quota changes or promise
  actual invoiced amounts and hard dollar caps.
* Show individual Runs and summaries, stating denominators and included
  terminal outcomes. Three default repetitions do not establish statistical
  significance.
* Provide Task setup, Configuration editing, launch confirmation, live events,
  cancellation, local history, check output, and code diffs.
* Support explicit JSON and CSV result exports and patch export. Omit
  credentials, redact known secrets, and warn that retained code and execution
  output can still contain sensitive information.
  Export one selected Comparison as a new local ZIP with versioned results,
  nullable measurements, and per-Run files named by Run ID. Flag redacted
  patches as changed. Cancelled or failed writes do not publish an archive.
* Quarantine unreadable history rows; reopen valid Comparisons and account
  for missing slots of started Comparisons without dispatching work. Deleting
  local history removes only the selected Comparison and its owned Run
  evidence. Persist unfinished artifact deletion for retry on restart.

## Testing Decisions

### Primary seam

The user approved the public Comparison workflow as the primary testing seam:
submit Tasks and Configurations, then observe persisted Run outcomes and
exported evidence. Prefer tests at this boundary over tests of internal
orchestration classes or private helper methods.

A good test expresses observable behavior that matters to a developer. It
should fail when a required guarantee is broken, not when internal modules
are reorganized. Use controlled SDK and execution responses for repeatable
workflow cases; do not make deterministic tests depend on stochastic model
answers or live billing.

Reuse the controlled adapters in
[`ComparisonWorkflowTests`](../src/ComparisonCore.Tests/ComparisonWorkflowTests.cs).
Do not add extra public seams solely to test internal implementation details.

### Workflow behavior

Cover these behaviors through the primary seam:

* Reject unsupported strategies, unenforceable restrictions, and unrunnable
  Evaluation before starting billable agent work.
* Preserve effective inputs and expose Configuration differences without
  including uncommitted project changes.
* Produce the requested repetition count sequentially with rotated competitor
  order and fresh state, without automatic retries.
* Keep permission denials, human-help requests, unavailable routing, and
  unsupported telemetry observable.
* Distinguish completion, timeout, error, cancellation, and interruption from
  Correctness and Evaluation failure.
* Evaluate protected checks against resulting code, not agent-rewritten
  scoring definitions.
* Distinguish command-level checks, JUnit XML check results, and evaluation
  commands that could not execute.
* Leave the project unchanged for text-only no-editing baselines while
  retaining their response.
* Preserve missing measurements as unavailable and partial telemetry as
  partial. Validate units, subset-aware token totals, and estimate provenance.
* Report timing boundaries and summary denominators correctly, including
  unsuccessful attempts rather than selecting only successful Runs.
* Persist evidence across cleanup and application restart; require explicit
  fresh reruns for interrupted work.
* Export the supported result shapes and code patches without credentials,
  and delete selected local history without affecting unrelated resources.

Use focused assertions for the behavior each scenario introduces. Avoid
tests that only restate configuration constants, trivial accessors, or
framework behavior.

### Windows feasibility and integration

Use real Windows integration tests for guarantees a simulated workflow cannot
prove:

* WinUI 3/.NET, compatible Copilot SDK/runtime, sign-in, and model-strategy
  discovery or validated selection
* MXC WSLc workload creation, prepared-image execution, project transfer,
  result collection, and app-owned cleanup
* Isolation from host credentials, host files, and unrelated WSL workloads
* Effective blocked and allowlisted task network policies across commands,
  built-in tools, and local or remote MCP
* Actual descendant-process termination after cancellation and timeout
* Separate clean Evaluation with protected acceptance checks
* Real telemetry availability and attribution, including unavailable fields
  and strategy-dependent behavior

Pin and record compatible SDK/runtime versions for these tests. A successful
SDK call or container creation is not a proxy for the required isolation
guarantees. Never claim these tests passed based solely on a Linux build.

Live integration tests must use bounded, explicitly authorized potentially
billable work. They must not assert exact stochastic responses or a fixed
invoice amount.

### Desktop smoke coverage

Add a small WinUI smoke test for the user journey: configure a Task and
Configurations, confirm launch, observe progress, cancel a Run, and inspect
retained results. Keep orchestration correctness tests at the workflow seam,
not duplicated through every UI control.

## Out of Scope

* A WPF frontend or browser-based desktop shell
* Docker Desktop as a prerequisite
* Windows containers, Windows Sandbox, native Windows task execution, and
  MXC backends other than WSLc
* Automatic environment support for arbitrary languages or repositories
* Unsandboxed task execution or inherited host configuration
* Interactive coaching, mid-Run approval, and automatic patch application from
  text-only responses
* Automatic retries, automatic billable recovery, and conversation resumption
  presented as a fresh Run
* Bring-your-own-provider credentials and an application token-entry flow
* Arbitrary internal SDK feature flags or unverified capability guarantees
* Cloud storage, team accounts, automatic uploads, and collaborative execution
* An interactive coding chat, global leaderboard, and composite winner score
* LLM-invented accuracy percentages or guarantees of defect-free code
* Exact invoiced spend, quota-delta-based per-Run charges, and unverified hard
  dollar caps

## Further Notes

The approved source requirements are recorded in the
[requirements](./requirements.md), with canonical terms in the
[glossary](../GLOSSARY.md). The testing seam was confirmed during specification
preparation.

[Microsoft's MXC documentation](https://learn.microsoft.com/en-us/windows/apps/develop/mxc/platform-support)
documents WSLc containment, and the
[WSLc backend guide](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/wslc/wsl-container-getting-started.md)
requires WSL 3.0.5 or later. API availability alone does not verify this
specification's isolation requirements.

The [Microsoft Copilot SDK](https://github.com/microsoft/copilot-sdk) has model-, binding-,
account-, policy-, and runtime-dependent capabilities. Revalidate exact .NET
bindings, Auto/Fusion selection, restriction semantics, and telemetry against
pinned versions during the Windows feasibility milestone. Experimental
features require explicit compatibility checks.

The native WSL feasibility interface runs synthetic fixtures; the separate
desktop Comparison app runs bounded coding Tasks. The recorded Windows
checks apply to their tested configurations. A required boundary that cannot
be verified still blocks the affected path pending an explicit design revision.

The project uses GitHub Issues in
[`sifiadlene/compareModels`](https://github.com/sifiadlene/compareModels), as
configured in the [tracker conventions](./agents/issue-tracker.md) and
[triage label mapping](./agents/triage-labels.md). Following user approval,
this specification was published as
[issue #1](https://github.com/sifiadlene/compareModels/issues/1) with the
`ready-for-agent` label and no additional triage.

### Microsoft Copilot SDK 2.x capability map

The no-inference `sdk-gate` checks initialized SDK 2 tool metadata on the
pinned runtime with no GitHub credentials. It separately calls the same typed
SDK functions locally to verify a write/read round trip and an outside-path
rejection in a token-free executor with no network. This does not prove
runtime-originated tool calls, live usage delivery, or protected Evaluation.
The synthetic gate also verifies workload privileges, runtime process
visibility, both executor network modes, loopback connection authentication,
and cleanup of timed-out workloads and owned containers.
The separate `sdk-run --model <id>` route requires one interactive approval
for the bundled `slugify` Task. It evaluates the candidate only after the
Run roles have been released. The approved SDK 2 `slugify` Run passed
protected Evaluation; the superseded SDK 1 `run` command and mailbox were
removed in [#47](https://github.com/sifiadlene/compareModels/issues/47).
That observation does not establish support for other configurations.

Pin: NuGet `Microsoft.Copilot.SDK` 2.0.16 (namespace `Microsoft.Copilot`),
runtime 1.0.129, SDK protocol 4
([release](https://github.com/microsoft/copilot-sdk/releases/tag/v2.0.16)).
SDK and runtime must be upgraded together; protocol 3 runtimes are
incompatible. The SDK hosts the runtime in-process by default, which is
neither a sandbox nor crash isolation; this project attaches to a runtime in
the MXC WSLc agent workload with `RuntimeConnection.ForTcp(host, port)`.

| Need | SDK 2.x mechanism | Status |
| --- | --- | --- |
| No ambient host capabilities | `CopilotClientMode.Empty` with explicit `Tools.AvailableTools` | Documented; mode alone is not proof that web, MCP, or sub-agent tools are absent |
| Commands and files in the executor | Host-owned tools via `CopilotTool.DefineTool` with `OverridesBuiltInTool` | Registered and locally exercised by `sdk-gate`; runtime-originated executor dispatch observed in the approved `slugify` Run |
| Fixed permissions | `Permissions.OnRequest`; kinds include shell, read, write, URL, MCP, custom tool, memory | Documented |
| MCP | `Mcp.Servers` (`McpStdioServerConfig`, `McpHttpServerConfig`), per-server `Tools`, `Mcp.DisabledServers` | Native SDK MCP stays empty. The app bridges allowed local tools as host functions from dedicated WSLc workloads; remote MCP is unsupported. |
| Network | Experimental `Network` proxy callbacks; `allowedUrls` and `sandbox` settings; `Permissions.Sandbox` for MCP | SDK options are not an egress firewall. Task networking is blocked; the host inference guard inspects supported requests and rejects provider-hosted tools. Provider behavior outside those checks is unverified. |
| Models | `ListModelsAsync` with policy and billing multiplier; `Inference.ReasoningEffort`; Auto tiers | Documented; a requested reasoning effort must be in the model's `SupportedReasoningEfforts` and reported by `Model.GetCurrentAsync`, otherwise preflight refuses it |
| Usage | `AssistantUsageEvent`, `SessionAutoModeResolvedEvent`, `SessionUsageCheckpointEvent` | Documented; fields may be absent |
| Context controls | `Skills`, `Instructions`, `Agents`, `State.Memory`, `Tools.Search`, `Hooks` | No delegation or deferred/search tools are admitted by the exact initialized tool-set check. The runtime does not report suppression of ambient context and the app does not verify that agent discovery is disabled. See the advanced SDK matrix. |
| Lifecycle | `AbortAsync` stops the turn, not processes; `ResumeSessionAsync`, `DeleteSessionAsync` | Documented |

Network enforcement belongs to the MXC WSLc workload boundary.

### Copilot SDK to headless CLI feasibility

Historical: this evidence predates the move to SDK 2.x and protocol 4.

On Linux x64, the .NET `GitHub.Copilot.SDK` 1.0.34 connected through
`RuntimeConnection.ForUri` to an external CLI 1.0.112 server started with
`--headless --port` and `--no-auto-update`. `GetStatusAsync` returned version
`1.0.112` and protocol `3`. The
[release archive](https://github.com/github/copilot-cli/releases/tag/v1.0.112)
was checked against `SHA256SUMS.txt`; the `copilot-linux-x64.tar.gz` SHA-256 was
`dfe7e59acf04f0b7f59b024ea9db101a9246503e9bf7152eb668fbb2a469b151`.
The correct connection token worked, while wrong and missing tokens both
returned `AUTHENTICATION_FAILED`; the live tests check each case against a
fresh server after a successful status check. The connection token is distinct
from GitHub authentication. The SDK was not given a GitHub token or
`UseLoggedInUser`; GitHub authentication belongs to the external server.

The server ran with an empty temporary home and no Copilot authentication.
`ListModelsAsync` returned `Not authenticated. Please authenticate first.`;
model discovery and the per-model ID, policy state and billing multiplier are
**unverified**, not a pass. The spike prints these fields if an authenticated
server can return them. No prompt or billable inference was sent.

With model `gpt-4.1`, the session was created with the requested allowlist,
a non-executing stdio `sandbox` MCP server, built-in MCP servers
`github-mcp-server` and `githubiq` disabled, no included built-in sub-agents,
and skills, session store, host git operations and custom instructions
requested off (the runtime did not report whether they were suppressed).
Before initialization `session.tools.getCurrentMetadata` returned an empty
list. Calling `session.tools.initializeAndValidate` and then
`getCurrentMetadata` **without inference** returned exactly `view`, `create`,
`edit`, `grep`, `glob`, and `sandbox-run_command` (the MCP tool). The requested
`apply_patch` did not appear; configuration acceptance is not evidence that
every requested tool is available. The separate `tools.list` catalog for
`gpt-4.1` returned the Linux built-ins `bash`, `read_bash`, `stop_bash`,
`list_bash`, `glob`, `grep`, `create`, `edit`, `skill`, `view`, `web_fetch`,
`task`, `read_agent`, `list_agents`, and `write_agent`. This catalog is not the
filtered session list; both results can depend on model and runtime settings.
These observations do not establish sandbox isolation or policy enforcement.

The SDK 1.0.34 package README documents that when `OnPermissionRequest` is
omitted, permission requests are emitted as events and left pending for manual
resolution: no automatic approval or denial is supplied by the SDK handler.
No actual permission request was exercised in this no-inference spike; runtime
policy and unattended behavior therefore remain unverified. A production host
must explicitly implement and validate its permission policy.

To reproduce the unauthenticated Linux x64 run from the repository root
(`dotnet` 10 and `curl` are required):

```bash
work=$(mktemp -d)
cd "$work"
base=https://github.com/github/copilot-cli/releases/download/v1.0.112
curl -fsSLO "$base/SHA256SUMS.txt"
curl -fsSLO "$base/copilot-linux-x64.tar.gz"
grep ' copilot-linux-x64.tar.gz$' SHA256SUMS.txt | sha256sum -c - || exit 1
tar -xzf copilot-linux-x64.tar.gz
# Run from the repository root, substituting its absolute path below.
COPILOT_CLI_PATH="$work/copilot" dotnet test /absolute/repository/path/src/CopilotHeadlessFeasibility.Tests
mkdir "$work/home"
export COPILOT_CONNECTION_TOKEN="$(openssl rand -hex 32)"
env -i HOME="$work/home" PATH="$PATH" bash -c \
  'IFS= read -r COPILOT_CONNECTION_TOKEN; export COPILOT_CONNECTION_TOKEN
   exec "$1" --headless --port 47839 --no-auto-update --log-level none' \
  _ "$work/copilot" <<< "$COPILOT_CONNECTION_TOKEN" >/dev/null 2>&1 &
server=$!
dotnet run --project /absolute/repository/path/src/CopilotHeadlessFeasibility -- http://127.0.0.1:47839
kill "$server"
unset COPILOT_CONNECTION_TOKEN
rm -rf "$work"
```

Wait for the server to listen before running the console if startup is slow;
choose an unused port. Use a protected, random connection token and literal
loopback only: the connection is not TLS. Do not put credentials in the URL,
command-line arguments, logs, or source control. For authenticated discovery,
provide authentication only to the server through its normal sign-in
mechanism, not to the SDK; the isolated example intentionally has none.

### WSL container isolation feasibility

Status on 2026-11-12: the controlled fixture and Windows integration checks for
[issue #2](https://github.com/sifiadlene/compareModels/issues/2) passed on the
environment below. The native WSL Container API runs Linux containers in
WSL-backed sessions. Microsoft's
[WSLC architecture description](https://devblogs.microsoft.com/commandline/wslc-architecture-deep-dive/)
describes a session VM, per-session storage, and a session process running on
behalf of the calling user. This differs from simply running a process in a
normal WSL distribution.

The general [WSL security model](https://wsl.dev/technical-documentation/security/)
warns against assuming WSL and containers provide a host security boundary for
untrusted code. That warning does not by itself establish the outcome of the
specific native WSL Container configuration and tests required by this issue.
Neither the architecture description nor API availability alone establishes
that host-file, credential, and network restrictions are enforced. The
selected task-boundary threat model tests access to ungranted resources; it
does not claim resistance to deliberate container escapes.

The [feasibility slice](../src/WslContainerFeasibility/README.md) uses
`Microsoft.WSL.Containers` `3.0.5` and Alpine `3.22`, pinned to manifest digest
`sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f`.
It ran on Windows build `10.0.26300.9974`, WSL `3.0.5.0`, WSL container runtime
`3.0.5`, WSL kernel `6.18.58.1-1`, and .NET runtime `10.0.13`.

Each fixture uses a fresh app-owned session. The task container requests no
privileged mode, GPU, mounts, or network. Runtime inspection checks the image
reference, image ID, network mode, and empty mount list before execution. The
tested runtime did not expose a privileged-mode field in its inspection
output, so that setting is requested through the API rather than independently
confirmed by inspection.

The runner checks synthetic host-file and credential-file canaries and a
synthetic environment variable. A separate control container reads the same
files through a read-only synthetic mount. The control also reaches a local
HTTP endpoint through bridged networking, while the task container must fail
to reach the same IPv4 endpoint. Failed or unverified checks block the fixture.
The fixed fixture computes `19 + 23`, and the interface displays its outcome
and the local JSON evidence path.

Eleven real Windows integration cases passed. They cover successful execution and
evidence, injected credential, mount, network-configuration and endpoint
failures, an unavailable canary tool, cancellation before and after process
startup, and timeout. Cancellation and timeout also use the runner's
process-stop path with a child writing to a
dedicated synthetic mounted directory. The process reported exit, the
container was `Exited`, and the heartbeat did not change during a two-second
observation. A separate test-created control container, started before the
runner's session, remained running and accepted a process after cleanup.

Windows UI Automation exercised prerequisite checking, a successful fixture,
the Cancel button, and closing during an active run. The latter two saved
cancelled outcomes after cleanup. Afterward, `wslc info` showed the
pre-existing CLI session and `wslc list --all` showed no containers.

These observations apply to the pinned image and tested configuration; they do
not prove isolation from every host file or endpoint, protection of real
credentials, or resistance to deliberate escapes. The control container was
created by the tests, not by another user. Project transfer, Copilot SDK
authentication, MCP, crash or restart recovery, and arbitrary coding Tasks
remain untested. No coding Task is enabled by this feasibility slice.

Run only controlled feasibility tests while isolation for arbitrary coding
Tasks remains unverified; do not treat passing canary tests as proof against
every possible escape. If a required guarantee fails or cannot be demonstrated,
stop and record the specific blocker rather than using an unsandboxed fallback.

### Protected Evaluation desktop feasibility

The [native WSL fixed-sample proof](../src/WslContainerFeasibility/README.md#protected-evaluation-spike-30)
now has a WinUI flow for [issue #4](https://github.com/sifiadlene/compareModels/issues/4).
On Windows `10.0.26300.9974` with WSL `3.0.5.0`, container service/package
`3.0.5`, and .NET runtime `10.0.15`, all 12 protected-Evaluation integration
cases passed. The desktop flow passed the correct sample and failed the
incorrect and tampered samples, displayed the check output and separate
Evaluation timing, and retained evidence and project archives. Cancelling or
closing during an active Evaluation saved a cancelled outcome after cleanup;
the original fixture and an unrelated test control container remained usable.

This is a fixed synthetic proof, not an arbitrary-project or live-agent
evaluator. The protected runner now requires WSL container service `3.0.5`
and CLI `3.0.5.0`, whose normal creation path cannot request privileged mode.
It uses first-party stopped-workspace `wslc cp` instead of debug commands and
retains only bounded, validated archives without extracting them. A failed or
unverifiable boundary blocks execution without an unsandboxed fallback. See the
[upgrade gate and CLI support risk](wsl-container-api-compatibility.md#protected-evaluator-and-upgrade-gate).

The separate MXC `slugify` and desktop Comparison evaluators stage candidates
in fresh roles and use host-held cases or expectations. Their evidence is
separate from this native WSL proof. These results do not prove resistance to
deliberate container escapes or establish readiness for arbitrary user projects.

### Isolated Copilot Run proof

Status on 2026-12-20: `src/IsolatedCopilotRun` uses Microsoft Copilot SDK
2.0.16 with runtime 1.0.129 and protocol 4. One explicitly approved
`slugify` Run with `gpt-6.1-terra` completed with observed runtime-originated
executor dispatch. All five protected checks passed in a fresh network-less
Evaluation container after the Run roles were released. Cleanup completed;
the executor had no network or token and shared only `/workspace`. The SDK 1
mailbox project and relay were retired after this proof. The local report is
retained under `%LOCALAPPDATA%\compareModels\IsolatedRuns` and is not
committed; reported usage totals remain unknown.

The host registers only the six SDK 2 host-owned tools and verifies the
selected model's initialized tool set. Do not treat this bounded proof as
evidence of resistance to deliberate container escapes or the safety of
arbitrary Tasks.

### Run control and recovery

Status for issue #13: the execution limit is set per Task from 1 to 60
minutes (default 10) and bounds the agent workload's lifetime. Each Run gets
its own cancellation: cancelling it closes host-tool admission, cancels the
tool call in flight, aborts the agent turn, and saves a cancelled outcome; the
next scheduled Run starts only after a verified release. A Run that reaches
its deadline also stops its host tools. Typed Run events (stage, host tool
name and result, allowlisted agent session event types) are appended to
`events.jsonl` as they arrive, capped per Run, and survive an interrupted Run.
An explicit rerun prepares a new Comparison from saved Tasks and
Configurations and requires the same approval.

Measured with MXC 1.3.0 and WSL 3.0.5: stopping a Run during a `bash` call
whose descendants include a `setsid` process returned the tool call in about
60 seconds, because MXC destroys the executor sandbox while ending the
in-flight exec. Stop, deprovision, and exec then report `NotProvisioned`, and
`wslc list` in every `mxc-wslc-daemon-*` session no longer shows the
container; release now accepts that state as verified only with this
independent absence check, and an unrelated control container kept working.
A Run cancelled before its candidate is captured therefore keeps no code diff
(one cancelled during Evaluation keeps the diff captured before it), and neither
does a Run whose
execution limit stops a tool call in flight; its diagnostic says so, and it
gets no Evaluation. The agent workload is killed
when it does not exit within 30 seconds and its WSLc session must then be
absent, which removes the agent-release failure seen during issue #8.

The role ledger records its owner process (ID and start time) and each
role's executor container or agent session. An executor is identified as the
single container that appears in the MXC daemon sessions across its
provisioning, before any fallible setup step, and its hostname must then match
that identity; a provisioning failure that added no container is released at
once. A Run cancelled while provisioning is still in flight stops waiting at
once; the container that provisioning creates later is identified, released,
and its ledger closed, or the role stays recorded and keeps blocking. Release
is verified by deprovisioning, MXC reporting `NotProvisioned`, and independent
absence from the WSLc inventory; a stop that fails because the container never
started does not count against it (measured: such a stop returns "is not
running" while the other three checks pass). A later check releases only those
recorded resources of an owner that
has exited: it terminates a still-listed `cm5-` agent session before checking
its absence and accepts a WSLc inventory only in its known format. It writes
the result under `active-mxc-roles\recovered`. Recovery re-reads a marker after
confirming its owner exited and keeps it blocking if it changed. A recoverer
persists a reservation of the marker before its first release call and keeps
it until its pending native calls return, so no other process releases the
same roles concurrently; a reservation that cannot be persisted or read
blocks. Recovery is serialized across processes and Windows
sessions by `recovery.lock` in the ledger directory, waited for at most 30
seconds before failing closed. A ledger's first marker is written under that
lock only when no other owner's marker exists, so two processes cannot start
roles concurrently. Recovery accepts only complete identities: an executor
with its MXC ID and hex container ID, or an agent session named after its
marker. A caller without a ledger waits for provisioning to finish so no
container is left without an owner. A leftover whose owner is
alive, whose format is unknown, or whose role was never identified (a crash
inside provisioning while another container appeared) still blocks new Runs.
Cancelling during Evaluation keeps the Run's verified cleanup only when the
evaluator reports its own release as verified.

Measured cross-process recovery: a child test process provisioned an executor
and an agent, then exited without releasing them. Its agent session had
already ended with its creator process; the executor container remained until
the next process's check released it, removed the marker, and an unrelated
control container kept working.

Live smoke (WinUI, authenticated with the user's Copilot account; app built
from this branch with Copilot SDK 2.0.16, MXC 1.3.0, WSL 3.0.5; evidence kept
in that machine's local app history, not in the repository): a two-Run
Comparison was cancelled with
"Cancel Run" during Run 1's agent turn. Run 1 recorded the turn start, abort,
release, and a Cancelled end; Run 2 then started, streamed tool and session
events, and Finished. The ledger was empty afterwards and the cancelled Run
kept its session evidence. History lists every Run event in a scrollable
"Run events" box.
