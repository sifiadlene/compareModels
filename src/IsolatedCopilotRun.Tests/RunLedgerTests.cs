using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class RunLedgerTests : IDisposable
{
    private const string Executor = "executor wslc:0123 0123456789ab";
    private readonly string _root = Directory.CreateTempSubdirectory("icr-ledger-").FullName;
    private readonly List<string> _released = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RunLedger Ledger(string name = "cm5-comparison-a") => new(name, Path.Combine(_root, "evidence"), _root);

    private string? Recover(bool ownerAlive, Func<string, bool>? release = null) => RunLedger.RecoverLeftovers(_root, identity =>
    {
        _released.Add(identity);
        return release?.Invoke(identity) ?? true;
    }, (_, _) => ownerAlive);

    [Fact]
    public void LeftoverOfAnExitedOwnerIsReleasedByItsRecordedIdentityAndRecorded()
    {
        var ledger = Ledger();
        ledger.Start("executor");
        ledger.Identify("executor", Executor);
        ledger.Start("agent", "agent cm5-comparison-a-agent");

        Assert.Null(Recover(ownerAlive: false));

        Assert.Equal([Executor, "agent cm5-comparison-a-agent"], _released);
        Assert.False(File.Exists(Path.Combine(_root, ledger.RunId)));
        var recovered = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "recovered", ledger.RunId + ".json")))!;
        Assert.Equal(Environment.ProcessId, recovered["ownerProcess"]!.GetValue<int>());
        Assert.All(recovered["roles"]!.AsArray(), role => Assert.True(role!["releaseVerified"]!.GetValue<bool>()));
    }

    [Fact]
    public void LeftoverOfALiveOwnerKeepsBlockingWithoutAnyRelease()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);

        Assert.Equal(ledger.RunId, Recover(ownerAlive: true));
        Assert.Empty(_released);
        Assert.True(File.Exists(Path.Combine(_root, ledger.RunId)));
    }

    [Fact]
    public void RoleWithoutARecordedIdentityKeepsBlocking()
    {
        var ledger = Ledger();
        ledger.Start("executor");

        Assert.Equal(ledger.RunId, Recover(ownerAlive: false));
        Assert.Empty(_released);
    }

    [Fact]
    public void UnverifiedReleaseKeepsBlockingAndOtherLeftoversAreStillRecovered()
    {
        Ledger("cm5-comparison-a").Start("executor", Executor);
        // Left by another, exited process.
        File.WriteAllText(Path.Combine(_root, "cm5-comparison-b"),
            "cm-ledger 2\nowner 1 2\nevidence e\nrole agent agent cm5-comparison-b-agent\nend\n");

        Assert.Equal("cm5-comparison-a", Recover(ownerAlive: false, identity => identity != Executor));

        Assert.True(File.Exists(Path.Combine(_root, "cm5-comparison-a")));
        Assert.False(File.Exists(Path.Combine(_root, "cm5-comparison-b")));
        Assert.False(File.Exists(Path.Combine(_root, "recovered", "cm5-comparison-a.json")));
    }

    [Fact]
    public void SecondOwnerCannotClaimRolesWhileAnotherMarkerExists()
    {
        Ledger("cm5-comparison-a").Start("executor");

        var refused = Ledger("cm5-comparison-b");
        Assert.Throws<InvalidOperationException>(() => refused.Start("executor"));
        Assert.False(File.Exists(Path.Combine(_root, "cm5-comparison-b")));
        Assert.True(refused.Close());
    }

    [Fact]
    public async Task ReservationIsPersistedBeforeReleaseAndEndsWhenNoCallIsPending()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);
        string reservation = Path.Combine(_root, ledger.RunId + ".reserved");

        bool reservedDuringRelease = false;

        Assert.Equal(ledger.RunId, Recover(ownerAlive: false, _ =>
        {
            reservedDuringRelease = File.Exists(reservation);
            return false;
        }));

        Assert.True(reservedDuringRelease);
        Assert.Equal([Executor], _released);
        for (int i = 0; i < 50 && File.Exists(reservation); i++)
        {
            await Task.Delay(100);
        }
        Assert.False(File.Exists(reservation));
    }

    [Fact]
    public void ReservationThatCannotBePersistedKeepsBlockingWithoutAnyRelease()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);
        Directory.CreateDirectory(Path.Combine(_root, ledger.RunId + ".reserved"));

        Assert.Equal(ledger.RunId, Recover(ownerAlive: false));
        Assert.Empty(_released);
        Assert.True(File.Exists(Path.Combine(_root, ledger.RunId)));
    }

    [Fact]
    public void ReportThatCannotBeSavedKeepsTheMarkerAndEndsTheReservation()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);
        File.WriteAllText(Path.Combine(_root, "recovered"), "not a directory");

        Assert.ThrowsAny<IOException>(() => Recover(ownerAlive: false));
        Assert.True(File.Exists(Path.Combine(_root, ledger.RunId)));
        Assert.False(File.Exists(Path.Combine(_root, ledger.RunId + ".reserved")));

        File.Delete(Path.Combine(_root, "recovered"));
        Assert.Null(Recover(ownerAlive: false));
        Assert.Equal([Executor, Executor], _released);
    }

    [Fact]
    public void MarkerReplacedBeforeItsOwnerExitedKeepsBlocking()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);

        // The owner records an agent after the snapshot was read, then exits.
        string? leftover = RunLedger.RecoverLeftovers(_root, identity =>
        {
            _released.Add(identity);
            return true;
        }, (_, _) =>
        {
            ledger.Start("agent", "agent cm5-comparison-a-agent");
            return false;
        });

        Assert.Equal(ledger.RunId, leftover);
        Assert.Empty(_released);
        Assert.Contains("agent cm5-comparison-a-agent", File.ReadAllText(Path.Combine(_root, ledger.RunId)));
    }

    [Fact]
    public void ReservationByALiveRecovererKeepsBlocking()
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);
        File.WriteAllText(Path.Combine(_root, ledger.RunId + ".reserved"), "owner 7 8\n");

        Assert.Equal(ledger.RunId, RunLedger.RecoverLeftovers(_root, identity =>
        {
            _released.Add(identity);
            return true;
        }, (pid, ticks) => (pid, ticks) == (7, 8)));
        Assert.Empty(_released);

        Assert.Null(Recover(ownerAlive: false));
        Assert.Equal([Executor], _released);
        Assert.False(File.Exists(Path.Combine(_root, ledger.RunId + ".reserved")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("owner x 8\n")]
    [InlineData("owner 7\n")]
    public void UnreadableReservationKeepsBlocking(string content)
    {
        var ledger = Ledger();
        ledger.Start("executor", Executor);
        File.WriteAllText(Path.Combine(_root, ledger.RunId + ".reserved"), content);

        Assert.Equal(ledger.RunId, Recover(ownerAlive: false));
        Assert.Empty(_released);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cm-ledger 2\nowner 1 2\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nevidence e\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nrole executor executor wslc:1 c\nrole agent agent cm5-x\n")]
    [InlineData("executor\nagent\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nevidence e\nrole agent agent cm5-\nend\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nevidence e\nrole agent agent cm5-torn-agen\nend\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nevidence e\nrole executor executor wslc:1 0123456789ab\n")]
    [InlineData("cm-ledger 2\nowner 1 2\nevidence e\nrole executor executor wslc:1 0123\n")]
    [InlineData("cm-ledger 2\nowner x 2\nevidence e\nrole executor wslc:1 c\n")]
    public void TornOrUnknownMarkerKeepsBlocking(string content)
    {
        File.WriteAllText(Path.Combine(_root, "cm5-torn"), content);

        Assert.Equal("cm5-torn", Recover(ownerAlive: false));
        Assert.Empty(_released);
    }

    [Fact]
    public void PartialWriteIsIgnored()
    {
        File.WriteAllText(Path.Combine(_root, "cm5-comparison-a.0123.partial"), "role");

        Assert.Null(Recover(ownerAlive: false));
    }

    [Fact]
    public void OwnerIsAliveOnlyWhileTheSameProcessRuns()
    {
        using var self = Process.GetCurrentProcess();
        long started = self.StartTime.ToUniversalTime().Ticks;

        Assert.True(RunLedger.IsOwnerAlive(Environment.ProcessId, started));
        Assert.False(RunLedger.IsOwnerAlive(Environment.ProcessId, started + 1));
        Assert.False(RunLedger.IsOwnerAlive(int.MaxValue, started));
    }
}
