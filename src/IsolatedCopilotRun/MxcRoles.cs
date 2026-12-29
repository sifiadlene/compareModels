using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

public sealed record CommandOutput(int ExitCode, string Output);

/// <summary>MXC 1.3.0 WSLc role hosting shared by the gate, the Run and protected Evaluation.</summary>
public static class MxcRoles
{
    public const int OutputLimit = 64 * 1024;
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
/// removed only after every role's release is verified, so an unverified release blocks later commands.
/// </summary>
public sealed class RunLedger(string runId, string evidence)
{
    private readonly HashSet<string> _active = [];

    public static string Directory { get; } = Path.Combine(RunPaths.RunsRoot, "active-mxc-roles");

    public string RunId { get; } = runId;

    private string Marker => Path.Combine(Directory, RunId);

    public static string? FindLeftover() => System.IO.Directory.Exists(Directory)
        ? System.IO.Directory.EnumerateFiles(Directory, "cm5-*").Select(Path.GetFileName).FirstOrDefault()
        : null;

    /// <summary>Records a role before it is provisioned.</summary>
    public void Start(string role)
    {
        System.IO.Directory.CreateDirectory(Directory);
        _active.Add(role);
        File.WriteAllText(Marker, $"{evidence}\n{string.Join('\n', _active)}\n");
    }

    /// <summary>Records a role whose release was verified.</summary>
    public void Release(string role) => _active.Remove(role);

    internal bool HasUnreleasedRoles => _active.Count != 0;

    /// <summary>Removes the marker when every started role was released; otherwise keeps it and returns false.</summary>
    public bool Close()
    {
        if (HasUnreleasedRoles)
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

    private MxcExecutor(ContainerId id, RunLedger? ledger, string role) => (Id, _ledger, _role) = (id, ledger, role);

    public ContainerId Id { get; }

    /// <summary>Provisions and starts a role, then creates an empty in-guest <c>/workspace</c> owned by <paramref name="workspaceOwner"/>.</summary>
    public static async Task<MxcExecutor> ProvisionAsync(
        PreparedImage image, NetworkPolicy network, CancellationToken cancellationToken, string workspaceOwner = "1000:1000",
        RunLedger? ledger = null, string role = "executor")
    {
        ledger?.Start(role);
        var result = await Task.Run(() => MxcLifecycle.ProvisionContainer(new WslcProvisionRequest
        {
            Image = image.Tag,
            ImageTarPath = image.TarPath,
            Network = network,
        }), cancellationToken);
        var executor = new MxcExecutor(result.ContainerId, ledger, role);
        try
        {
            await Task.Run(() => MxcLifecycle.StartContainer(executor.Id), cancellationToken);
            var created = await executor.ProbeAsync(
                $"mkdir /workspace && chown {workspaceOwner} /workspace && chmod 0755 /workspace", cancellationToken);
            if (created.ExitCode != 0)
            {
                throw new InvalidOperationException($"The role workspace could not be created: {created.Output.Trim()}");
            }

            return executor;
        }
        catch
        {
            try
            {
                executor.Dispose();
            }
            catch (InvalidOperationException)
            {
                // The provisioning failure is reported; the run ledger keeps the unverified release visible.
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
    public async Task<ExecutorProcessResult> RunToolAsync(
        IReadOnlyList<string> commandLine, string? standardInput, TimeSpan timeout, CancellationToken cancellationToken)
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

        return new("completed", int.Parse(status.Groups[1].Value), Encoding.UTF8.GetString(stdout));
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

    /// <summary>Stops and deprovisions the role and proves that it no longer accepts an exec.</summary>
    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        bool stopped = Try(() => MxcLifecycle.StopContainer(Id));
        bool deprovisioned = Try(() => MxcLifecycle.DeprovisionContainer(Id));
        bool gone = !Try(() => MxcLifecycle.RunInContainer(Id, new ExecutionRequest("/bin/true")));
        if (_lost || !stopped || !deprovisioned || !gone)
        {
            throw new InvalidOperationException(
                $"MXC role release is unverified (lost={_lost}, stopped={stopped}, deprovisioned={deprovisioned}, gone={gone}).");
        }

        _ledger?.Release(_role);
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (MxcException)
        {
            return false;
        }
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
    private TcpClient? _client;

    private MxcAgent(MxcProcess process, RunLedger? ledger, string role)
    {
        (_ledger, _role) = (ledger, role);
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
        ledger?.Start(role);
        var process = await MxcContainer.SpawnAsync(new ContainerRequest(MxcRoles.Command(["/bin/bash", "-c", Script.ReplaceLineEndings("\n"), "agent",
            secrets.Count > 1 ? "auth" : "none", probe.ReplaceLineEndings("\n")]))
        {
            Containment = new Containment.Wslc { Image = image.Tag, ImageTarPath = image.TarPath, StoragePath = storage },
            ContainerName = name,
            Network = network,
            TimeoutMs = (uint)lifetime.TotalMilliseconds,
        }, cancellationToken: cancellationToken);
        var agent = new MxcAgent(process, ledger, role);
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
        catch
        {
            try
            {
                await agent.DisposeAsync();
            }
            catch (InvalidOperationException)
            {
                // The start failure is reported; the run ledger keeps the unverified release visible.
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

    /// <summary>Closes the relay, waits for the workload to exit, and proves the loopback listener is closed.</summary>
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

        bool exited;
        try
        {
            await _process.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            exited = true;
        }
        catch (TimeoutException)
        {
            exited = false;
        }

        await Task.WhenAll(_pump, _stderr).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { }, TaskScheduler.Default);
        _process.Dispose();
        _stop.Dispose();
        bool listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == Port);
        if (!exited || listening)
        {
            throw new InvalidOperationException($"Agent release is unverified (exited={exited}, listening={listening}).");
        }

        _ledger?.Release(_role);
    }
}
