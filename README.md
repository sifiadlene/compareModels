# compareModels

`compareModels` is an early-stage Windows app for comparing coding-agent
Configurations. The WinUI app schedules repeated Runs with guarded Copilot
Enterprise execution, protected Evaluation, and local history. The first
approved authenticated desktop smoke passed on a disposable fixture and
reopened the saved result after cleanup; this is not evidence for arbitrary Tasks.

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

## WinUI Comparison

On x64 Windows with .NET 10, Git, WSL 3.0.5 or later, and MXC WSLc 1.3.0,
prepare the agent image before opening the desktop app. Optionally warm the
default `python3` Task image. Image preparation can download dependencies.

```powershell
dotnet run --project .\src\IsolatedCopilotRun\IsolatedCopilotRun.csproj -c Release -- prepare-comparison-image
dotnet run --project .\src\IsolatedCopilotRun\IsolatedCopilotRun.csproj -c Release -- prepare-comparison-agent-image
```

For authenticated use, supply the Copilot Enterprise credential privately
through `COPILOT_GITHUB_TOKEN` in the app's launch environment. Do not put it
in the prompt, repository, or command history. Start the app from that
environment:

```powershell
dotnet run --project .\src\CompareModels.WinUI\CompareModels.WinUI.csproj -c Release
```

Use a local checkout with its own `.git` directory, a fixed commit ID, and a
prompt. The Task environment is an app-owned build recipe: Debian package
names (optionally `name=version`) installed on the app's digest-pinned
Debian base. Image references, tags, and registries are refused because
the executor trusts the image's shell and sandbox helpers. Preparation
builds or reuses the recipe image and retains its digest identity. A saved
Task keeps that digest; if the same recipe later resolves to another image,
preparation is refused and the user must save a new Task.

An optional setup command runs in bash as the unprivileged workload,
without network access, confined to the project workspace, within five
minutes. Every Run uses the same prepared starting state before its agent
timer starts. Preparing an unchanged saved Task reuses its retained setup
snapshot when available; otherwise setup runs again. Setup may not leave
empty directories, which the retained state cannot carry. A failed setup is
saved on the Task and cannot launch. CPU and memory limits can be recorded,
but the stable MXC 1.3.0 WSLc backend cannot enforce them, so preparation
refuses launch while either is set. The execution limit is set per Task
from 1 to 60 minutes (default 10); other values are refused.
Saved Tasks can be reopened to edit them or inspect their preparation
result.

