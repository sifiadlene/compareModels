using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

public sealed record CommandOutput(int ExitCode, string Output);

/// <summary>MXC 1.3.0 WSLc role hosting shared by the gate, the Run and protected Evaluation.</summary>
public static class MxcRoles
{
    public const int OutputLimit = 64 * 1024;

    /// <summary>Exception data key holding the release diagnostic of a role that failed while starting.</summary>
    public const string ReleaseFailureKey = "compareModels.mxcRelease";
    public const string WorkloadExports = "export PATH=/usr/local/bin:/usr/bin:/bin HOME=/home/workload LANG=C.UTF-8";

    // PID 1 never reaps, so killed workloads remain as zombies (state Z). Zombies run no code, so only live
    // UID 1000 processes count as survivors.
    public const string CountWorkloadProcesses =
        "n=0; for s in /proc/[0-9]*/status; do u=$(awk '/^Uid:/{u=$2} /^State:/{z=$2} END{if(z!=\"Z\") print u}' \"$s\" 2>/dev/null); " +
        "[ \"$u\" = 1000 ] && n=$((n+1)); done; echo $n";

    /// <summary>Denies egress, ingress and host loopback, with no proxy.</summary>
    public static NetworkPolicy DeniedNetwork => new()
    {
        Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
        Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
    };

    /// <summary>Allows direct egress; used only for explicit positive controls.</summary>
    public static NetworkPolicy EgressAllowedNetwork => new()
    {
        Egress = new NetworkEgressPolicy { Default = NetworkAction.Allow },
        Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
    };

    // Every argument is base64 encoded behind a '_' marker, so no argument (including an empty one) depends on how
    // MXC tokenizes the command line.
    private const string Decoder =
        "a=(); for x in \"$@\"; do v=$(printf %s \"${x#_}\" | base64 -d && printf .) || exit 125; a+=(\"${v%.}\"); done; exec \"${a[@]}\"";

    internal static string Command(IEnumerable<string> argv) =>
        $"/bin/bash -c '{Decoder}' mxc " + string.Join(' ', argv.Select(arg => "_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(arg))));

    internal static async Task<string> ReadWslVersionAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Unicode,
            StandardErrorEncoding = Encoding.Unicode,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--version");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start wsl.exe.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The WSL version check timed out.");
        }

        string version = (await output).Trim();
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException($"The WSL version check failed: {(await error).Trim()}");
        }

        return version;
    }
}

/// <summary>
/// App-owned record of MXC roles a command has provisioned. A marker is written before the first role starts and
/// removed only after every role's release is verified, so an unverified release blocks later commands. The marker
/// names its owner process and each role's identity, so a leftover from a process that has exited can be recovered.
/// </summary>
public sealed class RunLedger(string runId, string evidence, string? directory = null)
{
    private const string Format = "cm-ledger 2";
    private readonly Dictionary<string, string> _active = new(StringComparer.Ordinal);
    private readonly string _directory = directory ?? Directory;

    public static string Directory { get; } = Path.Combine(RunPaths.RunsRoot, "active-mxc-roles");

    public string RunId { get; } = runId;

    private string Marker => Path.Combine(_directory, RunId);

    /// <summary>Recovers what it can and returns the first leftover marker that still blocks, or null.</summary>
    public static string? FindLeftover() => RecoverLeftovers(Directory, ReleaseRecorded, IsOwnerAlive);

    /// <summary>Records a role before it is provisioned, with its identity when it is already known.</summary>
    public void Start(string role, string identity = "") => Record(role, identity);

    /// <summary>Records a role and rewrites the marker; a failed write leaves the in-memory record as it was.</summary>
    private void Record(string role, string identity)
    {
        lock (_active)
        {
            bool had = _active.TryGetValue(role, out var previous);
            _active[role] = identity;
            try
            {
                Write();
            }
            catch
            {
                if (had)
                {
                    _active[role] = previous!;
                }
                else
                {
                    _active.Remove(role);
                }
                throw;
            }
        }
    }

    /// <summary>Records the identity of a started role, which recovery needs to release only that resource.</summary>
    public void Identify(string role, string identity) => Record(role, identity);

    /// <summary>Records a role whose release was verified.</summary>
    public void Release(string role)
    {
        lock (_active)
        {
            if (_active.Remove(role) && _active.Count != 0)
            {
                Write();
            }
        }
    }

    private static readonly TimeSpan LateReleaseLimit = TimeSpan.FromMinutes(3);
    private readonly List<Task> _late = [];

    /// <summary>Records a release that finishes after its caller stopped waiting; checks of this ledger wait for it, bounded.</summary>
    internal void Track(Task release)
    {
        lock (_active)
        {
            _late.Add(release);
        }
    }

    private void AwaitLateReleases()
    {
        Task[] late;
        lock (_active)
        {
            late = [.. _late];
        }
        if (late.Length != 0)
        {
            // An unfinished release leaves its role recorded, so the ledger stays blocking.
            Task.WhenAll(late).Wait(LateReleaseLimit);
        }
    }

    internal bool HasUnreleasedRoles
    {
        get
        {
            AwaitLateReleases();
            lock (_active)
            {
                return _active.Count != 0;
            }
        }
    }

    /// <summary>Removes the marker when every started role was released; otherwise keeps it and returns false.</summary>
    public bool Close()
    {
        AwaitLateReleases();
        return CloseNow();
    }

    /// <summary>Close without waiting for late releases; used by a late release itself.</summary>
    internal bool CloseNow()
    {
        lock (_active)
        {
            if (_active.Count != 0)
            {
                return false;
            }

            if (File.Exists(Marker))
            {
                File.Delete(Marker);
            }

            return true;
        }
    }

