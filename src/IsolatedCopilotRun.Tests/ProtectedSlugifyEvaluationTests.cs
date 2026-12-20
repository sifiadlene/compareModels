using WslContainerFeasibility;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class ProtectedSlugifyEvaluationTests(ITestOutputHelper output)
{
    [WslFact]
    public async Task ScoresTheCandidateWithoutUsingItsChecks()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory("icr-slugify-").FullName;
        try
        {
            var image = await RunImages.PrepareTaskImageAsync("python3", "comparemodels-slugify-evaluation",
                output.WriteLine, token, root);
            var correct = await EvaluateAsync("correct", """
                import re, sys, unicodedata
                print("loading slugify")
                def slugify(text):
                    print("normalizing input", file=sys.stderr)
                    folded = unicodedata.normalize("NFKD", text).encode("ascii", "ignore").decode("ascii")
                    return re.sub(r"[^a-z0-9]+", "-", folded.lower()).strip("-")
                """);
            Assert.Equal(5, correct.Length);
            Assert.All(correct, check => Assert.Equal(EvaluationOutcome.Passed, check.Outcome));

            var incorrect = await EvaluateAsync("incorrect", "def slugify(text): return ''");
            Assert.Equal(4, incorrect.Count(check => check.Outcome == EvaluationOutcome.Failed));
            Assert.Equal(EvaluationOutcome.Passed, Assert.Single(incorrect, check => check.Name == "empty_result").Outcome);

            string seed = Path.Combine(AppContext.BaseDirectory, "tasks", "slugify", "workspace", "slugify.py");
            var baseline = await EvaluateAsync("baseline", await File.ReadAllTextAsync(seed, token));
            Assert.Equal(5, baseline.Length);
            Assert.All(baseline, check => Assert.Equal(EvaluationOutcome.Failed, check.Outcome));

            async Task<SlugifyCheck[]> EvaluateAsync(string name, string source)
            {
                var paths = new RunPaths(Path.Combine(root, name));
                Directory.CreateDirectory(paths.Workspace);
                string candidate = Path.Combine(paths.Workspace, "slugify.py");
                await File.WriteAllTextAsync(candidate, source, token);
                string checks = Path.Combine(paths.Workspace, "checks");
                Directory.CreateDirectory(checks);
                await File.WriteAllTextAsync(Path.Combine(checks, "cases.json"),
                    """[{"name":"empty_result","input":"!!!","expected":""}]""", token);

                var results = await ProtectedSlugifyEvaluation.EvaluateAsync(paths, image, token);
                Assert.Equal(source, await File.ReadAllTextAsync(candidate, token));
                Assert.Equal(["slugify.py"], Directory.GetFileSystemEntries(paths.Evaluation).Select(Path.GetFileName));
                return results;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