Choose **Discover strategies**, select an eligible fixed Model strategy, and
use **Save Configuration**. Discovery sends no model request. The Enterprise
catalog must allow the model, report tool-call support and the `/responses`
route, and not mark it as a utility model. Auto and Fusion are listed with a
reason they are unavailable for protected Runs. Choose visible tools and any
separate permission denials, and optionally select a catalog-listed reasoning
effort (experimental). **Required SDK restrictions** offers only delegation
off and tool search off: the app verifies the initialized tool list, not
internal runtime state. See the [capability matrix](docs/spec.md#capabilities-and-external-access)
for settings that are requested but not verified, including memory suppression.

A Comparison runs the edited Task plus any saved Tasks selected under
"Also run these saved Tasks". Select the saved Configurations and set the
repetition count per Task and Configuration (default three, up to 1,000
total planned Runs). **Preflight and review** prepares all selected Tasks.
Runs are sequential, Configuration order rotates across repetitions, and
every Run gets a new executor, agent session, and workspace seeded from
its Task's prepared starting state.

Task networking is always blocked for the agent's commands and tools. The
form lists allowlisted and unrestricted networking and web tools, but MXC
1.3.0 can't enforce them, so they can't be selected and preflight refuses
them rather than running blocked. Model inference goes only through the
app's guard and isn't Task network access. Local MCP servers are off unless
listed, one per line as `name | allowed tools, comma-separated | command`
(for example `notes | read_note | python3 tools/notes.py`). The command
runs from the prepared starting state in its own token-free, network-denied
workload, and `python3` must be among the Task packages. Commands may not
carry credential options such as `--token`. Preflight starts the server to
admit only the listed tools, and review warns that their information can
reach the model provider.
Failed Runs are never retried; every scheduled Run, including ones that
were never started after a cancellation or failure, keeps its own outcome.

While Runs execute, the window lists their typed progress events (stage,
host tool name and result, and agent turn, abort, or error types; never
prompts, arguments, or output), and each Run keeps them in history.
"Cancel Run" ends only the active Run: its tools stop, its roles are
released, and the next Run starts only if that release was verified.
"Stop Comparison" ends the whole Comparison. A cancelled Run keeps available
usage, timing, events, and session evidence; it has no code diff unless it was
cancelled during Evaluation, after capture. A Run that
reaches its execution limit during a tool call likewise has no diff or
Evaluation. "Rerun this
Comparison" prepares a fresh Comparison from the selected one's saved Tasks,
Configurations, and repetitions and shows the same approval dialog; nothing
is resumed. If the app exits while it owns MXC roles, the next check releases
only the containers and agent sessions recorded for that exited process and
records them under `active-mxc-roles\recovered`; a leftover whose roles were
never identified still blocks new Runs until it is inspected. Selecting a
saved Comparison first shows a summary for each Task and Configuration
pair: terminal outcomes, Correctness over Runs with a verdict, and timing,
token, and usage distributions that each state their denominator and which
outcomes they include. Missing measurements stay unavailable rather than
zero, and no combined winner score is shown. History lists
every event of the Run chosen under "Inspect Run", loaded on demand. Select
a terminal Run to add, edit, or clear its optional human review separately
from the automated results.

Protected Evaluation supports `python-line` for one command-level result
and `python-lines` for individual JUnit results. Enter the tracked relative
ASCII `.py` path without spaces, followed by the expected output, one
argument per line. All blank expectation lines count, including trailing
blank lines added by pressing Enter after the last value.
`python-line` accepts one expected line; `python-lines` accepts one to eight.
In both cases each line can contain up to 4096 characters without control
characters, with at most 64 KiB total in UTF-8 including newlines. The script
runs in a fresh role. The app checks its exit status and exact combined
standard output and error, including the final newline. For `python-lines`,
it generates JUnit from the frozen expectations. The app does not execute
arbitrary shell acceptance commands or trust JUnit files from the candidate.
Mark withheld checks in the Task form
to identify them in history; do not include their expectations in the coding
prompt. Passing checks are evidence, not proof of defect-free code.
Python runs in isolated mode and can
import modules from the checked script's directory. Evaluation has a
two-minute budget. A started candidate that exceeds its execution or output
limit fails the check; if Evaluation cannot start or its boundary cannot be
verified, no Correctness verdict is available. The baseline check runs on
the prepared starting state: a check that runs and fails is recorded and may
proceed to approval, while an unrunnable check blocks launch with its diagnostic.

The baseline uses committed blobs only and rejects symlinks, submodules,
and unsupported paths. Capture excludes only newly generated `.pyc` files
under `__pycache__` before computing both the diff and Evaluation identity.
The retained text diff uses contextual hunks and is limited to 1 MiB;
unsupported binary changes cannot be retained.

Preflight sends no prompt. A runnable baseline may fail its assertion. The
app verifies each selected fixed Model strategy against the pinned guarded
Enterprise profile demonstrated with `gpt-6.1-terra` in
[#70](https://github.com/sifiadlene/compareModels/issues/70). If any required
check fails, there is no fallback. Explicit confirmation permits the
shown number of potentially billable Runs (Tasks × Configurations ×
repetitions), not a number of model requests or a spend cap. The app
shows the agent outcome separately from Evaluation and saves the diff and
available usage locally; it does not apply the diff to the source checkout.

Open **Local history** to revisit a saved Comparison after restarting the app.
Use **Inspect Run** for the selected Run's checks, events, and diff preview.
**Export evidence** asks for a folder and writes one new local ZIP containing
`results.json`, `results.csv`, and any available patches and transcripts.
Missing numbers are blank in CSV and `null` in JSON; usage completeness
distinguishes unavailable and partial counts. Full retained patches are in the
archive even when the preview was truncated. The app redacts the configured
credential and flags changed patches, but prompts, diffs, and other execution
output can still contain sensitive information. Review an export before sharing
it. Nothing is uploaded automatically.

**Delete local history** asks for confirmation before removing the selected
Comparison and its owned evidence. It leaves source repositories, saved Tasks
and Configurations, other Comparisons, and previously exported ZIPs alone.
If a file cannot be removed, the app reports pending cleanup and retries on
restart. Invalid history records are quarantined without hiding valid entries.

For gated Windows coverage, set `COMPAREMODELS_WSL_TESTS=1` and run
`IsolatedCopilotRun.Tests` and `MxcTaskNetwork.Tests`. The credential-free
tests and the CLI feasibility fixture do not replace the live WinUI smoke.
Signed-in catalog and local MCP admission tests also need
`COPILOT_GITHUB_TOKEN` but send no model request. The two billable tests
additionally require `COMPAREMODELS_BILLABLE_TESTS=1`. Each starts one Run
that can make multiple model requests; filter to the test you approved if
you intend to run only one.
Use one separately approved Run on a disposable, non-sensitive Git fixture
with a runnable failing baseline and dirty/untracked sentinels. Confirm no
preflight prompt submission, confirm the retained diff and Evaluation refer to
the same candidate snapshot, check cleanup and available usage, and reopen
results after restarting the app. Confirm that the dirty and untracked
sentinels were excluded and the source checkout was not changed. Allow
25 minutes for the smoke, excluding image preparation and the wait for
approval. Do not retry automatically or count a missing observation as passing.