    private void Write()
    {
        System.IO.Directory.CreateDirectory(_directory);
        using var self = Process.GetCurrentProcess();
        var lines = new List<string>
        {
            Format, $"owner {Environment.ProcessId} {self.StartTime.ToUniversalTime().Ticks}", $"evidence {evidence}"
        };
        lines.AddRange(_active.Select(role => $"role {role.Key} {role.Value}".TrimEnd()));
        lines.Add(End);
        string partial = $"{Marker}.{Guid.NewGuid():N}.partial";
        File.WriteAllText(partial, string.Join('\n', lines) + "\n");
        if (File.Exists(Marker))
        {
            File.Move(partial, Marker, overwrite: true);
            return;
        }
        // The first marker claims ownership: under the recovery lock, no other owner's marker may exist, so two
        // processes that both passed the leftover check cannot provision concurrently.
        using var claim = AcquireRecoveryLock(_directory)
            ?? throw new InvalidOperationException("MXC role recovery is busy; roles were not started.");
        if (System.IO.Directory.EnumerateFiles(_directory, "cm5-*").Any(file => IsMarker(file) && file != Marker))
        {
            File.Delete(partial);
            throw new InvalidOperationException("Another MXC role owner is active; roles were not started.");
        }
        File.Move(partial, Marker, overwrite: true);
    }

    private static bool IsMarker(string path)
    {
        string name = Path.GetFileName(path);
        return !name.EndsWith(".partial", StringComparison.Ordinal) && !name.EndsWith(Reserved, StringComparison.Ordinal);
    }

