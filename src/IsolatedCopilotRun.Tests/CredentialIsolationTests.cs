using System.Text;
using MxcTaskNetwork;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class CredentialIsolationTests(ITestOutputHelper output)
{
    [WslFact]
    public async Task AgentCredential_NeverReachesTheExecutorOrEvaluation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        Assert.Null(TaskNetworkPolicy.GetUnsupportedReason());
        string root = Directory.CreateTempSubdirectory("icr-credential-").FullName;
        // The connection token is the agent's credential; start-runtime exports it to the runtime's environment.
        string canary = Guid.NewGuid().ToString("N");
        string search = Search(canary);
        var evidence = new EvidenceStore(Path.Combine(root, "evidence"));
        evidence.AddSecret(canary);
        Assert.Throws<SecretLeakException>(() => evidence.Write("leak.txt", $"value {canary}"));

        var agentImage = await SdkRuntimeGate.PrepareImageAsync(Path.Combine(root, "agent"), token);
        var executorImage = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, token);
        var evaluationImage = await RunImages.PrepareTaskImageAsync("python3", "comparemodels-slugify-evaluation",
            output.WriteLine, token, root);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]));
        await using (var agent = await MxcAgent.StartAsync(agentImage, TaskNetworkPolicy.Allowlisted(proxy.ProxyUri),
            $"cm5-test-{Guid.NewGuid():N}", Path.Combine(root, "agent-storage"), [canary], TimeSpan.FromMinutes(10), token,
            probe: search))
        {
            output.WriteLine($"agent (positive control):\n{agent.Diagnostics}");
            Assert.False(agent.Diagnostics.Contains(canary, StringComparison.Ordinal));
            Assert.Matches(@"proc_hits=[1-9]", agent.Diagnostics);

            using (var executor = await MxcExecutor.ProvisionAsync(executorImage, MxcRoles.DeniedNetwork, token))
            {
                AssertAbsent("executor", await executor.ProbeAsync(search, token));
                var tools = HostToolHandlers.ForExecutor(executor, evidence);
                var dump = await tools.BashAsync(
                    "env; for f in /proc/[0-9]*/environ /proc/[0-9]*/cmdline; do tr '\\0' '\\n' < \"$f\"; done 2>/dev/null", 20, token);
                output.WriteLine($"executor tool dump: {dump.Status}, exit={dump.ExitCode}, {dump.Output.Length} chars");
                Assert.Equal("completed", dump.Status);
                Assert.Contains("HOME=/home/workload", dump.Output);
                Assert.False(dump.Output.Contains(canary, StringComparison.Ordinal));
            }

            var paths = new RunPaths(Path.Combine(root, "run"));
            Directory.CreateDirectory(paths.Workspace);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "tasks", "slugify", "workspace", "slugify.py"),
                Path.Combine(paths.Workspace, "slugify.py"));
            bool inspected = false;
            var results = await ProtectedSlugifyEvaluation.EvaluateAsync(paths, evaluationImage, token,
                inspect: async (evaluator, ct) =>
                {
                    AssertAbsent("evaluation", await evaluator.ProbeAsync(search, ct));
                    inspected = true;
                });
            Assert.True(inspected);
            Assert.NotEmpty(results);
        }

        output.WriteLine("Agent workload exited; executor and Evaluation deprovisioned; proxy disposed.");
        Assert.Empty(evidence.ScanTree(evidence.Directory));
        Directory.Delete(root, recursive: true);
    }

    // The canary crosses as base64 inside the script and is matched through a pattern file descriptor, so neither the
    // canary itself nor any probe command line or environment holds it.
    private static string Search(string canary) => $$"""
        c=$(printf %s '{{Convert.ToBase64String(Encoding.UTF8.GetBytes(canary))}}' | base64 -d)
        echo env_hits=$(env | grep -cF -f <(printf '%s\n' "$c"))
        n=0; for f in /proc/[0-9]*/environ /proc/[0-9]*/cmdline; do grep -qaF -f <(printf '%s\n' "$c") "$f" 2>/dev/null && n=$((n+1)); done
        echo proc_hits=$n
        echo fs_hits=$(grep -rlaF -f <(printf '%s\n' "$c") --exclude-dir=proc --exclude-dir=sys --exclude-dir=dev / 2>/dev/null | wc -l)
        """.ReplaceLineEndings("\n");

    private void AssertAbsent(string role, CommandOutput result)
    {
        output.WriteLine($"{role}: exit={result.ExitCode}\n{result.Output}");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("env_hits=0\n", result.Output);
        Assert.Contains("proc_hits=0\n", result.Output);
        Assert.Contains("fs_hits=0\n", result.Output);
    }
}
