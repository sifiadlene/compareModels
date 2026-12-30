using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

/// <summary>Stops and recovers real MXC WSLc executors, next to an unrelated control container that must keep working.</summary>
public sealed class RunRecoveryTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("icr-recovery-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<PreparedImage> ImageAsync(CancellationToken token)
    {
        string images = Path.Combine(AppContext.BaseDirectory, "images");
        return await RunImages.PrepareAsync("executor.Dockerfile",
            [.. new[] { "drop-workload", "check-state", "confine-workspace" }.Select(file => Path.Combine(images, file))],
            "", "comparemodels-task-hosttools", output.WriteLine, token);
    }

    [WslFact]
    public async Task StoppingARunDuringAToolCallReleasesItsExecutorWithDescendantsAndLeavesOthersRunning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await ImageAsync(token);
        using var control = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);
        var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token, ledger: ledger);
        string container = Assert.IsType<string>(executor.Container);
        using var stop = new CancellationTokenSource();
        var tools = HostToolHandlers.ForExecutor(executor, new EvidenceStore(Path.Combine(_root, "evidence")), stop: stop.Token);

        var call = tools.BashAsync("setsid sleep 300 < /dev/null > /dev/null 2>&1 & sleep 300", 600, token);
        await Task.Delay(TimeSpan.FromSeconds(5), token);
        Assert.False(call.IsCompleted);
        var stopped = Stopwatch.StartNew();
        stop.Cancel();
        var ended = await call.WaitAsync(TimeSpan.FromMinutes(3), token);
        output.WriteLine($"Tool call ended after {stopped.Elapsed}.");
        Assert.Equal("run ended", ended.Reason);

        executor.Dispose();
        output.WriteLine($"Executor released after {stopped.Elapsed}.");
        Assert.True(ledger.Close());
        Assert.True(WslcInventory.ContainerAbsent(container));
        Assert.Equal("ok", (await control.ProbeAsync("echo ok", token)).Output.Trim());
    }

    [WslFact]
    public async Task LeftoverOfAnExitedOwnerReleasesOnlyItsRecordedExecutor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await ImageAsync(token);
        using var control = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);
        using var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token, ledger: ledger);
        string container = Assert.IsType<string>(executor.Container);
        string marker = Path.Combine(_root, ledger.RunId);

        Assert.Equal(ledger.RunId, RunLedger.RecoverLeftovers(_root, RunLedger.ReleaseRecorded, RunLedger.IsOwnerAlive));
        Assert.False(WslcInventory.ContainerAbsent(container));

        using (var exited = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true })!)
        {
            long started = exited.StartTime.ToUniversalTime().Ticks;
            await exited.WaitForExitAsync(token);
            var lines = File.ReadAllLines(marker);
            lines[1] = $"owner {exited.Id} {started}";
            File.WriteAllLines(marker, lines);
        }

        Assert.Null(RunLedger.RecoverLeftovers(_root, RunLedger.ReleaseRecorded, RunLedger.IsOwnerAlive));
        Assert.False(File.Exists(marker));
        Assert.True(File.Exists(Path.Combine(_root, "recovered", ledger.RunId + ".json")));
        Assert.True(WslcInventory.ContainerAbsent(container));
        Assert.Equal("ok", (await control.ProbeAsync("echo ok", token)).Output.Trim());
    }
}