    /// <summary>
    /// Releases leftover markers whose owner process has exited, touching only each marker's recorded executor container
    /// or agent session. A marker that is unreadable, still owned, or has a role without a recorded identity, or whose
    /// release cannot be verified, stays in place and is returned. Evidence of each recovery is written under
    /// <c>recovered</c> before its marker is removed.
    /// </summary>
    internal static string? RecoverLeftovers(string directory, Func<string, bool> release, Func<int, long, bool> isOwnerAlive)
    {
        if (!System.IO.Directory.Exists(directory))
        {
            return null;
        }
        // A lock file in the shared ledger directory serializes recovery across processes and Windows sessions; the OS
        // releases it when its holder exits.
        using var serial = AcquireRecoveryLock(directory);
        if (serial is null)
        {
            // Another process is recovering or claiming roles and did not finish in time; fail closed.
            throw new TimeoutException("MXC role recovery is busy in another process. Wait and try again.");
        }
        {
            string? blocking = null;
            foreach (string marker in System.IO.Directory.EnumerateFiles(directory, "cm5-*").Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(marker);
                if (name.EndsWith(".partial", StringComparison.Ordinal) || name.EndsWith(Reserved, StringComparison.Ordinal))
                {
                    continue;
                }
                // Another process whose native release of this marker's roles is still running owns it until that ends; a
                // reservation that cannot be read or parsed blocks too.
                if (File.Exists(marker + Reserved)
                    && !(ReadLines(marker + Reserved) is [var reservation] && reservation.Split(' ') is ["owner", var rpid, var rstarted]
                        && int.TryParse(rpid, out int reserver) && long.TryParse(rstarted, out long rticks)
                        && !isOwnerAlive(reserver, rticks)))
                {
                    blocking ??= name;
                    continue;
                }
                if (ReadLines(marker) is not { } lines)
                {
                    blocking ??= name;
                    continue;
                }
                // The end line proves the record is complete, so truncation at a role boundary keeps blocking.
                var roles = lines.Skip(3).SkipLast(1).Select(line => line.Split(' ', 3)).ToArray();
                if (lines.Length < 5 || lines[^1] != End || lines[0] != Format || lines[1].Split(' ') is not ["owner", var pid, var started]
                    || !lines[2].StartsWith("evidence ", StringComparison.Ordinal)
                    || !int.TryParse(pid, out int owner) || !long.TryParse(started, out long ticks)
                    || roles.Length == 0 || roles.Any(role => role is not ["role", _, { Length: > 0 } identity]
                        || !IsCompleteIdentity(name, identity))
                    || isOwnerAlive(owner, ticks)
                    // The owner may have replaced the marker after this snapshot and then exited.
                    || ReadLines(marker) is not { } current || !current.SequenceEqual(lines))
                {
                    blocking ??= name;
                    continue;
                }
                // The reservation is persisted before any release call, so a stalled call stays owned after the lock is
                // released; without it nothing is dispatched.
                try
                {
                    Reserve(marker + Reserved);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    blocking ??= name;
                    continue;
                }
                var released = new JsonArray();
                bool verified = true;
                foreach (var role in roles)
                {
                    bool ok;
                    try
                    {
                        ok = release(role[2]);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or MxcException
                        or System.ComponentModel.Win32Exception or TimeoutException)
                    {
                        ok = false;
                    }
                    released.Add(new JsonObject { ["role"] = role[1], ["identity"] = role[2], ["releaseVerified"] = ok });
                    verified &= ok;
                }
                if (!verified)
                {
                    EndReservationAfter(marker + Reserved, MxcExecutor.PendingStalledCalls() ?? Task.CompletedTask);
                    blocking ??= name;
                    continue;
                }
                // Every release returned, so the reservation ends even when saving the report fails; the marker then
                // stays and a later check retries.
                try
                {
                    string recovered = System.IO.Directory.CreateDirectory(Path.Combine(directory, "recovered")).FullName;
                    string target = Path.Combine(recovered, name + ".json");
                    string partial = $"{target}.{Guid.NewGuid():N}.partial";
                    File.WriteAllText(partial, new JsonObject
                    {
                        ["marker"] = name,
                        ["ownerProcess"] = owner,
                        ["recoveredAt"] = DateTimeOffset.UtcNow,
                        ["roles"] = released
                    }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    File.Move(partial, target, overwrite: true);
                    File.Delete(marker);
                }
                finally
                {
                    File.Delete(marker + Reserved);
                }
            }
            return blocking;
        }
    }

    /// <summary>The exclusive recovery lock, or null when another holder keeps it for longer than the bound.</summary>
    private static FileStream? AcquireRecoveryLock(string directory)
    {
        string path = Path.Combine(directory, "recovery.lock");
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(path) && waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(100);
            }
            catch (IOException) when (File.Exists(path))
            {
                return null;
            }
        }
    }

    private const string Reserved = ".reserved";
    private const string End = "end";

    /// <summary>A torn record is refused: an executor needs its MXC ID and full hex container, an agent its own session name.</summary>
    private static bool IsCompleteIdentity(string marker, string identity) =>
        Regex.IsMatch(identity, @"\Aexecutor wslc:\S+ [0-9a-f]{12,64}\z")
        || Regex.IsMatch(identity, $@"\Aagent {Regex.Escape(marker)}-(agent|token)\z");

    /// <summary>The file's lines, or null when it is missing or cannot be read.</summary>
    private static string[]? ReadLines(string path)
    {
        try
        {
            // Delete sharing lets a live owner replace its marker atomically while this snapshot is read.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var read = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                read.Add(line);
            }
            return [.. read];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Blocks other processes from recovering a marker while this process's release calls for it may run.</summary>
    private static void Reserve(string path)
    {
        using var self = Process.GetCurrentProcess();
        string partial = $"{path}.{Guid.NewGuid():N}.partial";
        File.WriteAllText(partial, $"owner {Environment.ProcessId} {self.StartTime.ToUniversalTime().Ticks}\n");
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>Removes this process's reservation once its pending native calls have returned.</summary>
    private static void EndReservationAfter(string path, Task pending)
    {
        pending.ContinueWith(_ =>
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The reservation ends with this process anyway.
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>True unless the process with this ID is gone or was started at a different time (its ID was reused).</summary>
    internal static bool IsOwnerAlive(int processId, long startTicksUtc)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks == startTicksUtc;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Unknown is treated as alive: an owner that cannot be inspected might still be using its roles.
            return true;
        }
    }

    /// <summary>Releases one recorded role of an exited owner and returns whether its absence is verified.</summary>
    internal static bool ReleaseRecorded(string identity) => identity.Split(' ') switch
    {
        ["executor", var id, var container] when id.StartsWith("wslc:", StringComparison.Ordinal) =>
            MxcExecutor.Release(new ContainerId(id), container).Verified,
        ["agent", var session] when session.StartsWith("cm5-", StringComparison.Ordinal) =>
            WslcInventory.TerminateSession(session) && WslcInventory.SessionAbsent(session),
        _ => false
    };
}

/// <summary>
/// Reads the WSLc inventory through <c>wslc</c> to confirm, independently of MXC's own records, that an app-owned
/// executor container or agent session no longer exists. It never changes a container or session.
/// </summary>
internal static class WslcInventory
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private const string DaemonPrefix = "mxc-wslc-daemon-";

    public static bool SessionAbsent(string name)
    {
        // A released agent's session can be listed for a moment after its workload exits.
        for (int attempt = 0; ; attempt++)
        {
            if (!Sessions().Contains(name))
            {
                return true;
            }
            if (attempt == 10)
            {
                return false;
            }
            Thread.Sleep(1000);
        }
    }

    /// <summary>Terminates a session that is still listed; true when it was absent or termination was accepted.</summary>
    public static bool TerminateSession(string name)
    {
        if (!Sessions().Contains(name))
        {
            return true;
        }
        try
        {
            Wslc("--session", name, "system", "session", "terminate");
        }
        catch (InvalidOperationException) when (!Sessions().Contains(name))
        {
            // It ended on its own meanwhile.
        }
        return true;
    }

    /// <summary>True when no MXC daemon session lists a container whose ID starts with <paramref name="container"/>.</summary>
    public static bool ContainerAbsent(string container)
    {
        if (!Regex.IsMatch(container, @"\A[0-9a-f]{12,64}\z"))
        {
            return false;
        }
        return !Containers().Any(id => id.StartsWith(container, StringComparison.Ordinal));
    }

    /// <summary>The full IDs of every container in every MXC daemon session.</summary>
    public static HashSet<string> Containers()
    {
        var containers = new HashSet<string>(StringComparer.Ordinal);
        foreach (string session in Sessions().Where(name => name.StartsWith(DaemonPrefix, StringComparison.Ordinal)))
        {
            string listed;
            try
            {
                listed = Wslc("--session", session, "list", "--all", "--no-trunc", "--quiet");
            }
            catch (InvalidOperationException) when (!Sessions().Contains(session))
            {
                // The daemon session ended while it was being read, and its containers with it.
                continue;
            }
            foreach (string id in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                containers.Add(Regex.IsMatch(id, @"\A[0-9a-f]{64}\z") ? id
                    : throw new InvalidOperationException("The WSLc container inventory has an unsupported format."));
            }
        }
        return containers;
    }

    /// <summary>Session names; any output other than the known table (which always lists the CLI's own session) is refused.</summary>
    private static HashSet<string> Sessions()
    {
        var lines = Wslc("system", "session", "list")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2 || !Regex.IsMatch(lines[0], @"\AID\s+Creator PID\s+Display Name\z"))
        {
            throw new InvalidOperationException("The WSLc session inventory has an unsupported format.");
        }
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in lines.Skip(1))
        {
            var match = Regex.Match(line, @"\A\d+\s+\d+\s+(\S+)\z");
            sessions.Add(match.Success ? match.Groups[1].Value
                : throw new InvalidOperationException("The WSLc session inventory has an unsupported format."));
        }
        return sessions;
    }

    private static string Wslc(params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(Limit);
        try
        {
            return Task.Run(() => RunImages.WslcAsync(timeout.Token, arguments)).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The WSLc inventory could not be read in time.");
        }
    }
}
/// <summary>
/// A provisioned MXC WSLc container that runs one exec at a time. WSLc allows a single exec in flight per sandbox and
/// <see cref="MxcProcess.Kill"/> does not end an exec, so every exec is bounded inside the guest; an exec that outlives
/// its host deadline or is cancelled marks the sandbox lost, which fails all later work and its cleanup check.
/// </summary>
public sealed class MxcExecutor : IDisposable
{
    public const string Drop = "/opt/sandbox/drop-workload";
    private static readonly TimeSpan HostGrace = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(60);
    private const string ToolScript = MxcRoles.WorkloadExports + "; cd /workspace || exit 125; t=$1; shift; o=$(mktemp) || exit 125; " +
        "timeout -v -s KILL \"$t\" /bin/sh -c 'exec \"$@\" 2>&1' sh " + Drop + " \"$@\" >\"$o\"; rc=$?; " +
        Drop + " /bin/sh -c 'kill -KILL -1 2>/dev/null'; head -c 65537 \"$o\"; rm -f \"$o\"; echo \"cm-rc=$rc\" >&2";

