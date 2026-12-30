using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

/// <summary>Runs only as the child process that <see cref="RunRecoveryTests"/> starts and abandons.</summary>
public sealed class RecoveryChildFactAttribute : FactAttribute
{
    public RecoveryChildFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RunRecoveryTests.ChildVariable) is null)
        {
            Skip = "Started only by RolesLeftByAnExitedProcessAreRecoveredByTheNextOne.";
        }
    }
}

/// <summary>Stops and recovers real MXC WSLc executors, next to an unrelated control container that must keep working.</summary>
public sealed class RunRecoveryTests(ITestOutputHelper output) : IDisposable
{
    public const string ChildVariable = "COMPAREMODELS_RECOVERY_CHILD";

    private readonly string _root = Directory.CreateTempSubdirectory("icr-recovery-").FullName;

    public void Dispose()
    {
        // A marker left by a failed test still names resources to release; keep it rather than erase that identity.
        if (Directory.GetFiles(_root).Length != 0
            && RunLedger.RecoverLeftovers(_root, RunLedger.ReleaseRecorded, RunLedger.IsOwnerAlive) is { } leftover)
        {
            output.WriteLine($"Cleanup unverified; kept {Path.Combine(_root, leftover)}.");
            return;
        }
        Directory.Delete(_root, recursive: true);
    }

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
        using var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token, ledger: ledger);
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

    [WslFact]
    public async Task SetupFailureAfterProvisioningReleasesTheIdentifiedExecutor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await ImageAsync(token);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);

        await Assert.ThrowsAsync<InvalidOperationException>(() => MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token,
            workspaceOwner: "nosuch:nosuch", ledger: ledger));

        Assert.True(ledger.Close());
        Assert.False(File.Exists(Path.Combine(_root, ledger.RunId)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, cancelled.Token, ledger: ledger));
        Assert.True(ledger.Close());
    }

    [WslFact]
    public async Task CancellingDuringProvisioningReleasesTheLateContainer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await ImageAsync(token);
        var before = WslcInventory.Containers();
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);
        string marker = Path.Combine(_root, ledger.RunId);
        using var cancel = new CancellationTokenSource();
        var cancelOnStart = Task.Run(async () =>
        {
            while (!File.Exists(marker))
            {
                await Task.Delay(10, token);
            }
            cancel.Cancel();
        }, token);

        var stopped = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, cancel.Token, ledger: ledger));
        output.WriteLine($"Provisioning stopped waiting after {stopped.Elapsed}.");
        await cancelOnStart;
        while (!ledger.Close())
        {
            await Task.Delay(500, token);
        }
        output.WriteLine($"Late container released after {stopped.Elapsed}.");
        Assert.False(File.Exists(marker));
        Assert.Empty(WslcInventory.Containers().Except(before));
    }

    [WslFact]
    public async Task AgentSessionIsListedWhileRunningAndAbsentAfterRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await SdkRuntimeGate.PrepareImageAsync(Path.Combine(_root, "image"), token);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);
        string session = $"{ledger.RunId}-agent";
        await using (await MxcAgent.StartAsync(image, MxcRoles.DeniedNetwork, session, Path.Combine(_root, "storage"),
            [Guid.NewGuid().ToString("N")], TimeSpan.FromMinutes(5), token, ledger: ledger))
        {
            Assert.False(WslcInventory.SessionAbsent(session));
        }
        Assert.True(WslcInventory.SessionAbsent(session));
        Assert.True(ledger.Close());
    }

    [WslFact]
    public async Task AgentWhoseSpawnFailsIsReleasedOnceItsSessionIsAbsent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var image = await SdkRuntimeGate.PrepareImageAsync(Path.Combine(_root, "image"), timeout.Token);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(_root, "evidence"), _root);
        string session = $"{ledger.RunId}-agent";
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MxcAgent.StartAsync(image, MxcRoles.DeniedNetwork, session,
            Path.Combine(_root, "storage"), [Guid.NewGuid().ToString("N")], TimeSpan.FromMinutes(5), cancelled.Token, ledger: ledger));

        Assert.True(WslcInventory.SessionAbsent(session));
        Assert.True(ledger.Close());
    }

    [WslFact]
    public async Task RolesLeftByAnExitedProcessAreRecoveredByTheNextOne()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        using var control = await MxcExecutor.ProvisionAsync(await ImageAsync(token), MxcRoles.DeniedNetwork, token);
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "test", typeof(RunRecoveryTests).Assembly.Location, "--filter",
                $"FullyQualifiedName~{nameof(RecoveryChildExitsWithoutReleasingItsRoles)}" },
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            Environment = { [ChildVariable] = _root }
        };
        using (var child = Process.Start(start)!)
        {
            var stdout = child.StandardOutput.ReadToEndAsync(token);
            var stderr = child.StandardError.ReadToEndAsync(token);
            try
            {
                await child.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            output.WriteLine(await stdout + await stderr);
        }
        var roles = File.ReadAllLines(Path.Combine(_root, "child", "roles.txt"));
        string container = roles[0], session = roles[1];
        string marker = Assert.Single(Directory.GetFiles(_root, "cm5-*"));
        output.WriteLine(File.ReadAllText(marker));
        Assert.False(WslcInventory.ContainerAbsent(container));
        output.WriteLine($"Agent session listed after its creator exited: {!WslcInventory.SessionAbsent(session)}");

        Assert.Null(RunLedger.RecoverLeftovers(_root, RunLedger.ReleaseRecorded, RunLedger.IsOwnerAlive));

        Assert.False(File.Exists(marker));
        Assert.True(WslcInventory.ContainerAbsent(container));
        Assert.True(WslcInventory.SessionAbsent(session));
        Assert.Equal("ok", (await control.ProbeAsync("echo ok", token)).Output.Trim());
    }

    [RecoveryChildFact]
    public async Task RecoveryChildExitsWithoutReleasingItsRoles()
    {
        string root = Environment.GetEnvironmentVariable(ChildVariable)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(root, "evidence"), root);
        var executor = await MxcExecutor.ProvisionAsync(await ImageAsync(token), MxcRoles.DeniedNetwork, token, ledger: ledger);
        string session = $"{ledger.RunId}-agent";
        await MxcAgent.StartAsync(await SdkRuntimeGate.PrepareImageAsync(Path.Combine(root, "image"), token),
            MxcRoles.DeniedNetwork, session, Path.Combine(root, "storage"), [Guid.NewGuid().ToString("N")],
            TimeSpan.FromMinutes(10), token, ledger: ledger);
        Directory.CreateDirectory(Path.Combine(root, "child"));
        File.WriteAllLines(Path.Combine(root, "child", "roles.txt"), [executor.Container!, session]);
        // Ends like a crashed app: no role is released and the marker stays behind.
        Environment.Exit(0);
    }
}
