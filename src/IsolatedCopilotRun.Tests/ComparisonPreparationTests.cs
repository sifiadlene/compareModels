using System.Diagnostics;
using ComparisonCore;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class ComparisonPreparationTests(ITestOutputHelper output)
{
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
        Assert.Equal("", ComparisonPatch.Create(candidate, candidate));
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
            @@ -1,1 +1,1 @@
            -print('baseline')
            +print('expected')
            """.ReplaceLineEndings("\n") + "\n", ComparisonPatch.Create(baseline, candidate));

        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);
        var image = new PreparedImage("must-not-provision", "unused", "unused", "unused");
        var report = await ProtectedLineEvaluation.EvaluateAsync(image, candidate, baseline.GetIdentity(), check, CancellationToken.None);
        Assert.Null(report.ExitCode);
        Assert.Contains("identity", report.Diagnostic);

        candidate.Add("binary", new(false, [0]));
        Assert.Throws<InvalidDataException>(() => ComparisonPatch.Create(baseline, candidate));
    }

    [WslFact]
    public async Task ProtectedCheckUsesFrozenExpectationInsteadOfCandidateReport()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        var check = new AcceptanceCheck("fixture", "python-line", Arguments: ["sample.py", "expected"]);

        var baseline = Candidate("print('baseline')\n");
        baseline.Add("reports/junit.xml", new(false, "<testsuite><testcase name='forged-pass'/></testsuite>"u8.ToArray()));
        var failed = await ProtectedLineEvaluation.EvaluateAsync(image, baseline, baseline.GetIdentity(), check, token);
        Assert.Equal(1, failed.ExitCode);
        Assert.Null(failed.JUnitXml);

        ComparisonSnapshot candidate;
        using (var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token))
        {
            await executor.SeedArchiveAsync(baseline.ToArchive(), token, asWorkload: true);
            var edit = await executor.RunToolAsync(["/bin/sh", "-c", "printf \"%s\\n\" \"print('expected')\" > sample.py"],
                null, TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, edit.ExitCode);
            await executor.KillWorkloadAsync();
            candidate = await ComparisonSnapshot.FromArchiveAsync(
                await executor.CaptureAsync(token, ComparisonSnapshot.MaxTarSize), token);
        }
        Assert.Contains("+print('expected')", ComparisonPatch.Create(baseline, candidate), StringComparison.Ordinal);
        var staged = await ComparisonSnapshot.FromArchiveAsync(candidate.ToArchive(), token);
        var passed = await ProtectedLineEvaluation.EvaluateAsync(image, staged, candidate.GetIdentity(), check, token);
        Assert.Equal(0, passed.ExitCode);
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
        var draft = new SingleRunDraft(fixture.Root, commit, "Change the sample output",
            ComparisonPreflight.ImageIdentity(image), "python-line", ["sample.py", "expected"], ComparisonPreflight.ModelId);

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(
            () => new ComparisonPreflight().PrepareAsync(draft, deadline.Token));
        Assert.Contains("Local prerequisites and baseline check verified.", refusal.Message);
        Assert.Contains("No model request was sent.", refusal.Message);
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