    private readonly SemaphoreSlim _exec = new(1, 1);
    private bool _lost;
    private bool _released;

    private readonly RunLedger? _ledger;
    private readonly string _role;
    private string? _container;

    private MxcExecutor(ContainerId id, RunLedger? ledger, string role) => (Id, _ledger, _role) = (id, ledger, role);

    public ContainerId Id { get; }

    /// <summary>The WSLc container ID (the guest hostname), used to verify release independently of MXC.</summary>
    internal string? Container => _container;

    /// <summary>True once an exec failed or was cancelled, after which MXC may have destroyed the role.</summary>
    internal bool IsLost => _lost;

    /// <summary>
    /// Owns a container whose provisioning finished after its caller stopped waiting: it is identified, released, and the
    /// ledger closed when that leaves no role. Anything unverified keeps the role recorded, so later Runs stay blocked.
    /// </summary>
    private static void ReleaseLate(Task<ContainerId> provisioning, HashSet<string>? before, RunLedger? ledger, string role)
    {
        try
        {
            if (!provisioning.IsCompletedSuccessfully)
            {
                if (before is not null && !WslcInventory.Containers().Except(before).Any())
                {
                    ledger!.Release(role);
                    ledger.CloseNow();
                }
                return;
            }
            ReleaseOwned(new MxcExecutor(provisioning.Result, ledger, role), before, ledger, role);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // The role stays recorded and blocking.
        }
    }

    /// <summary>Identifies an executor nobody waits for anymore when possible, then always releases it.</summary>
    private static void ReleaseOwned(MxcExecutor executor, HashSet<string>? before, RunLedger? ledger, string role)
    {
        try
        {
            if (executor._container is null && before is not null && AddedContainers(before) is [var added])
            {
                executor._container = added;
                ledger!.Identify(role, $"executor {executor.Id.Value} {added}");
            }
        }
        finally
        {
            executor.Dispose();
            ledger?.CloseNow();
        }
    }

