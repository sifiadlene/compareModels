using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ComparisonCore;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class ComparisonPreparationTests(ITestOutputHelper output)
{
    private static readonly ImmutableArray<ConfigurationDraft> VerifiedModel = [new("terra", new(ModelStrategyKind.Fixed, "gpt-6.1-terra"))];

    [Fact]
    public void ReleasingRolesContinuesPastAnyCleanupFailureAndReportsTheFirstOnlyWhenNothingElseFailed()
    {
        var disposed = new List<string>();
        IDisposable[] Roles() =>
        [
            new Role("executor", disposed, new IOException("ledger marker busy")),
            new Role("mcp-notes", disposed, null),
            new Role("mcp-other", disposed, new InvalidOperationException("Workload processes survived termination: 1"))
        ];

        var report = new JsonObject();
        var first = ComparisonPreflight.ReleaseRoles(Roles(), report);

        Assert.Equal(["executor", "mcp-notes", "mcp-other"], disposed);
        Assert.IsType<IOException>(first);
        Assert.Equal(["Role release failed (IOException).", "Workload processes survived termination: 1"],
            report["release"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.DoesNotContain("ledger marker busy", report.ToJsonString());

        disposed.Clear();
        var failed = new JsonObject { ["failure"] = new JsonObject { ["stage"] = "McpSetup" } };
        Assert.Null(ComparisonPreflight.ReleaseRoles(Roles(), failed));
        Assert.Equal(3, disposed.Count);
        Assert.Equal(2, failed["release"]!.AsArray().Count);
    }

    private sealed class Role(string name, List<string> disposed, Exception? failure) : IDisposable
    {
        public void Dispose()
        {
            disposed.Add(name);
            if (failure is not null)
            {
                throw failure;
            }
        }
    }

    [Fact]
    public async Task GitSnapshotUsesCommittedObjectsRatherThanWorkingFilesOrExportRules()
    {
        using var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, ".gitattributes"), "sample.py export-ignore\n");
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('committed')\n");
        string commit = fixture.Commit();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('dirty')\n");
        File.WriteAllText(Path.Combine(fixture.Root, "untracked.txt"), "untracked\n");

        var actual = await ComparisonGitSource.ReadAsync(fixture.Root, commit[..10], CancellationToken.None);
        var expected = new ComparisonSnapshot();
        expected.Add(".gitattributes", new(false, "sample.py export-ignore\n"u8.ToArray()));
        expected.Add("sample.py", new(false, "print('committed')\n"u8.ToArray()));
        Assert.Equal(commit, actual.Commit);
        Assert.Equal(expected.GetIdentity(), actual.Snapshot.GetIdentity());
        Assert.Equal("print('dirty')\n", File.ReadAllText(Path.Combine(fixture.Root, "sample.py")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "untracked.txt")));
    }

    [Fact]
    public async Task GitSnapshotRejectsATrackedLink()
    {
        using var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "file"), "target");
        string oid = fixture.Git("hash-object", "-w", "file");
        fixture.Git("update-index", "--add", "--cacheinfo", $"120000,{oid},tracked-link");
        fixture.Git("commit", "-m", "Fixture with a tracked link");
        string commit = fixture.Git("rev-parse", "HEAD");

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(
            () => ComparisonGitSource.ReadAsync(fixture.Root, commit, CancellationToken.None));
        Assert.Contains("regular Git files", refusal.Message);
    }

    [Fact]
    public async Task CodeDiffAndEvaluationUseTheSameFrozenCandidate()
    {
        var baseline = Candidate("print('baseline')\n");
        baseline.Add("obsolete.txt", new(false, "remove me"u8.ToArray()));
        var original = Candidate("print('expected')\n");
        original.Add("added.txt", new(true, "new\n"u8.ToArray()));

        var candidate = await ComparisonSnapshot.FromArchiveAsync(original.ToArchive(), CancellationToken.None);
        Assert.Equal(original.GetIdentity(), candidate.GetIdentity());
        Assert.Equal("", await ComparisonPatch.CreateAsync(candidate, candidate, CancellationToken.None));
        Assert.Equal("""
            diff --git a/added.txt b/added.txt
            new file mode 100755
            --- /dev/null
            +++ b/added.txt
            @@ -0,0 +1,1 @@
            +new
            diff --git a/obsolete.txt b/obsolete.txt
            deleted file mode 100644
            --- a/obsolete.txt
            +++ /dev/null
            @@ -1,1 +0,0 @@
            -remove me
            \ No newline at end of file
            diff --git a/sample.py b/sample.py
            --- a/sample.py
            +++ b/sample.py
            @@ -1 +1 @@
            -print('baseline')
            +print('expected')
            """.ReplaceLineEndings("\n") + "\n", await ComparisonPatch.CreateAsync(baseline, candidate, CancellationToken.None));

        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);
        var image = new PreparedImage("must-not-provision", "unused", "unused", "unused");
        var report = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, baseline.GetIdentity(), check, CancellationToken.None);
        Assert.Null(report.ExitCode);
        Assert.Contains("identity", report.Diagnostic);

        candidate.Add("binary", new(false, [0]));
        await Assert.ThrowsAsync<InvalidDataException>(() => ComparisonPatch.CreateAsync(baseline, candidate, CancellationToken.None));
    }

    [Fact]
    public async Task ContextualPatchReconstructsALargeFileAndPreservesItsRawBytes()
    {
        using var fixture = new GitFixture();
        const string head = "# ";
        string contents = string.Concat(Enumerable.Range(0, 12_000)
            .Select(index => $"{head}{index:D5} {new string('x', 49)}\r\n")) + "print('before')";
        string edited = contents.Replace("print('before')", "print('after')", StringComparison.Ordinal);
        string file = Path.Combine(fixture.Root, "sample.py");
        File.WriteAllText(file, contents);
        fixture.Commit();
        var before = Candidate(contents);
        var after = Candidate(edited);
        var patch = await ComparisonPatch.CreateAsync(before, after, CancellationToken.None);
        Assert.True(patch.Length < 1024);
        var patchPath = Path.Combine(fixture.Root, "diff.patch");
        File.WriteAllText(patchPath, patch);
        fixture.Git("apply", "--check", patchPath);
        fixture.Git("apply", patchPath);
        Assert.Equal(Encoding.UTF8.GetBytes(edited), File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionCleanupFailureKeepsTheRoleLedgerAndAttemptsRedactedEvidence(bool refuseSecret)
    {
        using var fixture = new GitFixture();
        var paths = new RunPaths(Path.Combine(fixture.Root, "session"));
        var evidence = new EvidenceStore(paths.Evidence);
        const string syntheticSecret = "fixture-secret-not-a-credential";
        evidence.AddSecret(syntheticSecret);
        var ledger = new RunLedger($"comparison-test-{Guid.NewGuid():N}", paths.Evidence);
        ledger.Start("executor");
        try
        {
            var report = new JsonObject
            {
                ["stage"] = "AgentCleanup", ["observation"] = refuseSecret ? syntheticSecret : "observed",
                ["failure"] = new JsonObject { ["stage"] = "Agent", ["type"] = "TaskCanceledException" }
            };
            ComparisonPreflight.RecordRelease(report, "Executor release was not verified (lost=True, absent=False).");
            var error = Assert.Throws<RunInfrastructureException>(
                () => ComparisonPreflight.CompleteSession(paths, ledger, evidence, report, retainReport: true));
            Assert.Equal(CleanupStatus.Unverified, error.Cleanup);
            Assert.Contains("role release was not verified", error.Message);
            Assert.Contains("The session failed at Agent (TaskCanceledException).", error.Message);
            Assert.Contains("(lost=True, absent=False)", error.Message);
            Assert.True(File.Exists(Path.Combine(RunLedger.Directory, ledger.RunId)));
            string sessionFile = Path.Combine(paths.Evidence, "session.json");
            if (refuseSecret)
            {
                Assert.Contains("evidence could not be saved", error.Message);
                Assert.False(File.Exists(sessionFile));
            }
            else
            {
                var retained = JsonNode.Parse(File.ReadAllText(sessionFile));
                Assert.Equal("Unverified", retained?["cleanup"]?.GetValue<string>());
                Assert.Equal("AgentCleanup", retained?["stage"]?.GetValue<string>());
            }
        }
        finally
        {
            ledger.Release("executor");
            Assert.True(ledger.Close());
        }
    }

    [WslFact]
    public async Task ProtectedCheckUsesFrozenExpectationInsteadOfCandidateReport()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);

        var baseline = Candidate("from helper import message\nprint(message)\n");
        baseline.Add("helper.py", new(false, "message = 'baseline'\n"u8.ToArray()));
        baseline.Add("reports/junit.xml", new(false, "<testsuite><testcase name='forged-pass'/></testsuite>"u8.ToArray()));
        var failed = await ProtectedLineEvaluation.EvaluateAsync(image, baseline, baseline.GetIdentity(), check, token);
        Assert.Equal(1, failed.ExitCode);
        Assert.Null(failed.JUnitXml);

        ComparisonSnapshot candidate;
        using (var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token))
        {
            await executor.SeedArchiveAsync(baseline.ToArchive(), token, asWorkload: true);
            var edit = await executor.RunToolAsync(["/bin/sh", "-c",
                "printf '%s\\n' 'import sys, time' 'assert sys.flags.isolated' 'time.sleep(6)' 'message = \"expected\"' > helper.py && python3 -m py_compile helper.py"],
                null, TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, edit.ExitCode);
            await executor.KillWorkloadAsync();
            candidate = await ComparisonSnapshot.FromArchiveAsync(
                await executor.CaptureAsync(token, ComparisonSnapshot.MaxTarSize), token, baseline);
        }
        Assert.DoesNotContain(candidate.Files.Keys, path => path.EndsWith(".pyc", StringComparison.Ordinal));
        var patch = await ComparisonPatch.CreateAsync(baseline, candidate, token);
        Assert.Contains("+message = \"expected\"", patch, StringComparison.Ordinal);
        var staged = await ComparisonSnapshot.FromArchiveAsync(candidate.ToArchive(), token);
        var passed = await ProtectedLineEvaluation.EvaluateAsync(image, staged, candidate.GetIdentity(), check, token);
        Assert.Equal(0, passed.ExitCode);
    }

    [WslFact]
    public async Task ProtectedMultilineCheckReportsEachFrozenExpectationRatherThanCandidateJUnit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var check = new AcceptanceCheck("fixture", "python-lines", Arguments: ["sample.py", "", "expected"]);
        var candidate = Candidate("print('\\nwrong')\n");
        candidate.Add("junit.xml", new(false, "<testsuite><testcase name='forged-pass'/></testsuite>"u8.ToArray()));

        var result = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, candidate.GetIdentity(), check, token);

        Assert.Equal(1, result.ExitCode);
        var cases = System.Xml.Linq.XDocument.Parse(Assert.IsType<string>(result.JUnitXml)).Root!.Elements("testcase").ToArray();
        Assert.Collection(cases, first =>
        {
            Assert.Equal("Output line 1", (string?)first.Attribute("name"));
            Assert.Empty(first.Elements());
        }, second =>
        {
            Assert.Equal("Output line 2", (string?)second.Attribute("name"));
            Assert.Contains("missing or different", (string?)second.Element("failure")?.Attribute("message"));
        });
    }

    [Fact]
    public void ProtectedMultilineCheckAcceptsEightBoundedLines()
    {
        ProtectedLineEvaluation.Validate(new("fixture", "python-lines",
            Arguments: ["sample.py", new string('x', 4096), "", "3", "4", "5", "6", "7", "8"]));
    }

    [WslFact]
    public async Task ProtectedMultilineCheckRequiresCompleteExactOutputAndSuccessfulExit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var check = new AcceptanceCheck("fixture", "python-lines", Arguments: ["sample.py", "first", "second"]);
        foreach (var (script, failure) in new (string Script, string? Failure)[]
        {
            ("print('first\\nsecond')\n", null),
            ("print('first\\nsecond\\nextra')\n", "This line matched"),
            ("print('first\\nsecond')\nraise SystemExit(3)\n", "This line matched"),
            ("print('first\\nsecond', end='')\n", "missing or different")
        })
        {
            var candidate = Candidate(script);
            var result = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, candidate.GetIdentity(), check, token);

            Assert.Equal(failure is null ? 0 : 1, result.ExitCode);
            var cases = System.Xml.Linq.XDocument.Parse(Assert.IsType<string>(result.JUnitXml)).Root!.Elements("testcase").ToArray();
            Assert.Equal(2, cases.Length);
            Assert.Null(cases[0].Element("failure"));
            string? diagnostic = (string?)cases[1].Element("failure")?.Attribute("message");
            if (failure is null)
            {
                Assert.Null(diagnostic);
            }
            else
            {
                Assert.Contains(failure, diagnostic);
            }
        }
    }

    [Theory]
    [InlineData("sample.py", 0, 0)]
    [InlineData("sample.py", 9, 1)]
    [InlineData("sample.py", 1, 4097)]
    [InlineData("my file.py", 2, 1)]
    [InlineData("caf\u00e9.py", 2, 1)]
    public void ProtectedMultilineCheckRefusesUnenforceableDefinitions(string path, int lines, int length)
    {
        var refusal = Assert.Throws<ComparisonBlockedException>(() => ProtectedLineEvaluation.Validate(
            new("fixture", "python-lines", Arguments: [path, .. Enumerable.Repeat(new string('x', length), lines)])));
        Assert.Contains("ASCII", refusal.Message);
    }

    [Fact]
    public void ProtectedMultilineCheckRefusesExpectedOutputAboveTheUtf8Limit()
    {
        string line = new('\u0800', 4096);
        var refusal = Assert.Throws<ComparisonBlockedException>(() => ProtectedLineEvaluation.Validate(
            new("fixture", "python-lines", Arguments: ["sample.py", .. Enumerable.Repeat(line, 6)])));
        Assert.Contains("64 KiB", refusal.Message);
    }

    [WslFact]
    public async Task ProtectedMultilineCheckDoesNotConfuseInvalidUtf8WithAUnicodeReplacementCharacter()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var check = new AcceptanceCheck("fixture", "python-lines", Arguments: ["sample.py", "\uFFFD", "ok"]);
        var candidate = Candidate("import sys\nsys.stdout.buffer.write(b'\\xff\\nok\\n')\n");

        var result = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, candidate.GetIdentity(), check, token);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not valid UTF-8", result.Diagnostic);
        Assert.Null(result.JUnitXml);

        var baseline = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, candidate.GetIdentity(), check, token, baseline: true);

        Assert.Equal(1, baseline.ExitCode);
        Assert.Contains("not valid UTF-8", baseline.Diagnostic);
    }

    [WslFact]
    public async Task EachRunExecutorStartsFromTheRetainedStateWithoutAnEarlierRunsChanges()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var retained = Candidate("print('baseline')\n");
        var captured = new List<ComparisonSnapshot>();
        foreach (bool edit in new[] { true, false })
        {
            // Mirrors one Run: a new executor seeded from the Task's retained state, as WithVerifiedSessionAsync does.
            using var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token);
            await executor.SeedArchiveAsync(retained.ToArchive(), token, asWorkload: true);
            if (edit)
            {
                var written = await executor.WorkloadProbeAsync(
                    "cd /workspace && printf \"print('edited')\\n\" > sample.py && printf leftover > leftover.txt && touch /tmp/run-marker",
                    token);
                Assert.True(written.ExitCode == 0, written.Output);
            }
            else
            {
                var home = await executor.WorkloadProbeAsync("test ! -e /tmp/run-marker && test ! -e /workspace/leftover.txt", token);
                Assert.True(home.ExitCode == 0, home.Output);
            }
            await executor.KillWorkloadAsync();
            captured.Add(await ComparisonSnapshot.FromArchiveAsync(
                await executor.CaptureAsync(token, ComparisonSnapshot.MaxTarSize), token, retained));
        }

        Assert.True(captured[0].Contains("leftover.txt"));
        Assert.NotEqual(retained.GetIdentity(), captured[0].GetIdentity());
        Assert.Equal(retained.GetIdentity(), captured[1].GetIdentity());
    }

    [WslFact]
    public async Task CandidateOutputLimitFailsEvaluationButBlocksAnUnrunnableBaseline()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var snapshot = Candidate("print('x' * 70000)\n");
        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);
        var candidate = await ProtectedLineEvaluation.EvaluateAsync(image, snapshot, snapshot.GetIdentity(), check, token);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Contains("bounded output", candidate.Diagnostic);
        var baseline = await ProtectedLineEvaluation.EvaluateAsync(image, snapshot, snapshot.GetIdentity(), check, token, baseline: true);
        Assert.Null(baseline.ExitCode);
        Assert.Contains("bounded output", baseline.Diagnostic);
    }

    [WslFact]
    public async Task CandidateExceedingEvaluationDeadlineFailsTheCheck()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var snapshot = Candidate("import time\ntime.sleep(150)\nprint('expected')\n");
        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);
        var result = await ProtectedLineEvaluation.EvaluateAsync(image, snapshot, snapshot.GetIdentity(), check, token);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("timed out", result.Diagnostic);
    }

    [WslFact]
    public async Task ImageWithoutPythonDoesNotProduceACompletedBaseline()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-comparison-no-python-test", output.WriteLine, token);
        var snapshot = Candidate("print('expected')\n");
        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);

        var report = await ProtectedLineEvaluation.EvaluateAsync(image, snapshot, snapshot.GetIdentity(), check, token);
        Assert.Null(report.ExitCode);
        Assert.Contains("launcher", report.Diagnostic);
    }

    [WslFact]
    public async Task RunnableFailingBaselineStillCannotAuthorizeWithoutCredentials()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('baseline')\n");
        var commit = fixture.Commit();
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, deadline.Token);
        var draft = new ComparisonDraft(new(fixture.Root, commit, "Change the sample output", "python3", "",
            "python-line", ["sample.py", "expected"], new(TaskLimits.DefaultRunTimeout)), VerifiedModel);

        var refusal = await Assert.ThrowsAsync<TaskPreparationException>(
            () => new ComparisonPreflight().PrepareAsync(draft, deadline.Token));
        Assert.Contains("Local prerequisites and baseline check verified.", refusal.Message);
        Assert.Contains("No model request was sent.", refusal.Message);
        Assert.Equal((PreparationStatus.Ready, 1, ComparisonPreflight.ImageIdentity(image)),
            (refusal.Preparation.Status, refusal.Preparation.BaselineExitCode, refusal.Preparation.Environment));
    }

    [Fact]
    public async Task PreparationRefusesImageReferencesAndUnenforceableLimitsBeforeAnyWork()
    {
        var task = new TaskDraft("missing-repository", "HEAD", "Change the sample output", "python3", "",
            "python-line", ["sample.py", "expected"], new(TaskLimits.DefaultRunTimeout));
        foreach (string reference in new[] { "python:3.12", "ghcr.io/owner/image", "debian@sha256:abc", "-o=evil" })
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => new ComparisonPreflight()
                .PrepareAsync(new(task with { Packages = reference }, VerifiedModel), CancellationToken.None));
            Assert.Contains("Image references", refusal.Message);
        }
        foreach (var limits in new TaskLimits[] { new(TaskLimits.DefaultRunTimeout, CpuCount: 2), new(TaskLimits.DefaultRunTimeout, MemoryMiB: 512) })
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => new ComparisonPreflight()
                .PrepareAsync(new(task with { Limits = limits }, VerifiedModel), CancellationToken.None));
            Assert.Contains("cannot enforce CPU or memory", refusal.Message);
        }
        foreach (var minutes in new[] { 0.5, 61 })
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => new ComparisonPreflight()
                .PrepareAsync(new(task with { Limits = new(TimeSpan.FromMinutes(minutes)) }, VerifiedModel), CancellationToken.None));
            Assert.Contains("from 1 to 60 minutes", refusal.Message);
        }
        Assert.Equal("python3 git=1:2.39", ComparisonPreflight.NormalizePackages("  python3\n git=1:2.39 "));

        const string syntheticCredential = "fixture-secret-not-a-credential";
        var unsafeDraft = await Assert.ThrowsAsync<UnsafeDraftException>(() => new ComparisonPreflight(syntheticCredential)
            .PrepareAsync(new(task with { Packages = "python:3.12", SetupCommand = $"echo {syntheticCredential}" },
                VerifiedModel), CancellationToken.None));
        Assert.DoesNotContain(syntheticCredential, unsafeDraft.Message);

        foreach (var strategy in new ModelStrategy[] { new(ModelStrategyKind.Auto, null), new(ModelStrategyKind.Fusion, null),
            new(ModelStrategyKind.Fixed, "gpt 6"), new(ModelStrategyKind.Fixed, null) })
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => new ComparisonPreflight().PrepareAsync(
                new(task, [.. VerifiedModel, new("second", strategy)]), CancellationToken.None));
            Assert.Contains("'second'", refusal.Message);
            Assert.Contains(strategy.Kind == ModelStrategyKind.Fixed ? "exact model ID" : "not substituted", refusal.Message);
        }
    }

    [Fact]
    public async Task Preflight_RefusesUnsupportedToolRestrictionsBeforeReadingTheRepository()
    {
        var defaults = VerifiedModel[0];
        var task = new TaskDraft("missing-repository", "", "Work on the sample.", "", "", "python-line",
            ["sample.py", "expected"], new(TaskLimits.DefaultRunTimeout));
        foreach (var (config, expected) in new (ConfigurationDraft, string)[]
        {
            (defaults with { AvailableTools = ["view", "view"] }, "duplicate"),
            (defaults with { AvailableTools = ["unknown"] }, "unknown"),
            (defaults with { AvailableTools = [""] }, "unknown"),
            (defaults with { AvailableTools = [], DeniedTools = ["edit"] }, "not visible"),
            (defaults with { AvailableTools = ["bash", "create", "edit", "glob", "grep", "view", "extra"] }, "at most 6"),
            (defaults with { ReasoningEffort = "guess-a-setting" }, "reasoning effort"),
            (defaults with { ReasoningEffort = "none" }, "reasoning effort"),
            (defaults with { ReasoningEffort = "" }, "reasoning effort")
        })
        {
            var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
                new ComparisonPreflight(null).PrepareAsync(new(task, [config]), CancellationToken.None));
            Assert.Contains(expected, failure.Message);
        }
    }

    private static readonly Dictionary<(AdvancedSdkControl, bool), ControlSupport> ExpectedAdvancedSupport = new()
    {
        [(AdvancedSdkControl.Memory, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Memory, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.Skills, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Skills, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.AgentDelegation, false)] = ControlSupport.Verified,
        [(AdvancedSdkControl.AgentDelegation, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.Retrieval, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Retrieval, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.ToolSearch, false)] = ControlSupport.Verified,
        [(AdvancedSdkControl.ToolSearch, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.ContextManagement, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.ContextManagement, true)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Citations, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Citations, true)] = ControlSupport.Experimental,
        [(AdvancedSdkControl.Telemetry, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.Telemetry, true)] = ControlSupport.Unsupported,
        [(AdvancedSdkControl.FileTracking, false)] = ControlSupport.Unverified,
        [(AdvancedSdkControl.FileTracking, true)] = ControlSupport.Unverified
    };

    [Fact]
    public void AdvancedSdkMatrix_RecordsEveryControlAndValueForThePinnedRuntime()
    {
        var controls = ((IComparisonPreflight)new ComparisonPreflight(null)).DescribeControls();
        var advanced = controls.Where(control => control.Option is not null).ToArray();

        Assert.Equal(ExpectedAdvancedSupport.Count, advanced.Length);
        Assert.Equal(ExpectedAdvancedSupport.OrderBy(pair => pair.Key),
            advanced.Select(control => KeyValuePair.Create((control.Option!.Value.Control, control.Option.Value.Enabled), control.Support))
                .OrderBy(pair => pair.Key));
        Assert.All(advanced, control =>
        {
            Assert.Contains("SDK 2.0.16", control.Note);
            Assert.Contains("runtime 1.0.129", control.Note);
            Assert.Null(control.Tool);
        });
        // Nothing beyond the off restrictions is offered as verified, so nothing experimental or unverified is enabled.
        Assert.DoesNotContain(advanced, control => control.Option!.Value.Enabled && control.Support == ControlSupport.Verified);
        Assert.Equal(advanced.Length, advanced.Select(control => control.Name).Distinct().Count());
        // Off values the runtime cannot confirm are described as requested, never as guaranteed or as preventing carryover.
        foreach (var control in new[] { AdvancedSdkControl.Memory, AdvancedSdkControl.Skills, AdvancedSdkControl.Retrieval,
            AdvancedSdkControl.Telemetry })
        {
            Assert.Contains("requests", advanced.Single(row => row.Option == new AdvancedSdkOption(control, false)).Note);
        }
        Assert.All(advanced, control =>
        {
            Assert.DoesNotContain("nothing carries", control.Note);
            Assert.DoesNotContain("sets session telemetry off", control.Note);
            Assert.DoesNotContain("always set off", control.Note);
        });
        var instructions = controls.Single(control => control.Name == AdvancedSdkSettings.InstructionsControl);
        Assert.Equal(ControlSupport.Unverified, instructions.Support);
        Assert.Null(instructions.Option);
        // Instruction files are only requested off; the runtime does not confirm they were skipped.
        Assert.Contains("requested off", instructions.Note);
        Assert.Contains("suppression unverified", instructions.Note);
        Assert.DoesNotContain("never loaded", instructions.Note);
        // Delegation off claims only what the exact tool-set check proves, not that agents are disabled.
        string delegation = advanced.Single(row => row.Option == new AdvancedSdkOption(AdvancedSdkControl.AgentDelegation, false)).Note;
        Assert.Contains("no delegation or sub-agent tool is exposed", delegation);
        Assert.Contains("not claimed disabled", delegation);
        Assert.DoesNotContain("only host-owned tools are visible", delegation);
    }

    [Fact]
    public void AdvancedSdkMatrix_MatchesTheSpecificationTable()
    {
        string spec = File.ReadAllText(FindRepositoryFile("docs", "spec.md"));
        var rows = spec.ReplaceLineEndings("\n").Split('\n')
            .SkipWhile(line => line != "<!-- advanced-sdk-matrix -->").Skip(3)
            .TakeWhile(line => line.StartsWith('|'))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries)[1..^1])
            .Select(cells => (cells[0], cells[1]))
            .ToArray();
        var controls = ((IComparisonPreflight)new ComparisonPreflight(null)).DescribeControls()
            .Where(control => control.Option is not null || control.Name == AdvancedSdkSettings.InstructionsControl)
            .Select(control => (control.Name, control.Support.ToString()))
            .ToArray();

        Assert.NotEmpty(rows);
        Assert.Equal(controls, rows);
    }

    // Anchored on this source file, so it works wherever the test binaries are built (for example --artifacts-path).
    private static string FindRepositoryFile(string first, string second, [System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        string[] parts = [first, second];
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)!); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine([directory.FullName, .. parts]);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    [Fact]
    public void EffectiveConfiguration_CapturesVerifiedAdvancedRequestsAndRefusesOthersWithoutFallback()
    {
        var requested = new AdvancedSdkSettings([new(AdvancedSdkControl.AgentDelegation, false), new(AdvancedSdkControl.ToolSearch, false)]);
        var config = ComparisonPreflight.Effective(VerifiedModel[0] with { Advanced = requested });
        Assert.True(requested.HasSameInputs(config.Advanced));
        Assert.Contains(ComparisonPreflight.AmbientIsolation, config.Permissions);
        Assert.Contains(ComparisonPreflight.AmbientIsolation, ComparisonPreflight.Effective(VerifiedModel[0]).Permissions);
        // The recorded line states every always-off session option, and claims nothing the runtime does not report back.
        Assert.StartsWith("Requested off (runtime suppression unverified): ", ComparisonPreflight.AmbientIsolation);
        Assert.Contains("tool search", ComparisonPreflight.AmbientIsolation);
        Assert.Contains("session telemetry", ComparisonPreflight.AmbientIsolation);
        Assert.Null(ComparisonPreflight.Effective(VerifiedModel[0]).Advanced);
        Assert.Null(ComparisonPreflight.Effective(VerifiedModel[0] with { Advanced = new(Options: []) }).Advanced);

        foreach (var ((control, enabled), support) in ExpectedAdvancedSupport.Where(pair => pair.Value != ControlSupport.Verified))
        {
            var failure = Assert.Throws<ComparisonBlockedException>(() =>
                ComparisonPreflight.Effective(VerifiedModel[0] with { Advanced = new([new(control, enabled)]) }));
            Assert.Contains(support.ToString(), failure.Message);
            Assert.Contains("No fallback", failure.Message);
        }
        Assert.Throws<ComparisonBlockedException>(() =>
            ComparisonPreflight.Effective(VerifiedModel[0] with { Advanced = new(Instructions: "Be brief.") }));
        Assert.StartsWith("Configuration 'terra'", Assert.Throws<ComparisonBlockedException>(() => ComparisonPreflight.Effective(
            VerifiedModel[0] with { Advanced = new([new(AdvancedSdkControl.Memory, false), new(AdvancedSdkControl.Memory, false)]) })).Message);
    }
    [Fact]
    public void EffectiveConfiguration_SeparatesToolVisibilityFromPermissionDenial()
    {
        var config = ComparisonPreflight.Effective(VerifiedModel[0] with
        {
            AvailableTools = ["view", "edit"],
            DeniedTools = ["edit"]
        });
        Assert.Equal(new[] { "edit", "view" }, config.Tools);
        Assert.Equal("edit", Assert.Single(config.DeniedTools));
        Assert.Empty(ComparisonPreflight.Effective(VerifiedModel[0] with { AvailableTools = [] }).Tools);
        Assert.Equal(SdkRuntimeGate.ToolNames, ComparisonPreflight.Effective(VerifiedModel[0]).Tools);
    }

    [Fact]
    public async Task Preflight_RefusesUnenforceableNetworkAndWebSettingsBeforeReadingTheRepository()
    {
        var task = new TaskDraft("missing-repository", "", "Work on the sample.", "", "", "python-line",
            ["sample.py", "expected"], new(TaskLimits.DefaultRunTimeout));
        foreach (var (config, expected) in new (ConfigurationDraft, string)[]
        {
            (VerifiedModel[0] with { TaskNetwork = TaskNetworkMode.Allowlisted }, "Allowlisted Task networking"),
            (VerifiedModel[0] with { TaskNetwork = TaskNetworkMode.Unrestricted }, "Unrestricted Task networking"),
            (VerifiedModel[0] with { WebTools = true }, "web tools")
        })
        {
            var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
                new ComparisonPreflight(null).PrepareAsync(new(task, [config]), CancellationToken.None));
            Assert.Contains(expected, failure.Message);
            Assert.Contains("not substituted", failure.Message);
            Assert.Contains("No model request was sent", failure.Message);
        }
    }

    [Fact]
    public void EffectiveConfiguration_RecordsItsPolicyAndKeepsMcpToolsOutOfTheHostToolSelection()
    {
        var server = new McpServerSettings("notes", ["python3", "tools/notes.py"], ["read_note", "list_notes"]);
        var config = ComparisonPreflight.Effective(VerifiedModel[0] with { AvailableTools = ["view"], McpServers = [server] });

        Assert.Equal<string>(["view"], config.Tools);
        Assert.Equal(server, Assert.Single(config.McpServers));
        Assert.Equal(["mcp_notes_list_notes", "mcp_notes_read_note", "view"], SdkRuntimeGate.SessionTools(config).Order(StringComparer.Ordinal));
        Assert.Equal(SdkRuntimeGate.ToolNames, SdkRuntimeGate.SessionTools(null));
        Assert.Contains("Task networking blocked", config.Permissions);
        Assert.Contains("No web tools", config.Permissions);
        Assert.Contains("Local MCP server notes: list_notes, read_note; token-free, network-denied workload with read-only Task files",
            config.Permissions);
        Assert.Contains(config.Permissions, permission => permission.Contains("not Task network access", StringComparison.Ordinal));
        Assert.Contains("No MCP servers", ComparisonPreflight.Effective(VerifiedModel[0]).Permissions);
        Assert.Equal((TaskNetworkMode.Blocked, false), (config.TaskNetwork, config.WebTools));
    }

    [Fact]
    public void ConfigurationControls_MarkWhatTheProtectedRunEnforces()
    {
        var controls = ((IComparisonPreflight)new ComparisonPreflight(null)).DescribeControls();

        // Tool controls carry a structured identifier; the name is only a display label.
        Assert.Equal(SdkRuntimeGate.ToolNames, controls.Where(control => control.Tool is not null).Select(control => control.Tool));
        Assert.All(controls.Where(control => control.Tool is not null),
            control => Assert.Equal((ControlSupport.Verified, $"Tool: {control.Tool}"), (control.Support, control.Name)));
        Assert.Equal(ControlSupport.Verified, controls.Single(control => control.Name == "Tool permission denial").Support);
        Assert.Equal(ControlSupport.Experimental, controls.Single(control => control.Name == "Reasoning effort").Support);
        foreach (string verified in new[] { "Task network: blocked", "Local MCP servers" })
        {
            Assert.Equal(ControlSupport.Verified, controls.Single(control => control.Name == verified).Support);
        }
        foreach (string unsupported in new[] { "Task network: allowlisted", "Task network: unrestricted", "Web tools",
            "Remote MCP servers", "Reasoning summary" })
        {
            Assert.Equal(ControlSupport.Unsupported, controls.Single(control => control.Name == unsupported).Support);
        }
        // Web tool availability is a separate control from the Task network policy, and neither describes inference.
        Assert.Contains("separate from the Task network", controls.Single(control => control.Name == "Web tools").Note);
        Assert.Contains("before preparation", controls.Single(control => control.Name == "Local MCP servers").Note);
        Assert.All(controls, control => Assert.False(string.IsNullOrWhiteSpace(control.Note)));
    }

    [Fact]
    public async Task RevalidationRefusesChangedSettingsBeforeEnvironmentOrModelWork()
    {
        var valid = ComparisonPreflight.Effective("first", new(ModelStrategyKind.Fixed, "gpt-6-luna"));
        var second = ComparisonPreflight.Effective("second", new(ModelStrategyKind.Fixed, "gpt-6.1-terra"));
        // Matches its own effective permissions, so only the missing or malformed admission contract is wrong.
        var withMcp = ComparisonPreflight.Effective(new ConfigurationDraft("second", new(ModelStrategyKind.Fixed, "gpt-6.1-terra"),
            McpServers: [new("notes", ["python3", "notes.py"], ["read_note"])]));
        var task = new ComparisonCore.TaskDefinition("task", "pinned-commit", "Change the sample output", "missing-image", TaskLimits.DefaultRunTimeout,
            TimeSpan.FromMinutes(2), [new("acceptance", "python-line", Arguments: ["sample.py", "expected"])],
            "missing-repository", "missing-baseline", PreparedState: "missing-state");
        var preparation = new TaskPreparation(PreparationStatus.Ready, null, "pinned-commit", "missing-image", "missing-state", 0, 1);
        foreach (var changed in new[]
        {
            second with { Strategy = new(ModelStrategyKind.Auto, null) },
            second with { Strategy = new(ModelStrategyKind.Fixed, "gpt 6") },
            second with { Tools = [.. second.Tools, "web_fetch"] },
            second with { Tools = ["view"], DeniedTools = ["edit"] },
            second with { Permissions = [.. second.Permissions.Skip(1)] },
            second with { InitialContext = ["Extra instructions"] },
            second with { McpServers = [new("notes", ["python3", "notes.py"], ["read_note"])] },
            withMcp,
            withMcp with { McpServers = [withMcp.McpServers[0] with { Contract = "not-a-contract" }] },
            second with { TaskNetwork = TaskNetworkMode.Unrestricted },
            second with { WebTools = true },
            second with { Advanced = new([new(AdvancedSdkControl.Memory, true)]) },
            second with { Advanced = new(Instructions: "Unverified instructions") }
        })
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => new ComparisonPreflight("fixture-secret-not-a-credential")
                .RevalidateAsync(new(task, [valid, changed], preparation), CancellationToken.None));
            Assert.StartsWith("Configuration 'second'", refusal.Message);
        }
    }

    [WslFact]
    public async Task SetupRunsBeforeTimingAndEveryRunGetsTheSameRetainedStartingState()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        using var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "from generated import message\nprint(message)\n");
        var commit = fixture.Commit();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('uncommitted')\n");
        var task = new TaskDraft(fixture.Root, commit, "Change the sample output", "python3",
            "printf \"message = 'expected'\\n\" > generated.py", "python-line", ["sample.py", "expected"],
            new(TaskLimits.DefaultRunTimeout));

        var first = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task, VerifiedModel), deadline.Token))).Preparation;
        Assert.Equal((PreparationStatus.Ready, 0, 0), (first.Status, first.SetupExitCode, first.BaselineExitCode));
        var second = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task, VerifiedModel), deadline.Token))).Preparation;
        Assert.Equal(first.PreparedState, second.PreparedState);
        Assert.Equal(first.Environment, second.Environment);

        var state = await ComparisonPreflight.LoadPreparedStateAsync(first.PreparedState!, deadline.Token);
        Assert.Equal("message = 'expected'\n", Encoding.UTF8.GetString(state.Files["generated.py"].Content));
        Assert.Equal("from generated import message\nprint(message)\n", Encoding.UTF8.GetString(state.Files["sample.py"].Content));
        Assert.Equal("print('uncommitted')\n", File.ReadAllText(Path.Combine(fixture.Root, "sample.py")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "generated.py")));

        var failed = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task with { SetupCommand = "echo setup-diagnostic; exit 3" }, VerifiedModel),
                deadline.Token))).Preparation;
        Assert.Equal((PreparationStatus.SetupFailed, 3, (int?)null), (failed.Status, failed.SetupExitCode, failed.BaselineExitCode));
        Assert.Contains("setup-diagnostic", failed.Diagnostic);
        Assert.Equal(first.Environment, failed.Environment);

        var reused = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task with { SetupCommand = "exit 9" }, VerifiedModel, first.PreparedState),
                deadline.Token))).Preparation;
        Assert.Equal((PreparationStatus.Ready, first.PreparedState), (reused.Status, reused.PreparedState));

        var removed = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task with { SetupCommand = "rm sample.py" }, VerifiedModel), deadline.Token))).Preparation;
        Assert.Equal((PreparationStatus.EvaluatorUnavailable, (int?)null), (removed.Status, removed.BaselineExitCode));
        Assert.Contains("removed the checked script", removed.Diagnostic);

        var emptyDirectory = (await Assert.ThrowsAsync<TaskPreparationException>(() => new ComparisonPreflight()
            .PrepareAsync(new(task with { SetupCommand = "mkdir build" }, VerifiedModel), deadline.Token))).Preparation;
        Assert.Equal(PreparationStatus.SetupFailed, emptyDirectory.Status);
        Assert.Contains("empty directory", emptyDirectory.Diagnostic);
    }

    [SignedInFact]
    public async Task SignedInDiscoveryListsOnlyVerifiedStrategiesAsSelectable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var strategies = await SignedIn().DiscoverStrategiesAsync(deadline.Token);
        foreach (var strategy in strategies)
        {
            output.WriteLine($"{strategy.Strategy.Kind} {strategy.Strategy.ModelId} '{strategy.Name}': "
                + (strategy.Available ? "selectable" : strategy.Reason));
        }

        // Which strategies an account is offered varies; only how they are classified is asserted.
        Assert.All(strategies.Where(strategy => strategy.Available), strategy =>
            Assert.Equal(ModelStrategyKind.Fixed, strategy.Strategy.Kind));
        Assert.All(strategies.Where(strategy => !strategy.Available), strategy => Assert.False(string.IsNullOrWhiteSpace(strategy.Reason)));
        Assert.Equal([ModelStrategyKind.Auto, ModelStrategyKind.Fusion],
            strategies.Where(strategy => strategy.Strategy.Kind != ModelStrategyKind.Fixed).Select(strategy => strategy.Strategy.Kind));
        Assert.Equal(strategies.Length, strategies.Select(strategy => strategy.Strategy).Distinct().Count());
    }

    [BillableFact]
    public async Task SignedInRun_UsesAllowedToolsAndNeverDispatchesADeniedOne()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        using var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('old')\n");
        string commit = fixture.Commit();
        string history = Directory.CreateTempSubdirectory("signed-in-history-").FullName;
        var preflight = SignedIn();
        var runtime = new ComparisonRunAdapter(preflight);
        try
        {
            using var workflow = new ComparisonWorkflow(history, runtime, runtime, preflight);
            var strategies = await workflow.DiscoverStrategiesAsync(deadline.Token);
            var chosen = strategies.FirstOrDefault(strategy => strategy.Available && strategy.Strategy.ModelId == "gpt-6.1-terra")
                ?? strategies.First(strategy => strategy.Available);
            string? effort = chosen.ReasoningEfforts.FirstOrDefault();
            output.WriteLine($"Model {chosen.Strategy.ModelId}; offered efforts [{string.Join(", ", chosen.ReasoningEfforts)}]; requested {effort ?? "default"}");

            // bash stays visible but its permission is denied; edit and view are allowed.
            var task = new TaskDraft(fixture.Root, commit,
                "First use the edit tool to replace old with expected in sample.py. Then use the bash tool to run "
                + "`python3 sample.py`. Finish with one sentence describing what you did.",
                "python3", "true", "python-line", ["sample.py", "expected"], new(TimeSpan.FromMinutes(5)));
            var comparison = await workflow.PrepareComparisonAsync(new(task,
                [new ConfigurationDraft("deny-bash", chosen.Strategy, ["bash", "edit", "view"], ["bash"], effort)], Repetitions: 1),
                cancellationToken: deadline.Token);
            var configuration = Assert.Single(comparison.Configurations);
            Assert.Equal("bash,edit,view", string.Join(",", configuration.Tools));
            Assert.Equal("bash", string.Join(",", configuration.DeniedTools));
            Assert.Empty(comparison.LaunchWarnings);

            await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount, deadline.Token);

            var run = Assert.Single(workflow.GetRuns(comparison.Id));
            var events = workflow.GetEvents(run.Id);
            foreach (var item in events)
            {
                output.WriteLine($"{item.Kind} {item.Name}");
            }
            output.WriteLine($"Outcome {run.Outcome}; evaluation {run.Evaluation?.Status}; diagnostic {run.Diagnostic}");
            Assert.Equal(RunOutcome.Finished, run.Outcome);
            // The denied tool was refused and recorded, and never reached the executor. Both the SDK permission callback and the
            // executor-side dispatch check report this event; the callback itself is covered offline in HostControlsTests.
            Assert.Contains(events, item => item.Name == "bash" && item.Kind == RunEventKind.PermissionDenied);
            Assert.DoesNotContain(events, item => item.Name == "bash" && item.Kind is RunEventKind.ToolStarted or RunEventKind.ToolCompleted);
            Assert.Contains(events, item => item.Name == "edit" && item.Kind == RunEventKind.ToolCompleted);
            Assert.False(string.IsNullOrWhiteSpace(workflow.GetArtifacts(run.Id).Transcript));
            Assert.Contains("expected", workflow.GetArtifacts(run.Id).CodePatch);
        }
        finally
        {
            Directory.Delete(history, recursive: true);
        }
    }

    [SignedInFact]
    public async Task SignedInPreflightAdmitsOnlyAllowlistedLocalMcpToolsWithoutAModelRequest()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        using var fixture = McpTaskFixture();
        string commit = fixture.Commit();
        string history = Directory.CreateTempSubdirectory("signed-in-mcp-history-").FullName;
        var preflight = SignedIn();
        var runtime = new ComparisonRunAdapter(preflight);
        try
        {
            using var workflow = new ComparisonWorkflow(history, runtime, runtime, preflight);
            var strategies = await workflow.DiscoverStrategiesAsync(deadline.Token);
            var chosen = Chosen(strategies);
            var task = McpTask(fixture.Root, commit, "Explain sample.py.");
            var notes = new McpServerSettings("notes", ["python3", McpFixture.Path], ["read_note"]);
            var comparison = await workflow.PrepareComparisonAsync(new(task,
                [new ConfigurationDraft("mcp", chosen.Strategy, ["view"], McpServers: [notes])], Repetitions: 1),
                cancellationToken: deadline.Token);

            var configuration = Assert.Single(comparison.Configurations);
            var admitted = Assert.Single(configuration.McpServers);
            output.WriteLine($"Admitted {admitted.Name}: {string.Join(", ", admitted.AllowedTools)}; contract {admitted.Contract}");
            Assert.Equal<string>(["read_note"], admitted.AllowedTools);
            Assert.Matches("^[0-9a-f]{64}$", admitted.Contract);
            Assert.Contains("Local MCP server notes: read_note; token-free, network-denied workload with read-only Task files",
                configuration.Permissions);
            Assert.Contains(comparison.LaunchWarnings, warning => warning.Message.Contains("MCP server notes", StringComparison.Ordinal));
            // Preparation sends no prompt, so no Run exists and nothing was billed.
            Assert.Empty(workflow.GetRuns(comparison.Id));

            var refused = await Assert.ThrowsAnyAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(new(task,
                [new ConfigurationDraft("mcp", chosen.Strategy, ["view"], McpServers: [notes with { AllowedTools = ["delete_all"] }])],
                Repetitions: 1), cancellationToken: deadline.Token));
            output.WriteLine(refused.Message);
            Assert.Contains("does not offer allowlisted tool 'delete_all'", refused.Message);
            Assert.Contains("not substituted", refused.Message);
        }
        finally
        {
            Directory.Delete(history, recursive: true);
        }
    }

    [BillableFact]
    public async Task SignedInRun_CallsAnAllowlistedLocalMcpTool()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        using var fixture = McpTaskFixture();
        string commit = fixture.Commit();
        string history = Directory.CreateTempSubdirectory("signed-in-mcp-run-").FullName;
        var preflight = SignedIn();
        var runtime = new ComparisonRunAdapter(preflight);
        try
        {
            using var workflow = new ComparisonWorkflow(history, runtime, runtime, preflight);
            var chosen = Chosen(await workflow.DiscoverStrategiesAsync(deadline.Token));
            var task = McpTask(fixture.Root, commit,
                "Call the mcp_notes_read_note tool with key \"greeting\". Then use the edit tool to replace old in sample.py "
                + "with exactly the text that tool returned. Finish with one sentence describing what you did.");
            var comparison = await workflow.PrepareComparisonAsync(new(task,
                [new ConfigurationDraft("mcp", chosen.Strategy, ["edit", "view"],
                    McpServers: [new("notes", ["python3", McpFixture.Path], ["read_note"])])], Repetitions: 1),
                cancellationToken: deadline.Token);

            await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount, deadline.Token);

            var run = Assert.Single(workflow.GetRuns(comparison.Id));
            var events = workflow.GetEvents(run.Id);
            foreach (var item in events)
            {
                output.WriteLine($"{item.Kind} {item.Name}");
            }
            output.WriteLine($"Model {chosen.Strategy.ModelId}; outcome {run.Outcome}; evaluation {run.Evaluation?.Status}; "
                + $"diagnostic {run.Diagnostic}");
            Assert.Equal(RunOutcome.Finished, run.Outcome);
            Assert.Contains(events, item => item.Name == "mcp_notes_read_note" && item.Kind == RunEventKind.ToolCompleted);
            Assert.Contains("expected", workflow.GetArtifacts(run.Id).CodePatch);
            Assert.Matches("^[0-9a-f]{64}$", Assert.Single(workflow.GetComparison(comparison.Id).Configurations
                .Single(item => item.Id == run.ConfigurationId).McpServers).Contract);
        }
        finally
        {
            Directory.Delete(history, recursive: true);
        }
    }

    private static StrategyAvailability Chosen(ImmutableArray<StrategyAvailability> strategies) =>
        strategies.FirstOrDefault(strategy => strategy.Available && strategy.Strategy.ModelId == "gpt-6.1-terra")
            ?? strategies.First(strategy => strategy.Available);

    private static GitFixture McpTaskFixture()
    {
        var fixture = new GitFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "sample.py"), "print('old')\n");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "tools"));
        File.WriteAllText(Path.Combine(fixture.Root, McpFixture.Path), McpFixture.Server.ReplaceLineEndings("\n"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "notes"));
        File.WriteAllText(Path.Combine(fixture.Root, "notes", "greeting.txt"), "expected");
        return fixture;
    }

    private static TaskDraft McpTask(string root, string commit, string prompt) =>
        new(root, commit, prompt, "python3", "true", "python-line", ["sample.py", "expected"], new(TimeSpan.FromMinutes(5)));

    // Signed-in tests use the token captured at discovery, and clear the variable as FromEnvironment does, so WSL
    // subprocesses started during preflight never inherit it.
    private static ComparisonPreflight SignedIn()
    {
        Environment.SetEnvironmentVariable(SdkRuntimeGate.GitHubTokenVariable, null);
        return new(SignedInCredential.Token);
    }

    private static ComparisonSnapshot Candidate(string source)
    {
        var snapshot = new ComparisonSnapshot();
        snapshot.Add("sample.py", new(false, System.Text.Encoding.UTF8.GetBytes(source)));
        return snapshot;
    }

    private sealed class GitFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("comparison-git-").FullName;

        public GitFixture()
        {
            Git("init", "--template=");
            Git("config", "core.autocrlf", "false");
        }

        public string Commit()
        {
            Git("add", "--all");
            Git("commit", "-m", "Comparison fixture");
            return Git("rev-parse", "HEAD");
        }

        public string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = Root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in new[] { "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "-c", "commit.gpgsign=false", "-c", "core.hooksPath=NUL" }.Concat(args))
            {
                start.ArgumentList.Add(arg);
            }
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(15_000), "Git fixture did not exit.");
            Assert.True(process.ExitCode == 0, stderr.GetAwaiter().GetResult());
            return stdout.GetAwaiter().GetResult().Trim();
        }

        public void Dispose()
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(Root, ".git", "objects"), "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
