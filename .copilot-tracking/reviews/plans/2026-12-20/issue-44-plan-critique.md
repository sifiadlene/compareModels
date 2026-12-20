<!-- markdownlint-disable-file -->
# Plan Critique: issue-44

* Plan: `.copilot-tracking/plans/2026-12-20/issue-44-plan.md`
* Critique type: standard (independent rubber-duck reviewer)
* Initial verdict: Revise (1 critical, 5 major)
* Final verdict: Pass after plan revision

## Findings and Resolutions

| ID | Severity | Finding | Resolution in plan |
|---|---|---|---|
| PC-001 | Critical | Working directory, UID 1000, dropped capabilities, and `no_new_privs` do not by themselves confine `bash` to `/workspace`; reading `/proc/self/status` proves identity, not confinement. | Plan now defines confinement as enforced by the executor boundary: `/workspace` is the only host path mounted into the executor and UID 1000 cannot write any other persistent image path. Superseded by RF-001 (see `reviews/logs/2026-12-20/issue-44-refinement.md`): accepting writable scratch outside `/workspace` did not meet the criterion, so every handler now runs under a kernel-enforced Landlock ruleset that permits writes only beneath `/workspace`. The live fixture asserts a write outside `/workspace` fails, a write inside appears on the host, and the mount table exposes no other host path. |
| PC-002 | Major | `realpath` validates the path, not the operation; other writers can race it; `glob` traversal is filtered only afterwards. | Handler calls are serialised and every `bash` call is followed by killing and verifying the absence of all UID 1000 survivors, so no workload process can mutate `/workspace` while a file tool runs. The residual traversal by `glob` happens as UID 1000 inside the token-free executor, which has no host data outside `/workspace`; matches are re-canonicalised. RF-001 adds kernel enforcement: file tools run under a Landlock ruleset that permits reads only from `/usr` and `/workspace` and writes only beneath `/workspace`. |
| PC-003 | Major | The executor runner has no defined completion point; stdin and cleanup failures sit outside the timeout and evidence contract. | One deadline covers stdin writing and execution; raw bytes from both streams count toward the limit; results are finalised after exit. Cleanup failures are recorded with a fixed reason and poison the handler instance so later calls are rejected (`executor cleanup unverified`). |
| PC-004 | Major | `edit` used the bounded tool output as a file-transfer channel and could write back a stale snapshot. | `edit` is one executor operation: the canonical path check and an exact-once byte replacement in place using Debian's essential `perl-base`, with an explicit 1 MiB file bound. Only a short status is returned. |
| PC-005 | Major | Secret checks covered arguments but not the final dispatch (stdin, assembled content). | A single dispatch point checks the final argv and stdin for registered secrets before calling the runner. A test proves a canary in `create` stdin never reaches the runner and that evidence contains neither payload nor canary. |
| PC-006 | Major | Fake exit codes prove mapping, not confinement; the live check could pass on unrelated failures. | Replaced the proposed CLI command with one opt-in no-inference WSL integration test that calls the six handlers directly against a real executor and asserts each negative case's specific reason, its matching `tools.jsonl` record, no unintended mutation, and no surviving workload. |