    /// <summary>Containers added since <paramref name="before"/>; an unreadable inventory leaves identification to the hostname probe.</summary>
    private static string[] AddedContainers(HashSet<string> before)
    {
        try
        {
            return [.. WslcInventory.Containers().Except(before)];
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException
            or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    /// <summary>Provisions and starts a role, then creates an empty in-guest <c>/workspace</c> owned by <paramref name="workspaceOwner"/>.</summary>
    public static async Task<MxcExecutor> ProvisionAsync(
        PreparedImage image, NetworkPolicy network, CancellationToken cancellationToken, string workspaceOwner = "1000:1000",
        RunLedger? ledger = null, string role = "executor")
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The one container that appears across provisioning is this role's, known before any fallible setup step.
        // The read is bounded and creates nothing, so a cancelled caller stops waiting for it.
        var before = ledger is null ? null
            : await Task.Run(WslcInventory.Containers, CancellationToken.None).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ledger?.Start(role);
        ContainerId provisioned;
        // Provisioning cannot be interrupted, so a caller that stops waiting hands the late container to ReleaseLate.
        var provisioning = Task.Run(() => MxcLifecycle.ProvisionContainer(new WslcProvisionRequest
        {
            Image = image.Tag,
            ImageTarPath = image.TarPath,
            Network = network,
        }).ContainerId, CancellationToken.None);
        try
        {
            // Without a ledger a late container would have no durable owner, so untracked callers wait for it.
            provisioned = await provisioning.WaitAsync(ledger is null ? CancellationToken.None : cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var late = provisioning.ContinueWith(late => ReleaseLate(late, before, ledger, role), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            ledger?.Track(late);
            throw;
        }
        catch (Exception) when (before is not null && !WslcInventory.Containers().Except(before).Any())
        {
            ledger!.Release(role);
            throw;
        }
        var executor = new MxcExecutor(provisioned, ledger, role);
        bool handedOff = false;
        try
        {
            if (before is not null && AddedContainers(before) is [var added])
            {
                executor._container = added;
                ledger!.Identify(role, $"executor {executor.Id.Value} {added}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var starting = Task.Run(() => MxcLifecycle.StartContainer(executor.Id), CancellationToken.None);
            try
            {
                await starting.WaitAsync(ledger is null ? CancellationToken.None : cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Release must not overlap the native start, so it runs once the start returns.
                handedOff = true;
                var late = starting.ContinueWith(_ =>
                {
                    try
                    {
                        ReleaseOwned(executor, before, ledger, role);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException
                        or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        // The role stays recorded and blocking.
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                ledger?.Track(late);
                throw;
            }
            var created = await executor.ProbeAsync(
                $"mkdir /workspace && chown {workspaceOwner} /workspace && chmod 0755 /workspace && cat /etc/hostname",
                cancellationToken);
            if (created.ExitCode != 0)
            {
                throw new InvalidOperationException($"The role workspace could not be created: {created.Output.Trim()}");
            }
            string container = created.Output.Trim();
            if (!Regex.IsMatch(container, @"\A[0-9a-f]{12,64}\z")
                || executor._container is { } known && !known.StartsWith(container, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The role's WSLc container identity could not be read.");
            }
            if (executor._container is null)
            {
                executor._container = container;
                ledger?.Identify(role, $"executor {executor.Id.Value} {container}");
            }

            return executor;
        }
        catch (Exception exception) when (!handedOff)
        {
            try
            {
                // One more cancellation-independent inventory read; without an identity the role keeps blocking.
                try
                {
                    if (executor._container is null && before is not null && AddedContainers(before) is [var late])
                    {
                        executor._container = late;
                        ledger!.Identify(role, $"executor {executor.Id.Value} {late}");
                    }
                }
                catch (Exception identify) when (identify is IOException or UnauthorizedAccessException)
                {
                    // Release still runs; an unverified release keeps the role recorded.
                }
                executor.Dispose();
            }
            catch (InvalidOperationException release)
            {
                // The provisioning failure is reported; the run ledger keeps the unverified release visible.
                exception.Data[MxcRoles.ReleaseFailureKey] = release.Message;
            }

            throw;
        }
    }

    /// <summary>Runs a script as root (exec capabilities) with the workload environment.</summary>
    public Task<CommandOutput> ProbeAsync(string script, CancellationToken cancellationToken, params string[] args) =>
        OutputAsync(["/bin/bash", "-c", $"{MxcRoles.WorkloadExports}; cd /; {script}", "probe", .. args], cancellationToken);

    /// <summary>Runs a script as the unprivileged workload user.</summary>
    public Task<CommandOutput> WorkloadProbeAsync(string script, CancellationToken cancellationToken, params string[] args) =>
        OutputAsync(["/bin/bash", "-c", $"{MxcRoles.WorkloadExports}; cd /; exec \"$@\"", "probe", Drop, "/bin/sh", "-c", script, "sh", .. args],
            cancellationToken);

    /// <summary>
    /// Runs one host-owned tool argv as the workload user from <c>/workspace</c>. The guest enforces the deadline and
    /// kills every workload process afterwards; output from both streams is bounded in bytes.
    /// </summary>
    public Task<ExecutorProcessResult> RunToolAsync(
        IReadOnlyList<string> commandLine, string? standardInput, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunToolAsync(commandLine, standardInput, timeout, cancellationToken, requireUtf8: false);

    internal async Task<ExecutorProcessResult> RunToolAsync(
        IReadOnlyList<string> commandLine, string? standardInput, TimeSpan timeout, CancellationToken cancellationToken, bool requireUtf8)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        var (exitCode, stdout, stderr) = await ExecAsync(["/bin/bash", "-c", ToolScript, "tool", seconds.ToString(), .. commandLine],
            standardInput is null ? null : Encoding.UTF8.GetBytes(standardInput), timeout + HostGrace, cancellationToken);
        string diagnostics = Encoding.UTF8.GetString(stderr);
        if (diagnostics.Contains("timeout: sending signal", StringComparison.Ordinal))
        {
            return new("timeout", null, "");
        }

        if (stdout.Length > MxcRoles.OutputLimit)
        {
            return new("oversize", null, "");
        }

        var status = Regex.Match(diagnostics, @"cm-rc=(\d+)\s*$");
        if (exitCode != 0 || !status.Success)
        {
            throw new InvalidOperationException("The executor tool wrapper did not complete.");
        }

        return requireUtf8 && !System.Text.Unicode.Utf8.IsValid(stdout)
            ? new("invalid-utf8", null, "")
            : new("completed", int.Parse(status.Groups[1].Value), Encoding.UTF8.GetString(stdout));
    }

    public async Task KillWorkloadAsync()
    {
        var survivors = await ProbeAsync($"{Drop} /bin/sh -c 'kill -KILL -1 2>/dev/null; exit 0'; {MxcRoles.CountWorkloadProcesses}",
            CancellationToken.None);
        if (survivors.ExitCode != 0 || survivors.Output.Trim() != "0")
        {
            throw new InvalidOperationException($"Workload processes survived termination: {survivors.Output.Trim()}");
        }
    }

    /// <summary>Copies the regular files under <paramref name="directory"/> into <c>/workspace</c> through exec stdin.</summary>
    public async Task SeedAsync(string directory, CancellationToken cancellationToken, bool asWorkload = true)
    {
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                await using var data = File.OpenRead(file);
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,
                    Path.GetRelativePath(directory, file).Replace('\\', '/')) { DataStream = data, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead },
                    cancellationToken);
            }
        }

        await SeedArchiveAsync(archive.ToArray(), cancellationToken, asWorkload);
    }

    internal async Task SeedArchiveAsync(byte[] archive, CancellationToken cancellationToken, bool asWorkload)
    {
        string extract = "cd /workspace && tar -x --no-same-owner --no-same-permissions -f -";
        string[] argv = asWorkload
            ? ["/bin/bash", "-c", $"{MxcRoles.WorkloadExports}; exec \"$@\"", "seed", Drop, "/bin/sh", "-c", extract]
            : ["/bin/bash", "-c", $"{MxcRoles.WorkloadExports}; {extract} && chmod -R a-w,a+rX /workspace"];
        var (exitCode, stdout, stderr) = await ExecAsync(argv, archive, ProbeLimit, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"The role workspace could not be seeded: {Encoding.UTF8.GetString(stdout)}{Encoding.UTF8.GetString(stderr)}".Trim());
        }
    }

    /// <summary>Returns <c>/workspace</c> as a tar stream produced by the workload user; links stay entries.</summary>
    public async Task<byte[]> CaptureAsync(CancellationToken cancellationToken, int? maxBytes = null)
    {
        string[] args = maxBytes is int limit
            ? ["/bin/bash", "-o", "pipefail", "-c", "/bin/tar -c -f - -C /workspace . 2>/dev/null | head -c \"$1\"",
                "capture", (limit + 1L).ToString(System.Globalization.CultureInfo.InvariantCulture)]
            : ["/bin/tar", "-c", "-f", "-", "-C", "/workspace", "."];
        var (exitCode, stdout, stderr) = await ExecAsync(
            ["/bin/bash", "-c", $"{MxcRoles.WorkloadExports}; exec \"$@\"", "capture", Drop, .. args],
            null, ProbeLimit, cancellationToken);
        if (maxBytes is int bound && stdout.Length > bound)
        {
            throw new InvalidDataException("The captured project exceeds the archive limit.");
        }
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"The role workspace could not be captured: {Encoding.UTF8.GetString(stderr).Trim()}");
        }

        return stdout;
    }

    /// <summary>
    /// Stops and deprovisions the role, then proves it is gone: MXC reports the sandbox as not provisioned and no MXC
    /// WSLc daemon session lists its container. A cancelled exec makes MXC remove the sandbox itself, so a lost role is
    /// verified by the same proof rather than by a successful stop.
    /// </summary>
    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        var release = Release(Id, _container);
        if (!release.Verified)
        {
            throw new InvalidOperationException($"MXC role release is unverified (lost={_lost}, stopped={release.Stopped}, "
                + $"deprovisioned={release.Deprovisioned}, gone={release.Gone}, absent={release.Absent}).");
        }

        _ledger?.Release(_role);
    }

    internal readonly record struct ReleaseResult(bool Stopped, bool Deprovisioned, bool Gone, bool Absent)
    {
        // Stop fails for a container that never started; independent absence after deprovisioning is the proof of release.
        public bool Verified => Deprovisioned && Gone && Absent;
    }

    /// <summary>Releases a provisioned sandbox by its MXC and WSLc identities; every step is bounded.</summary>
    internal static ReleaseResult Release(ContainerId id, string? container)
    {
        bool stopped = Lifecycle(() => MxcLifecycle.StopContainer(id));
        bool deprovisioned = Lifecycle(() => MxcLifecycle.DeprovisionContainer(id));
        bool gone = Bounded(() => MxcLifecycle.RunInContainer(id, new ExecutionRequest("/bin/true"))) == ErrorCode.NotProvisioned;
        bool absent = false;
        if (gone && container is not null)
        {
            try
            {
                absent = WslcInventory.ContainerAbsent(container);
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException
                or System.ComponentModel.Win32Exception)
            {
                absent = false;
            }
        }
        return new(stopped, deprovisioned, gone, absent);
    }

    /// <summary>A lifecycle step succeeds, or MXC reports the sandbox is no longer provisioned; transient errors are retried.</summary>
    private static bool Lifecycle(Action action)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt != 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds(5));
            }
            if (Bounded(action) is ErrorCode.Success or ErrorCode.NotProvisioned)
            {
                return true;
            }
        }
        return false;
    }

    private static readonly Lock StalledGate = new();
    private static readonly List<(Task Call, long Started)> InFlight = [];
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(1);

    /// <summary>A task that ends when every in-flight native call of this process has returned, or null when none is running.</summary>
    internal static Task? PendingStalledCalls()
    {
        lock (StalledGate)
        {
            InFlight.RemoveAll(entry => entry.Call.IsCompleted);
            return InFlight.Count == 0 ? null : Task.WhenAll(InFlight.Select(entry => entry.Call));
        }
    }

    /// <summary>
    /// Runs one MXC call for at most a minute; a stalled call is reported as a backend error. Every call is registered
    /// before it starts, and while any call has outlived its bound, later calls fail at once rather than overlap it.
    /// </summary>
    private static ErrorCode Bounded(Action action)
    {
        Task<ErrorCode> call;
        lock (StalledGate)
        {
            InFlight.RemoveAll(entry => entry.Call.IsCompleted);
            if (InFlight.Any(entry => Stopwatch.GetElapsedTime(entry.Started) >= CallLimit))
            {
                return ErrorCode.BackendError;
            }
            call = Task.Run(() =>
            {
                try
                {
                    action();
                    return ErrorCode.Success;
                }
                catch (MxcException exception)
                {
                    return exception.Code is ErrorCode.Success ? ErrorCode.BackendError : exception.Code;
                }
                catch (Exception exception) when (ComparisonPreflight.IsInfrastructure(exception))
                {
                    return ErrorCode.BackendError;
                }
            });
            InFlight.Add((call, Stopwatch.GetTimestamp()));
        }
        return call.Wait(CallLimit) ? call.Result : ErrorCode.BackendError;
    }

    private async Task<CommandOutput> OutputAsync(IReadOnlyList<string> argv, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, stderr) = await ExecAsync(argv, null, ProbeLimit, cancellationToken);
        return new(exitCode, Encoding.UTF8.GetString(stdout) + Encoding.UTF8.GetString(stderr));
    }

    private async Task<(int ExitCode, byte[] Stdout, byte[] Stderr)> ExecAsync(
        IReadOnlyList<string> argv, byte[]? standardInput, TimeSpan limit, CancellationToken cancellationToken)
    {
        await _exec.WaitAsync(cancellationToken);
        try
        {
            if (_lost || _released)
            {
                throw new InvalidOperationException("The MXC role is no longer usable.");
            }

            try
            {
                using var process = await MxcLifecycle.SpawnInContainerAsync(Id, new ExecutionRequest(MxcRoles.Command(argv)),
                    cancellationToken: cancellationToken);
                var exited = process.WaitForExitWithOutputAsync(CancellationToken.None);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(limit);
                await using (var input = process.StandardInput!)
                {
                    if (standardInput is not null)
                    {
                        try
                        {
                            await input.WriteAsync(standardInput, deadline.Token);
                        }
                        catch (IOException)
                        {
                            // A command that exits before reading stdin closes the pipe; its exit code is the result.
                        }
                    }
                }

                var (result, stdout, stderr) = await exited.WaitAsync(deadline.Token);
                return (result.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _lost = true;
                throw new TimeoutException("An MXC exec outlived its host deadline.");
            }
            catch
            {
                _lost = true;
                throw;
            }
        }
        finally
        {
            _exec.Release();
        }
    }
}

