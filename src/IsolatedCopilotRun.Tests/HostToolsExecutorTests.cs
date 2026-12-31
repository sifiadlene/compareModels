using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

// Concurrent MXC WSLc roles intermittently fail container creation (HRESULT 0x80004005).
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace IsolatedCopilotRun.Tests;

public sealed class WslFactAttribute : FactAttribute
{
    public WslFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COMPAREMODELS_WSL_TESTS") != "1")
        {
            Skip = "Set COMPAREMODELS_WSL_TESTS=1 to run against MXC WSLc.";
        }
    }
}

/// <summary>
/// The credential captured at test discovery: credential-free gate tests clear the variable for the whole test process, so
/// signed-in tests must not read it again when they run.
/// </summary>
internal static class SignedInCredential
{
    public static readonly string? Token = Environment.GetEnvironmentVariable(SdkRuntimeGate.GitHubTokenVariable);
}

/// <summary>Needs WSLc and the user's Copilot credential; it reads the account catalog but sends no model request.</summary>
public sealed class SignedInFactAttribute : FactAttribute
{
    public SignedInFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COMPAREMODELS_WSL_TESTS") != "1"
            || string.IsNullOrEmpty(SignedInCredential.Token))
        {
            Skip = $"Set COMPAREMODELS_WSL_TESTS=1 and {SdkRuntimeGate.GitHubTokenVariable} to read the signed-in account's catalog.";
        }
    }
}

/// <summary>Sends billable inference: needs the signed-in prerequisites and an explicit COMPAREMODELS_BILLABLE_TESTS=1 opt-in.</summary>
public sealed class BillableFactAttribute : FactAttribute
{
    public BillableFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COMPAREMODELS_WSL_TESTS") != "1"
            || string.IsNullOrEmpty(SignedInCredential.Token)
            || Environment.GetEnvironmentVariable("COMPAREMODELS_BILLABLE_TESTS") != "1")
        {
            Skip = $"Set COMPAREMODELS_WSL_TESTS=1, {SdkRuntimeGate.GitHubTokenVariable} and COMPAREMODELS_BILLABLE_TESTS=1 to approve one billable Run.";
        }
    }
}

/// <summary>Calls the host-owned tool entry points against a real token-free executor, without inference.</summary>
public sealed class HostToolsExecutorTests(ITestOutputHelper output)
{
    private const string Canary = "ghu_executorcanary0123";

