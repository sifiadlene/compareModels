using System.Diagnostics;
using System.Text;
using Microsoft.Mxc.Sdk.V1;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

/// <summary>Credential-free observations of the MXC 1.3.0 WSLc behaviors the app's roles depend on.</summary>
public sealed class MxcRoleFeasibilityTests(ITestOutputHelper output)
{
    private static NetworkPolicy DenyAll => new()
    {
        Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
        Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
    };

    [WslFact]
    public async Task PersistentExecutor_AcceptsRepeatedNonRootSpawnsAndDeprovisions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, timeout.Token);
        var clock = Stopwatch.StartNew();
        var provisioned = MxcLifecycle.ProvisionContainer(new WslcProvisionRequest
        {
            Image = image.Tag,
            ImageTarPath = image.TarPath,
            Network = DenyAll,
        });
        output.WriteLine($"provision: {clock.ElapsedMilliseconds} ms; id={provisioned.ContainerId.Value}; warnings={string.Join(';', provisioned.Warnings ?? [])}");
        var id = provisioned.ContainerId;
        try
        {
            clock.Restart();
            MxcLifecycle.StartContainer(id);
            output.WriteLine($"start: {clock.ElapsedMilliseconds} ms");

            var root = await RunAsync(id, "id -u; grep -E '^(CapEff|CapBnd|NoNewPrivs):' /proc/self/status; cat /proc/1/cmdline | tr '\\0' ' '; echo");
            output.WriteLine($"root probe:\n{root}");

            for (int i = 0; i < 3; i++)
            {
                clock.Restart();
                var state = await RunAsync(id, "/opt/sandbox/drop-workload /opt/sandbox/check-state");
                output.WriteLine($"spawn {i}: {clock.ElapsedMilliseconds} ms: {state.Trim()}");
                Assert.Contains("STATE_OK", state);
            }

            // MxcProcess.Kill() does not end a WSLc lifecycle exec, so runaway tools are bounded in-container.
            clock.Restart();
            var bounded = await TryRunAsync(id,
                "timeout -s KILL 3 /opt/sandbox/drop-workload /bin/sh -c 'setsid sleep 301 & sleep 300 & echo started; wait'; rc=$?; echo rc-before-cleanup=$rc >&2; /opt/sandbox/drop-workload /bin/sh -c 'kill -KILL -1 2>/dev/null'; echo exit=$rc; echo tail-marker >&2");
            output.WriteLine($"bounded runaway: {clock.ElapsedMilliseconds} ms: {bounded.Trim()}");
            Assert.True(clock.ElapsedMilliseconds < 20_000);
            output.WriteLine($"live UID 1000 after exec kill: {await TryRunAsync(id, MxcRoles.CountWorkloadProcesses)}");
            await RunAsync(id, "/opt/sandbox/drop-workload /bin/sh -c 'kill -KILL -1 2>/dev/null; exit 0'");

            var survivors = await RunAsync(id, MxcRoles.CountWorkloadProcesses);
            output.WriteLine($"live UID 1000 processes after kill: {survivors.Trim()}");
            Assert.Equal("0", survivors.Trim());
            Assert.Contains("STATE_OK", await RunAsync(id, "/opt/sandbox/drop-workload /opt/sandbox/check-state"));
        }
        catch (Exception e)
        {
            output.WriteLine($"FAILED: {e}");
            throw;
        }
        finally
        {
            clock.Restart();
            output.WriteLine($"stop: {Try(() => MxcLifecycle.StopContainer(id))}");
            output.WriteLine($"deprovision: {Try(() => MxcLifecycle.DeprovisionContainer(id))}");
            output.WriteLine($"stop+deprovision: {clock.ElapsedMilliseconds} ms");
        }

        await Assert.ThrowsAsync<MxcException>(() => RunAsync(id, "true"));
    }

    [WslFact]
    public async Task AgentRuntime_IsReachableOverStdioRelayUnderAllowlistedPolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        Assert.Null(MxcTaskNetwork.TaskNetworkPolicy.GetUnsupportedReason());
        string work = Directory.CreateTempSubdirectory("cm5-agent-").FullName;
        var image = await SdkRuntimeGate.PrepareImageAsync(work, token);
        await using var proxy = new MxcTaskNetwork.AllowlistProxy(MxcTaskNetwork.EndpointAllowlist.Parse(["192.0.2.1:443"]));
        string connectionToken = Guid.NewGuid().ToString("N");

        // The runtime and the relay run as UID 1000; only stdio crosses the boundary, so no port mapping or ingress is requested.
        const string script = """
            request_home=$HOME
            export HOME=/home/workload PATH=/usr/local/bin:/usr/bin:/bin LANG=C.UTF-8
            (timeout 5 bash -c 'exec 3<>/dev/tcp/1.1.1.1/443' 2>/dev/null && echo direct=open || echo direct=blocked) >&2
            IFS= read -r secret
            echo request_env_home=$request_home >&2
            printf '%s\n' "$secret" | /opt/copilot/drop-workload /opt/copilot/start-runtime >&2 &
            for i in $(seq 300); do (exec 3<>/dev/tcp/127.0.0.1/3000) 2>/dev/null && break; sleep 0.2; done
            echo relay=starting >&2
            /opt/copilot/drop-workload /usr/bin/socat STDIO TCP:127.0.0.1:3000
            echo relay=ended >&2
            /opt/copilot/drop-workload /bin/sh -c 'kill -KILL -1 2>/dev/null'
            """;
        var clock = Stopwatch.StartNew();
        using var agent = await MxcContainer.SpawnAsync(new ContainerRequest($"/bin/bash -c '{script.Replace("'", "'\\''")}'")
        {
            Containment = new Containment.Wslc { Image = image.Tag, ImageTarPath = image.TarPath, StoragePath = Path.Combine(work, "storage") },
            Network = MxcTaskNetwork.TaskNetworkPolicy.Allowlisted(proxy.ProxyUri),
            TimeoutMs = 300_000,
        }, cancellationToken: token);
        output.WriteLine($"spawn: {clock.ElapsedMilliseconds} ms; warnings={string.Join(';', agent.Warnings ?? [])}");
        Stream stdin = agent.StandardInput!, stdout = agent.StandardOutput!, stderrStream = agent.StandardError!;
        var stderr = new StringBuilder();
        var stderrPump = Task.Run(async () =>
        {
            using var reader = new StreamReader(stderrStream);
            while (await reader.ReadLineAsync(token) is { } line)
                lock (stderr) stderr.AppendLine(line);
        }, token);

        await stdin.WriteAsync(Encoding.UTF8.GetBytes(connectionToken + "\n"), token);
        await stdin.FlushAsync(token);

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var pump = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            listener.Stop();
            var stream = client.GetStream();
            await Task.WhenAny(
                stream.CopyToAsync(stdin, token).ContinueWith(_ => stdin.Dispose()),
                stdout.CopyToAsync(stream, token));
        }, token);

        try
        {
            clock.Restart();
            await using (var client = new Microsoft.Copilot.CopilotClient(new()
            {
                Mode = Microsoft.Copilot.CopilotClientMode.Empty,
                Runtime = Microsoft.Copilot.RuntimeConnection.ForTcp("127.0.0.1", port, connectionToken),
            }))
            {
                await client.StartAsync(token);
                var status = await client.GetStatusAsync(token);
                output.WriteLine($"status: {clock.ElapsedMilliseconds} ms; runtime={status.Version}; protocol={status.ProtocolVersion}");
                Assert.False((await client.GetAuthStatusAsync(token)).IsAuthenticated);
            }
            await pump.WaitAsync(TimeSpan.FromSeconds(30), token);
            var exit = await agent.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
            output.WriteLine($"agent exit={exit.ExitCode} after {clock.ElapsedMilliseconds} ms");
        }
        finally
        {
            await stderrPump.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            lock (stderr) output.WriteLine($"agent stderr:\n{stderr}");
            output.WriteLine($"proxy decisions: {string.Join('\n', proxy.Decisions)}");
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
        Assert.Contains("direct=blocked", stderr.ToString());
        Assert.Contains("relay=ended", stderr.ToString());
    }

    [WslFact]
    public async Task ExecutorWorkspaceShare_ExposesOnlyTheGrantedFolder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, timeout.Token);
        string root = Directory.CreateTempSubdirectory("cm5-share-").FullName;
        string granted = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        string outside = Path.Combine(root, "outside-canary.txt");
        await File.WriteAllTextAsync(Path.Combine(granted, "host-canary.txt"), "host-to-guest");
        await File.WriteAllTextAsync(outside, "outside-secret");
        var id = MxcLifecycle.ProvisionContainer(new WslcProvisionRequest
        {
            Image = image.Tag,
            ImageTarPath = image.TarPath,
            Network = DenyAll,
            Filesystem = new FilesystemPolicy { ReadwritePaths = [granted] },
        }).ContainerId;
        try
        {
            MxcLifecycle.StartContainer(id);
            var mounts = await RunAsync(id, "grep -v -E ' (proc|sysfs|cgroup2?|devpts|mqueue|tmpfs|overlay) ' /proc/mounts; find / -xdev -name host-canary.txt 2>/dev/null; find / -name host-canary.txt -not -path '/proc/*' 2>/dev/null");
            output.WriteLine($"mounts and canary:\n{mounts}");
            string guest = mounts.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith("/host-canary.txt")).Select(l => l[..^"/host-canary.txt".Length]).FirstOrDefault() ?? "";
            output.WriteLine($"guest path: '{guest}'");
            Assert.NotEqual("", guest);
            string guestOutside = guest[..guest.LastIndexOf('/')] + "/outside-canary.txt";
            var probe = await RunAsync(id, $"""
                cat '{guest}/host-canary.txt'; echo
                printf guest-to-host > '{guest}/guest-canary.txt'; echo write=$?
                cat '{guestOutside}' 2>&1; echo outside_read=$?
                find / -name outside-canary.txt -not -path '/proc/*' 2>/dev/null | sed 's/^/outside_found=/'
                ln -s '{guestOutside}' '{guest}/sym' 2>&1; echo symlink=$?
                cat '{guest}/sym' 2>&1; echo symlink_read=$?
                ln '{guestOutside}' '{guest}/hard' 2>&1; echo hardlink=$?
                ln -s / '{guest}/rootlink' 2>&1; echo rootlink=$?
                stat -c '%U:%G %a' '{guest}'
                /opt/sandbox/drop-workload /bin/sh -c 'touch "{guest}/uid1000.txt"; echo workload_write=$?'
                """);
            output.WriteLine($"probe:\n{probe}");
            string Host(string name) => File.Exists(Path.Combine(granted, name)) ? File.ReadAllText(Path.Combine(granted, name)) : "<missing>";
            output.WriteLine($"host guest-canary: {Host("guest-canary.txt")}");
            foreach (var link in new[] { "sym", "hard", "rootlink" })
            {
                var info = new FileInfo(Path.Combine(granted, link));
                string read;
                try { read = File.Exists(info.FullName) ? File.ReadAllText(info.FullName) : Directory.Exists(info.FullName) ? "<dir>" : "<missing>"; }
                catch (Exception e) { read = $"{e.GetType().Name}: {e.Message}"; }
                output.WriteLine($"host {link}: exists={info.Exists} linkTarget={info.LinkTarget} attrs={(info.Exists ? info.Attributes : 0)} read={read}");
            }
        }
        finally
        {
            output.WriteLine($"stop: {Try(() => MxcLifecycle.StopContainer(id))}; deprovision: {Try(() => MxcLifecycle.DeprovisionContainer(id))}");
            try { Directory.Delete(root, recursive: true); } catch (IOException e) { output.WriteLine($"cleanup: {e.Message}"); }
        }
    }

    [WslFact]
    public async Task MountlessExecutorWorkspace_SeedsAndCapturesThroughTar()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, token);
        var id = MxcLifecycle.ProvisionContainer(new WslcProvisionRequest
        {
            Image = image.Tag,
            ImageTarPath = image.TarPath,
            Network = DenyAll,
        }).ContainerId;
        try
        {
            MxcLifecycle.StartContainer(id);
            output.WriteLine(await RunAsync(id, "ls -ld /workspace 2>&1; mkdir -p /workspace && chown 1000:1000 /workspace && chmod 0755 /workspace; ls -ld /workspace"));

            var seed = new MemoryStream();
            using (var writer = new System.Formats.Tar.TarWriter(seed, leaveOpen: true))
            {
                var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "seed.txt")
                {
                    DataStream = new MemoryStream("seeded"u8.ToArray()),
                };
                writer.WriteEntry(entry);
            }
            using (var extract = MxcLifecycle.SpawnInContainer(id, new ExecutionRequest(
                "/opt/sandbox/drop-workload /bin/sh -c 'cd /workspace && tar -x --no-same-owner --no-same-permissions -f - && echo extracted'")))
            {
                await extract.StandardInput!.WriteAsync(seed.ToArray(), token);
                extract.StandardInput.Dispose();
                var (result, stdout, stderr) = await extract.WaitForExitWithOutputAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
                output.WriteLine($"seed exit={result.ExitCode}: {Encoding.UTF8.GetString(stdout)}{Encoding.UTF8.GetString(stderr)}");
                Assert.Equal(0, result.ExitCode);
            }

            Assert.Contains("seeded", await RunAsync(id, "/opt/sandbox/drop-workload /bin/sh -c 'cat /workspace/seed.txt; printf produced > /workspace/out.txt; ln -s /etc/passwd /workspace/link'"));

            using var capture = MxcLifecycle.SpawnInContainer(id, new ExecutionRequest(
                "/opt/sandbox/drop-workload /bin/sh -c 'cd /workspace && tar -c -f - .'"));
            var (captured, tarBytes, tarErr) = await capture.WaitForExitWithOutputAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
            output.WriteLine($"capture exit={captured.ExitCode}; bytes={tarBytes.Length}; stderr={Encoding.UTF8.GetString(tarErr)}");
            var files = new Dictionary<string, string>();
            using (var reader = new System.Formats.Tar.TarReader(new MemoryStream(tarBytes)))
            {
                while (reader.GetNextEntry() is { } entry)
                {
                    string content = entry.DataStream is { } data ? new StreamReader(data).ReadToEnd() : "";
                    files[entry.Name] = $"{entry.EntryType}:{entry.LinkName}:{content}";
                }
            }
            output.WriteLine(string.Join('\n', files.Select(f => $"{f.Key} => {f.Value}")));
            Assert.Equal("RegularFile::produced", files["./out.txt"]);
            Assert.Equal("SymbolicLink:/etc/passwd:", files["./link"]);
        }
        finally
        {
            output.WriteLine($"stop: {Try(() => MxcLifecycle.StopContainer(id))}; deprovision: {Try(() => MxcLifecycle.DeprovisionContainer(id))}");
        }
    }

    private static string Try(Action action)
    {
        try { action(); return "ok"; }
        catch (MxcException e) { return $"{e.Code}: {e.Message}"; }
    }

    private static async Task<string> TryRunAsync(ContainerId id, string script)
    {
        try { return (await RunAsync(id, script)).Trim(); }
        catch (MxcException e) { return $"{e.Code}: {e.Message}"; }
    }

    private static async Task<string> RunAsync(ContainerId id, string script)
    {
        var result = await MxcLifecycle.RunInContainerAsync(id, new ExecutionRequest($"/bin/sh -c '{script.Replace("'", "'\\''")}'")
        {
            TimeoutMs = 60_000,
        });
        return result.Stdout + result.Stderr;
    }
}