/// <summary>
/// The one-shot agent workload. Its runtime is reached only through the workload's stdio: a loopback listener on the
/// host accepts exactly one connection and relays it, so the agent requests no port mapping or ingress.
/// </summary>
public sealed class MxcAgent : IAsyncDisposable
{
    public const string Drop = "/opt/copilot/drop-workload";
    public const string RuntimeExecutable = "/opt/copilot/copilot-runtime";
    private const string Script = MxcRoles.WorkloadExports + """

        IFS= read -r connection || exit 125
        github=
        if [ "$1" = auth ]; then IFS= read -r github || exit 125; fi
        echo "agent_state=$(/opt/copilot/drop-workload /bin/sh /opt/copilot/check-state 2>&1 | tr '\n' ' ')" >&2
        /bin/sh /opt/copilot/check-state >/dev/null 2>&1 && echo agent_root_control=passed >&2 || echo agent_root_control=rejected >&2
        awk '{for(i=7;i<=NF;i++) if($i=="-"){if($(i+1)=="virtiofs"||$(i+1)=="9p"){if($5=="/etc/resolv.conf" && $4 ~ /\/mxc-wslc-gw-[A-Za-z0-9]+-resolv\.conf$/ && $6 ~ /^ro(,|$)/) g++; else n++}; break}} END{print "agent_host_shares=" n+0; print "agent_gateway_resolv=" g+0}' /proc/self/mountinfo >&2
        if [ -n "$github" ]; then
            printf '%s\n%s\n' "$connection" "$github" | /opt/copilot/drop-workload /opt/copilot/start-runtime --authenticate >&2 &
        else
            printf '%s\n' "$connection" | /opt/copilot/drop-workload /opt/copilot/start-runtime >&2 &
        fi
        connection= github=
        for i in $(seq 300); do (exec 3<>/dev/tcp/127.0.0.1/3000) 2>/dev/null && break; sleep 0.2; done
        for d in /proc/[0-9]*; do
            if { tr '\0' ' ' < "$d/cmdline"; } 2>/dev/null | awk 'index($0, "/opt/copilot/copilot-runtime ") == 1 {f=1} END {exit !f}'; then
                awk '/^Uid:/{u=$2} /^CapEff:/{c=$2} /^CapBnd:/{b=$2} /^NoNewPrivs:/{n=$2} END{print "runtime_state=" u " " c " " b " " n}' "$d/status" >&2
            fi
        done
        echo "agent_runtime_visible=$(/opt/copilot/drop-workload /bin/sh -c 'for f in /proc/[0-9]*/cmdline; do { tr "\0" " " < "$f"; } 2>/dev/null; echo; done' | grep -c '^/opt/copilot/copilot-runtime ')" >&2
        if [ -n "${2:-}" ]; then /opt/copilot/drop-workload /bin/bash -c "$2" </dev/null >&2; echo probe=done >&2; fi
        echo relay=starting >&2
        /opt/copilot/drop-workload /usr/bin/socat STDIO TCP:127.0.0.1:3000
        echo relay=ended >&2
        /opt/copilot/drop-workload /bin/sh -c 'kill -KILL -1 2>/dev/null'
        """;