    [WslFact]
    public async Task Handlers_RunConfinedAsUnprivilegedWorkloadAndRejectEscapesOversizeAndTimeout()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory("icr-executor-").FullName;
        var evidence = new EvidenceStore(Path.Combine(root, "evidence"));
        evidence.AddSecret(Canary);
        string images = Path.Combine(AppContext.BaseDirectory, "images");
        var image = await RunImages.PrepareAsync("executor.Dockerfile",
            [.. new[] { "drop-workload", "check-state", "confine-workspace" }.Select(file => Path.Combine(images, file))],
            "", "comparemodels-task-hosttools", output.WriteLine, token);
        var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token);
        try
        {
            async Task<string> ReadAsync(string path) => (await executor.ProbeAsync("cat \"$1\"", token, $"/workspace/{path}")).Output;
            var tools = HostToolHandlers.ForExecutor(executor, evidence);

            var identity = await tools.BashAsync(
                "grep -E '^(Uid|Gid|CapInh|CapPrm|CapEff|CapBnd|CapAmb|NoNewPrivs):' /proc/self/status; pwd; env; cat /proc/self/mountinfo",
                cancellationToken: token);
            output.WriteLine(identity.Output);
            Assert.Equal("completed", identity.Status);
            Assert.Contains("Uid:\t1000\t1000\t1000\t1000", identity.Output);
            Assert.Contains("Gid:\t1000\t1000\t1000\t1000", identity.Output);
            foreach (string capability in new[] { "CapInh", "CapPrm", "CapEff", "CapBnd", "CapAmb" })
            {
                Assert.Contains($"{capability}:\t0000000000000000", identity.Output);
            }

            Assert.Contains("NoNewPrivs:\t1", identity.Output);
            Assert.Contains("\n/workspace\n", identity.Output);
            Assert.DoesNotContain("TOKEN", identity.Output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("COPILOT", identity.Output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" - virtiofs ", identity.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(" - 9p ", identity.Output, StringComparison.Ordinal);

            var outside = await tools.BashAsync("touch /etc/escape && echo wrote", cancellationToken: token);
            Assert.Equal("failed", outside.Status);
            var owned = await tools.BashAsync(
                "find / \\( -path /proc -o -path /sys -o -path /workspace \\) -prune -o \\( -user 1000 -o -group 1000 \\) -print 2>/dev/null; " +
                "chmod 0700 /home/workload 2>/dev/null && echo CHMOD; touch -c -d 2001-01-01 /home/workload 2>/dev/null && echo TOUCHED; echo checked",
                cancellationToken: token);
            Assert.Equal(new HostToolResult("completed", "checked\n", 0, null), owned);
            var control = await executor.WorkloadProbeAsync("touch /tmp/control /dev/shm/control && echo CONTROL_OK", token);
            Assert.Contains("CONTROL_OK", control.Output);
            var scratch = await tools.BashAsync(
                "ln -s /tmp /workspace/tmp-link; for p in /tmp /var/tmp /dev/shm /home/workload /run/lock /workspace/tmp-link; " +
                "do touch \"$p/escape\" 2>/dev/null && echo \"WROTE $p\"; done; echo checked", cancellationToken: token);
            Assert.Equal(new HostToolResult("completed", "checked\n", 0, null), scratch);
            var filesRead = await executor.RunToolAsync(
                [HostToolHandlers.ConfineWorkspace, "files", "/bin/cat", "/etc/hostname"], null, TimeSpan.FromSeconds(30), token);
            Assert.NotEqual(0, filesRead.ExitCode);
            Assert.Contains("Permission denied", filesRead.Output);
            var inside = await tools.BashAsync("touch /workspace/inside && ln -s /etc /workspace/etc-link", cancellationToken: token);
            Assert.Equal("completed", inside.Status);
            Assert.Equal("", await ReadAsync("inside"));

            Assert.Equal("completed", (await tools.CreateAsync("dir/new.txt", "hello\nworld\n", token)).Status);
            Assert.Equal("hello\nworld\n", await ReadAsync("dir/new.txt"));
            Assert.Equal("path already exists", (await tools.CreateAsync("dir/new.txt", "x", token)).Reason);
            Assert.Equal("hello\nworld\n", (await tools.ViewAsync("dir/new.txt", token)).Output);
            Assert.Contains("new.txt", (await tools.ViewAsync("dir", token)).Output);
            Assert.Equal("completed", (await tools.EditAsync("dir/new.txt", "world", "there", token)).Status);
            Assert.Equal("hello\nthere\n", await ReadAsync("dir/new.txt"));
            Assert.Equal("old_str must occur exactly once", (await tools.EditAsync("dir/new.txt", "absent", "x", token)).Reason);
            Assert.Contains("/workspace/dir/new.txt:2:there", (await tools.GrepAsync("there", cancellationToken: token)).Output);
            Assert.Equal("/workspace/dir/new.txt\n", (await tools.GlobAsync("**/*.txt", cancellationToken: token)).Output);

            Assert.Equal("path outside /workspace", (await tools.ViewAsync("etc-link/passwd", token)).Reason);
            Assert.Equal("path outside /workspace", (await tools.CreateAsync("etc-link/escape", "x", token)).Reason);
            Assert.Equal("path outside /workspace", (await tools.EditAsync("etc-link/hostname", "a", "b", token)).Reason);
            Assert.Equal("path outside /workspace", (await tools.GrepAsync("root", "etc-link", token)).Reason);
            Assert.Equal("", (await tools.GlobAsync("etc-link/*", cancellationToken: token)).Output);
            Assert.Equal("path outside /workspace", (await tools.ViewAsync("../etc/passwd", token)).Reason);

            var oversize = await tools.BashAsync("head -c 70000 /dev/zero | tr '\\0' a", cancellationToken: token);
            Assert.Equal(new HostToolResult("rejected", "", null, "output exceeds 65536 bytes"), oversize);
            var slow = await tools.BashAsync("sleep 60", 2, token);
            Assert.Equal(new HostToolResult("rejected", "", null, "timed out after 2 seconds"), slow);
            Assert.Equal("completed", (await tools.BashAsync("sleep 300 >/dev/null 2>&1 &", cancellationToken: token)).Status);
            var survivors = await executor.ProbeAsync(MxcRoles.CountWorkloadProcesses, token);
            Assert.Equal("0", survivors.Output.Trim());

            Assert.Equal("argument contains a registered secret", (await tools.BashAsync($"echo {Canary}", cancellationToken: token)).Reason);
            Assert.Equal("completed", (await tools.ViewAsync("inside", token)).Status);

            var records = File.ReadAllLines(Path.Combine(evidence.Directory, "tools.jsonl"))
                .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
            Assert.Equal(24, records.Length);
            string[] rejections = records.Where(record => record.GetProperty("status").GetString() == "rejected")
                .Select(record => record.GetProperty("reason").GetString()!).ToArray();
            Assert.Equal(5, rejections.Count(reason => reason == "path outside /workspace"));
            Assert.Contains("output exceeds 65536 bytes", rejections);
            Assert.Contains("timed out after 2 seconds", rejections);
            Assert.Empty(evidence.ScanTree(evidence.Directory));
        }
        finally
        {
            executor.Dispose();
            output.WriteLine("Executor stopped and deprovisioned; a later exec is refused.");
            Directory.Delete(root, recursive: true);
        }
    }
}
