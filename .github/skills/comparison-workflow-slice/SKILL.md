---
name: comparison-workflow-slice
description: >-
  Map compareModels issue criteria to existing ComparisonWorkflow behavior,
  remaining gaps, and targeted offline tests. Use for work on Task and
  Configuration snapshots, Run scheduling or recovery, Evaluation results,
  reported usage, summaries, or retained Run evidence.
---

# Comparison workflow slice

Identify the smallest change supported by the current code and one focused
way to verify it. For a read-only request, stop at the brief.

1. Start with the requested criteria. If only an issue number is given, read
   that issue, not the entire backlog. Use the [glossary](../../../GLOSSARY.md)
   for terminology and the [primary test seam](../../../docs/spec.md#primary-seam)
   for scope. Read other specification sections only for criteria they govern.
2. Search by behavior in
   [ComparisonWorkflow](../../../src/ComparisonCore/ComparisonWorkflow.cs)
   and its [workflow tests](../../../src/ComparisonCore.Tests/ComparisonWorkflowTests.cs).
   Open matching methods and assertions, not the whole suite. For result
   semantics, inspect the relevant section of
   [Evaluation](../../../src/ComparisonCore/Evaluation.cs) or
   [Domain](../../../src/ComparisonCore/Domain.cs). Read UI or live adapter
   code only for criteria that cross those boundaries.
3. For each criterion, cite what is already implemented, what is missing,
   and which layer owns the gap. Mark uncertain behavior unverified rather
   than inferring it from a test name. Keep Run outcome separate from
   Evaluation, and unavailable usage separate from zero. Fake-backed tests
   do not establish live SDK, isolation, or WinUI behavior.
4. Recommend the smallest remaining slice and the corresponding test
   method or new scenario at the public workflow seam. For approved
   offline verification, run `dotnet test` for
   `src\ComparisonCore.Tests\ComparisonCore.Tests.csproj` with
   `--filter 'FullyQualifiedName~<test-method>'` using the actual method
   name. Use the existing TDD skill for test design when available; do not
   introduce a live dependency for a deterministic workflow check.