    private readonly MxcProcess _process;
    private readonly TcpListener _listener;
    private readonly StringBuilder _diagnostics = new();
    private readonly Task _stderr;
    private readonly Task _pump;
    private readonly CancellationTokenSource _stop = new();
    private readonly RunLedger? _ledger;
    private readonly string _role;
    private readonly string _name;
    private TcpClient? _client;

    private MxcAgent(MxcProcess process, RunLedger? ledger, string role, string name)
    {
        (_ledger, _role, _name) = (ledger, role, name);
        _process = process;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _stderr = Task.Run(ReadDiagnosticsAsync);
        _pump = Task.Run(PumpAsync);
    }

    public int Port { get; }

    public string Diagnostics
    {
        get
        {
            lock (_diagnostics)
            {
                return _diagnostics.ToString();
            }
        }
    }

    /// <summary>
    /// Starts the agent under <paramref name="network"/>, sends <paramref name="secrets"/> (the connection token, then
    /// an optional GitHub token) as stdin lines, and waits until the runtime listens and the relay starts. A non-empty
    /// <paramref name="probe"/> runs as the workload user once the runtime listens; its output joins <see cref="Diagnostics"/>.
    /// </summary>
    public static async Task<MxcAgent> StartAsync(
        PreparedImage image, NetworkPolicy network, string name, string storage, IReadOnlyList<string> secrets, TimeSpan lifetime,
        CancellationToken cancellationToken, RunLedger? ledger = null, string role = "agent", string probe = "")
    {
        Directory.CreateDirectory(storage);
        ledger?.Start(role, $"agent {name}");
        MxcProcess process;
        try
        {
            process = await MxcContainer.SpawnAsync(new ContainerRequest(MxcRoles.Command(["/bin/bash", "-c", Script.ReplaceLineEndings("\n"), "agent",
                secrets.Count > 1 ? "auth" : "none", probe.ReplaceLineEndings("\n")]))
            {
                Containment = new Containment.Wslc { Image = image.Tag, ImageTarPath = image.TarPath, StoragePath = storage },
                ContainerName = name,
                Network = network,
                TimeoutMs = (uint)lifetime.TotalMilliseconds,
            }, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (ledger is not null)
        {
            // A spawn that failed may still have created the session; the role is released only once it is absent.
            try
            {
                if (WslcInventory.TerminateSession(name) && WslcInventory.SessionAbsent(name))
                {
                    ledger.Release(role);
                }
                else
                {
                    exception.Data[MxcRoles.ReleaseFailureKey] = "Agent release after a failed start was not verified (session listed).";
                }
            }
            catch (Exception release) when (release is InvalidOperationException or TimeoutException or IOException
                or System.ComponentModel.Win32Exception)
            {
                // Only the type is kept: wslc output is not filtered for secrets.
                exception.Data[MxcRoles.ReleaseFailureKey] =
                    $"Agent release after a failed start was not verified ({release.GetType().Name}).";
            }
            throw;
        }
        var agent = new MxcAgent(process, ledger, role, name);
        try
        {
            await process.StandardInput!.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(secrets.Select(secret => secret + "\n"))),
                cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ready.CancelAfter(TimeSpan.FromSeconds(90));
            while (!agent.Diagnostics.Contains("relay=starting", StringComparison.Ordinal))
            {
                if (process.TryGetExitCode(out int code))
                {
                    throw new InvalidOperationException($"The agent workload exited ({code}) before its runtime was ready.");
                }

                await Task.Delay(200, ready.Token);
            }

            return agent;
        }
        catch (Exception exception)
        {
            try
            {
                await agent.DisposeAsync();
            }
            catch (InvalidOperationException release)
            {
                // The start failure is reported; the run ledger keeps the unverified release visible.
                exception.Data[MxcRoles.ReleaseFailureKey] = release.Message;
            }

            throw;
        }
    }

    private async Task ReadDiagnosticsAsync()
    {
        using var reader = new StreamReader(_process.StandardError!);
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (_diagnostics)
            {
                if (_diagnostics.Length < MxcRoles.OutputLimit)
                {
                    _diagnostics.AppendLine(line);
                }
            }
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _listener.Stop();
            var stream = _client.GetStream();
            var stdin = _process.StandardInput!;
            await Task.WhenAny(
                stream.CopyToAsync(stdin, _stop.Token).ContinueWith(_ => stdin.Dispose(), TaskScheduler.Default),
                _process.StandardOutput!.CopyToAsync(stream, _stop.Token));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // Teardown closes the relay; release is verified in DisposeAsync.
        }
    }

    /// <summary>
    /// Closes the relay and waits for the workload to exit, killing it if it does not; then proves the loopback listener is
    /// closed and the agent's WSLc session (named after the container) no longer exists.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _client?.Dispose();
        try
        {
            _process.StandardInput?.Dispose();
        }
        catch (IOException)
        {
        }

        bool killed = false;
        bool killStalled = false;
        bool exited = await ExitedAsync(TimeSpan.FromSeconds(30));
        if (!exited)
        {
            // A workload that is not relaying (for example one that never became ready) does not end when stdin closes.
            // Kill can wait on backend transitions, so it is bounded; a stalled kill leaves the release unverified.
            var kill = Task.Run(() =>
            {
                try
                {
                    _process.Kill();
                    return true;
                }
                catch (Exception exception) when (exception is MxcException or InvalidOperationException)
                {
                    return false;
                }
            });
            try
            {
                killed = await kill.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                killStalled = true;
            }
            exited = !killStalled && await ExitedAsync(TimeSpan.FromSeconds(30));
        }

        await Task.WhenAll(_pump, _stderr).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { }, TaskScheduler.Default);
        if (!killStalled)
        {
            // Disposing would overlap the stalled native kill.
            _process.Dispose();
        }
        _stop.Dispose();
        bool listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == Port);
        bool absent;
        try
        {
            absent = exited && await Task.Run(() => WslcInventory.SessionAbsent(_name));
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException
            or System.ComponentModel.Win32Exception)
        {
            absent = false;
        }
        if (!exited || listening || !absent)
        {
            throw new InvalidOperationException(
                $"Agent release is unverified (exited={exited}, killed={killed}, listening={listening}, absent={absent}).");
        }

        _ledger?.Release(_role);
    }

    private async Task<bool> ExitedAsync(TimeSpan limit)
    {
        try
        {
            await _process.WaitAsync(CancellationToken.None).WaitAsync(limit);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
