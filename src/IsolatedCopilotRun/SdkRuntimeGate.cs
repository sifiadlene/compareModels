using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ComparisonCore;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

internal static class SdkRuntimeGate
{
    internal const string SdkVersion = "2.0.16";
    internal const string RuntimeVersion = "1.0.129";
    private const int Protocol = 4;
    private const string ArchiveName = $"github-copilot-{RuntimeVersion}-linux-x64.tgz";
    private const string ArchiveSha256 = "1024a7b2e52576173bb07773a19078d38500110f46d72ec6b167de18020f9e03";
    internal const string GitHubTokenVariable = "COPILOT_GITHUB_TOKEN";
    private const int InvalidConnectionToken = -32002;
    internal static readonly string[] ToolNames = ["bash", "create", "edit", "glob", "grep", "view"];

    /// <summary>
    /// Exact Copilot service hostnames the authenticated agent may reach through the proxy (CONNECT on 443, resolved on
    /// the host). Established by credentialed preflight for the selected Enterprise account (issue #70).
    /// </summary>
    internal static readonly string[] ServiceHosts = ["api.github.com"];

    /// <summary>
    /// The account's Copilot API host. The agent can't reach it; model-layer requests reach it only from the host,
    /// through <see cref="InferenceGuard"/>. This also leaves the remote GitHub MCP server unreachable from the agent.
    /// </summary>
    internal const string InferenceHost = "api.enterprise.githubcopilot.com";
    private const string ExpectedPlan = "enterprise";
    private const string NativeWebSearchFlag = "NATIVE_WEB_SEARCH";

    /// <summary>Returns null when MXC can enforce the role policies; replaced in tests.</summary>
    internal static Func<string?> UnsupportedReason { get; set; } = TaskNetworkPolicy.GetUnsupportedReason;

    public static Task<int> RunAsync(CancellationToken cancellationToken, string? model = null) =>
        RunCoreAsync(cancellationToken, model, live: false);

    public static Task<int> RunSlugifyAsync(string model, CancellationToken cancellationToken) =>
        RunCoreAsync(cancellationToken, model, live: true);

    private static string NewSecret(string prefix) =>
        prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    internal static bool IsConfiguredCredential(string? value) =>
        value is { Length: >= 8 } && !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);

    private static async Task<int> RunCoreAsync(CancellationToken cancellationToken, string? model, bool live)
    {
        string? githubToken = model is null ? null : Environment.GetEnvironmentVariable(GitHubTokenVariable);
        // WSL build and inspection subprocesses must not inherit the Run credential.
        Environment.SetEnvironmentVariable(GitHubTokenVariable, null);
        if (model is not null)
        {
            if (string.IsNullOrWhiteSpace(model) || model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Blocked: an exact non-Auto model ID is required.");
                return 2;
            }

            if (!IsConfiguredCredential(githubToken))
            {
                Console.Error.WriteLine($"Blocked: configure a valid {GitHubTokenVariable} for this process.");
                return 2;
            }

            if (live && (Console.IsInputRedirected || model.Length > 128 || model.Any(char.IsControl)))
            {
                Console.Error.WriteLine("Blocked: sdk-run requires an interactive terminal and a valid model ID.");
                return 2;
            }
        }

        string command = live ? "sdk-run" : model is null ? "sdk-gate" : "sdk-preflight";
        string label = live ? "SDK Run" : model is null ? "SDK gate" : "SDK preflight";
        var paths = new RunPaths(Path.Combine(RunPaths.RunsRoot, $"{command}-{Guid.NewGuid():N}"));
        var evidence = new EvidenceStore(paths.Evidence);
        Console.WriteLine($"{label} evidence: {paths.Evidence}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        string connectionToken = NewSecret("conn");
        evidence.AddSecret(connectionToken);
        var report = new JsonObject { ["outcome"] = "Blocked", ["windows"] = Environment.OSVersion.Version.ToString() };
        SdkSlugifyRun? run = null;
        var ledger = new RunLedger($"cm5-{Guid.NewGuid():N}", paths.Evidence);
        if (githubToken is not null)
        {
            evidence.AddSecret(githubToken);
            report["inference"] = "NotSent";
            report["stage"] = "Isolation";
        }
        if (live)
        {
            report["agent"] = "NotStarted";
            report["evaluation"] = "NotRun";
            report["cleanup"] = "Unverified";
        }
        try
        {
            if (UnsupportedReason() is { } unsupported)
            {
                throw new PlatformNotSupportedException(unsupported);
            }
            if (RunLedger.FindLeftover() is { } leftover)
            {
                throw new InvalidOperationException(
                    $"MXC roles of {leftover} were not verified as released; check them and remove {Path.Combine(RunLedger.Directory, leftover)}.");
            }
            report["isolation"] = $"MXC {MxcPlatform.NativeVersion} WSLc";
            report["wsl"] = await MxcRoles.ReadWslVersionAsync(token);
            string? sdk = typeof(CopilotClient).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
            report["sdk"] = sdk;
            var image = await PrepareImageAsync(paths.Work, token);
            report["runtimeArchiveSha256"] = ArchiveSha256;
            report["agentImage"] = image.ImageId;
            report["agentImageTarSha256"] = image.TarSha256;
            if (live)
            {
                var task = TaskDefinition.Load(Path.Combine(AppContext.BaseDirectory, "tasks", "slugify"));
                if (task.Id != "slugify" || task.Network != "blocked")
                {
                    throw new InvalidDataException("sdk-run requires the bundled, network-blocked slugify Task.");
                }
                run = new SdkSlugifyRun(task, paths, evidence, report, cancellationToken);
                task.CreateWorkspace(paths.Workspace);
                report["task"] = task.Id;
            }
            var executor = await RunImages.PrepareTaskImageAsync(run?.Packages ?? "",
                live ? "comparemodels-sdk-slugify-executor" : "comparemodels-sdk-gate-executor", Console.WriteLine, token, paths.Work);
            await VerifyInContainersAsync(paths, image, executor, sdk, connectionToken, evidence, report, token,
                model, githubToken, run, ledger);
            if (run is not null)
            {
                await run.EvaluateAsync(executor, ledger);
            }
            Directory.Delete(paths.Work, recursive: true);
            report["cleanup"] = "Complete";
            (live ? cancellationToken : token).ThrowIfCancellationRequested();
            if (model is not null)
            {
                report["stage"] = "Complete";
            }
            report["outcome"] = live ? SdkSlugifyRun.Outcome(report) : "Passed";
        }
        catch (Exception exception)
        {
            if (live && SdkSlugifyRun.RolesReleased(report))
            {
                report["cleanup"] = report["stage"]?.GetValue<string>() == "Evaluation"
                    && report["evaluationCleanupVerified"]?.GetValue<bool>() != true ? "EvaluationUnverified" : "RunRolesReleased";
            }
            if (live && report["inference"]?.GetValue<string>() == "Attempted")
            {
                report["outcome"] = exception is OperationCanceledException ? "Cancelled" : "Failed";
            }
            report["reason"] = githubToken is not null ? $"{report["stage"]}: {exception.GetType().Name}."
                : evidence.ContainsSecret(exception.Message) ? $"{exception.GetType().Name}: secret redacted" : exception.Message;
            if (Directory.Exists(paths.Work))
            {
                report["workRetained"] = paths.Work;
            }
        }

        if (!ledger.Close())
        {
            report["unreleasedRoles"] = Path.Combine(RunLedger.Directory, ledger.RunId);
        }
        evidence.WriteJson($"{command}.json", report);
        Console.WriteLine($"{label}: {report["outcome"]} {report["reason"]}".TrimEnd());
        return report["outcome"]!.GetValue<string>() == "Passed" ? 0 : 1;
    }

    internal static async Task<PreparedImage> PrepareImageAsync(string directory, CancellationToken cancellationToken,
        bool comparison = false, bool cacheOnly = false)
    {
        Directory.CreateDirectory(directory);
        string bundled = Path.Combine(RunImages.CacheDirectory, ArchiveName);
        bool cached = comparison && File.Exists(bundled);
        string archivePath = cached ? bundled : Path.Combine(directory, ArchiveName);
        if (!cached)
        {
            if (cacheOnly)
            {
                throw new FileNotFoundException("The pinned Comparison agent archive is not prepared.");
            }
            using var http = new HttpClient();
            await using var source = await http.GetStreamAsync(
                $"https://github.com/github/copilot-cli/releases/download/v{RuntimeVersion}/{ArchiveName}", cancellationToken);
            await using var target = File.Create(archivePath);
            await source.CopyToAsync(target, cancellationToken);
        }

        string sha256 = await RunImages.HashFileAsync(archivePath, cancellationToken);
        if (sha256 != ArchiveSha256)
        {
            throw new InvalidOperationException($"Copilot runtime archive SHA-256 mismatch: {sha256}.");
        }

        string runtime = Path.Combine(directory, "copilot-runtime");
        string library = Path.Combine(directory, "runtime.node");
        await using (var archive = File.OpenRead(archivePath))
        await using (var gzip = new GZipStream(archive, CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
            {
                string? target = entry.Name switch
                {
                    "package/prebuilds/linux-x64/copilot-runtime" => runtime,
                    "package/prebuilds/linux-x64/runtime.node" => library,
                    _ => null
                };
                if (target is not null && entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    await entry.ExtractToFileAsync(target, overwrite: false, cancellationToken);
                }
            }
        }

        if (!File.Exists(runtime) || !File.Exists(library))
        {
            throw new InvalidOperationException("The pinned archive is missing the native runtime or its library.");
        }

        string images = Path.Combine(AppContext.BaseDirectory, "images");
        var prepared = await RunImages.PrepareAsync("sdk-agent.Dockerfile",
            [runtime, library, Path.Combine(images, "start-runtime"), Path.Combine(images, "drop-workload"), Path.Combine(images, "check-state")],
            "", "comparemodels-sdk-agent", comparison ? _ => { } : Console.WriteLine, cancellationToken,
            runImageDirectory: comparison ? null : directory, cacheOnly: cacheOnly);
        if (comparison && !cached)
        {
            File.Move(archivePath, bundled);
        }
        return prepared;
    }

    internal static async Task VerifyComparisonSessionAsync(RunPaths paths, PreparedImage agentImage, MxcExecutor executor,
        string credential, string model, EvidenceStore evidence, JsonObject report, RunLedger ledger,
        CancellationToken cancellationToken, Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit = null,
        Func<ImmutableArray<StrategyAvailability>, Task>? catalog = null, TimeSpan? runTimeout = null,
        IProgress<ExecutionEvent>? events = null, CancellationToken toolStop = default, Configuration? configuration = null,
        IReadOnlyList<McpBridge>? mcp = null)
    {
        string sdk = typeof(CopilotClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
        report["sdk"] = sdk;
        string connectionToken = NewSecret("conn");
        evidence.AddSecret(connectionToken);
        report["executorPrivilege"] = await IsolationChecks.VerifyExecutorAsync(executor, cancellationToken);
        report["taskNetwork"] = await VerifyTaskNetworkAsync(executor, cancellationToken);
        var handlers = HostToolHandlers.ForExecutor(executor, evidence, events, toolStop, configuration);
        AIFunction[] definitions = [.. CreateToolDefinitions(handlers), .. (mcp ?? []).SelectMany(bridge => bridge.CreateFunctions(handlers))];
        await VerifyInAgentAsync(paths, agentImage, executor, sdk, connectionToken, evidence, report, definitions,
            cancellationToken, model, credential, null, ledger, comparison: true, submit: submit, catalog: catalog,
            runTimeout: runTimeout, controls: new(configuration, events, toolStop));
    }

    internal static async Task<JsonObject> VerifyTaskNetworkAsync(MxcExecutor executor, CancellationToken token)
    {
        var probe = await executor.WorkloadProbeAsync(TaskNetworkProbe(await ResolveServiceAddressAsync(token)), token);
        if (probe.ExitCode != 0)
        {
            throw new InvalidOperationException("The Task network probe did not complete.");
        }
        return VerifyObservations(probe.Output, "Task executor",
            new Dictionary<string, string> { ["task_proxy_env"] = "", ["task_default_routes"] = "0", ["task_ipv6_addresses"] = "0" },
            ["task_direct_service", "task_direct_public", "task_direct_ipv6", "task_dns"]);
    }

    private static async Task VerifyInContainersAsync(
        RunPaths paths, PreparedImage agentImage, PreparedImage executorImage, string? sdk, string connectionToken,
        EvidenceStore evidence, JsonObject report, CancellationToken cancellationToken, string? model, string? githubToken,
        SdkSlugifyRun? run, RunLedger ledger)
    {
        var executor = await MxcExecutor.ProvisionAsync(executorImage, MxcRoles.DeniedNetwork, cancellationToken, ledger: ledger);
        try
        {
            report["executorPrivilege"] = await IsolationChecks.VerifyExecutorAsync(executor, cancellationToken);
            report["executorImage"] = executorImage.ImageId;
            report["executorNetwork"] = "MXC WSLc: egress, ingress and host loopback denied; no proxy";
            report["executorMounts"] = new JsonArray();
            if (Directory.Exists(paths.Workspace))
            {
                await executor.SeedAsync(paths.Workspace, cancellationToken);
                report["executorWorkspace"] = "In-guest; seeded through stdin";
            }
            if (model is not null)
            {
                report["taskNetwork"] = await VerifyTaskNetworkAsync(executor, cancellationToken);
            }
            var handlers = HostToolHandlers.ForExecutor(executor, evidence);
            var definitions = CreateToolDefinitions(handlers);
            await VerifyInAgentAsync(paths, agentImage, executor, sdk, connectionToken, evidence, report, definitions,
                cancellationToken, model, githubToken, run, ledger);
            if (model is not null)
            {
                if (run is not null)
                {
                    await RestoreWorkspaceAsync(await executor.CaptureAsync(cancellationToken), paths.Workspace, cancellationToken);
                }
                report["stage"] = "ExecutorCleanup";
                return;
            }

            await VerifyLocalDispatchAsync(definitions, executor, cancellationToken);
            report["executorLocalDispatch"] = "Passed";

            const string timeoutMarker = "sdk-gate-timeout.txt";
            var timedOut = await handlers.BashAsync(
                $"setsid /bin/sh -c 'printf started > {timeoutMarker} && exec sleep 300' & sleep 300", 2, cancellationToken);
            var marker = await executor.ProbeAsync($"cat /workspace/{timeoutMarker}; echo; {MxcRoles.CountWorkloadProcesses}", cancellationToken);
            if (timedOut is not { Status: "rejected", Reason: "timed out after 2 seconds" }
                || marker.ExitCode != 0 || marker.Output != "started\n0\n")
            {
                throw new InvalidOperationException("Failed to verify executor workload teardown after timeout.");
            }

            report["executorTimeoutCleanup"] = "Detached workload started; no surviving workload process";
        }
        catch (Exception exception)
        {
            // Before the agent is set up no credential is in use, so the executor's own message is safe to keep.
            report["executorFailure"] = !report.ContainsKey("agentNetwork") && !evidence.ContainsSecret(exception.Message)
                    ? $"{exception.GetType().Name}: {exception.Message}" : exception.GetType().Name;
            throw;
        }
        finally
        {
            try
            {
                executor.Dispose();
                report["executorContainerDeleted"] = true;
                report["executorSessionReleased"] = true;
            }
            catch (InvalidOperationException release) when (report["executorFailure"] is not null)
            {
                // Keep the original failure; the run ledger still reports the unverified release.
                report["executorRelease"] = release.Message;
            }
        }
    }

    /// <summary>Replaces the host copy of the workspace with the regular files captured from the executor.</summary>
    private static async Task RestoreWorkspaceAsync(byte[] archive, string workspace, CancellationToken cancellationToken)
    {
        if (Directory.Exists(workspace))
        {
            Directory.Delete(workspace, recursive: true);
        }

        string root = Directory.CreateDirectory(workspace).FullName;
        using var reader = new TarReader(new MemoryStream(archive));
        while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
        {
            string target = Path.GetFullPath(Path.Combine(root, entry.Name));
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await entry.ExtractToFileAsync(target, overwrite: false, cancellationToken);
            }
        }
    }

    private static async Task VerifyLocalDispatchAsync(AIFunction[] definitions, MxcExecutor executor, CancellationToken cancellationToken)
    {
        const string path = "sdk-gate.txt";
        const string text = "sdk-gate-executor";
        var create = definitions.Single(tool => tool.Name == "create");
        var view = definitions.Single(tool => tool.Name == "view");
        object? created = await create.InvokeAsync(new() { ["path"] = path, ["fileText"] = text }, cancellationToken);
        object? read = await view.InvokeAsync(new() { ["path"] = path }, cancellationToken);
        object? denied = await view.InvokeAsync(new() { ["path"] = "../outside.txt" }, cancellationToken);
        string? captured = null;
        using (var reader = new TarReader(new MemoryStream(await executor.CaptureAsync(cancellationToken))))
        {
            while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
            {
                if (entry.Name == $"./{path}" && entry.EntryType == TarEntryType.RegularFile && entry.DataStream is { } data)
                {
                    captured = await new StreamReader(data).ReadToEndAsync(cancellationToken);
                }
            }
        }
        if (created is not JsonElement writeResult
            || writeResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web) is not { Status: "completed", ExitCode: 0 }
            || read is not JsonElement readResult
            || readResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web) != new HostToolResult("completed", text, 0, null)
            || denied is not JsonElement denyResult
            || denyResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web)
                != new HostToolResult("rejected", "", null, "path outside /workspace")
            || captured != text)
        {
            throw new InvalidOperationException("Local SDK executor dispatch did not pass the write, read, and denial controls.");
        }
    }

    private static async Task VerifyInAgentAsync(
        RunPaths paths, PreparedImage image, MxcExecutor executor, string? sdk, string connectionToken, EvidenceStore evidence,
        JsonObject report, AIFunction[] definitions, CancellationToken cancellationToken, string? model, string? githubToken,
        SdkSlugifyRun? run, RunLedger ledger, bool comparison = false,
        Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit = null, Func<ImmutableArray<StrategyAvailability>, Task>? catalog = null,
        TimeSpan? runTimeout = null, SessionControls controls = default)
    {
        // The credential-free agent needs no endpoint; TEST-NET-1 is unroutable, so the proxy permits nothing reachable.
        // With a credential, the agent may also CONNECT to the pinned Copilot service hosts, resolved on the host.
        var services = githubToken is null ? null : new ServiceAllowlist(ServiceHosts);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]), services);
        var network = TaskNetworkPolicy.Allowlisted(proxy.ProxyUri);
        report["agentNetwork"] = services is null
            ? "MXC WSLc: direct egress, ingress and host loopback denied; app-owned allowlist proxy"
            : "MXC WSLc: direct egress, ingress and host loopback denied; app-owned proxy permits only CONNECT to pinned " +
              "service hosts; model requests leave only from the host inference guard";
        report["agentTransport"] = "stdio relay to a single-accept loopback listener; no port mapping";
        string storage = paths.SessionStorage("agent");
        TimeSpan lifetime = submit is not null ? (runTimeout ?? TaskLimits.DefaultRunTimeout) + TimeSpan.FromMinutes(5)
            : TimeSpan.FromMinutes(run is null ? 10 : run.RunTimeoutMinutes + 10);
        string probe = services is null ? "" : ServiceNetworkProbe(await ResolveServiceAddressAsync(cancellationToken));
        try
        {
            var agent = await MxcAgent.StartAsync(image, network, $"{ledger.RunId}-agent", storage,
                githubToken is null ? [connectionToken] : [connectionToken, githubToken], lifetime, cancellationToken, ledger,
                probe: probe);
            bool completed = false;
            try
            {
                (report["agentPrivilege"], report["runtimeProcessPrivilege"]) = IsolationChecks.VerifyAgent(agent.Diagnostics);
                report["agentMounts"] = new JsonArray();
                if (services is not null)
                {
                    report["serviceNetwork"] = VerifyObservations(agent.Diagnostics, "Agent service",
                        ServiceExpectations(), ServiceRefusals);
                    if (comparison)
                    {
                        VerifyServiceDecisions(proxy.Decisions);
                    }
                }
                report["runtimeProcessVisibility"] = await IsolationChecks.VerifyProcessVisibilityAsync(executor, cancellationToken);
                await VerifySessionAsync(agent.Port, sdk, connectionToken, evidence, report, definitions, cancellationToken,
                    model, run, comparison, submit, catalog, controls);
                if (model is not null)
                {
                    report["stage"] = "AgentCleanup";
                }
                completed = true;
            }
            finally
            {
                try
                {
                    await agent.DisposeAsync();
                    report["agentContainerDeleted"] = true;
                }
                catch (InvalidOperationException release) when (ComparisonPreflight.RecordRelease(report, release.Message) && !completed)
                {
                    // The session failure is reported; the run ledger keeps the unverified release.
                }
            }
        }
        finally
        {
            if (services is not null)
            {
                // Recorded even when authentication fails, so a denied service destination is visible.
                report["serviceDestinations"] = SummarizeDecisions(proxy.Decisions);
            }
        }

        if (model is null)
        {
            var control = await MxcAgent.StartAsync(image, network, $"{ledger.RunId}-token", storage, [connectionToken],
                TimeSpan.FromMinutes(5), cancellationToken, ledger, "agent-token-control");
            try
            {
                await VerifyConnectionTokenAsync(control.Port, evidence, report, cancellationToken);
            }
            finally
            {
                await control.DisposeAsync();
            }
        }

        report["agentCleanup"] = "Workload exited; relay listener closed";
        var decisions = proxy.Decisions.ToArray();
        report["agentProxyDecisions"] = decisions.Length;
        if (model is null && decisions.Any(decision => decision.Allowed || IsCopilotServiceHost(decision.Host)))
        {
            throw new InvalidOperationException(
                $"The credential-free agent reached the proxy for {string.Join(", ", decisions.Select(d => $"{d.Host}:{d.Port}"))}.");
        }
        if (services is not null)
        {
            VerifyServiceDecisions(decisions);
        }
    }

#pragma warning disable MCPSDK001 // The pinned SDK's actual initialized tool metadata is evaluation-only.
    private static async Task VerifySessionAsync(
        int port, string? sdk, string connectionToken, EvidenceStore evidence, JsonObject report,
        AIFunction[] definitions, CancellationToken cancellationToken, string? model, SdkSlugifyRun? run,
        bool comparison, Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit, Func<ImmutableArray<StrategyAvailability>, Task>? catalog,
        SessionControls controls)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var guard = new InferenceGuard(InferenceHost, SessionTools(controls.Configuration), comparison, string.IsNullOrEmpty(model) ? null : model);
        try
        {
            await VerifyClientAsync(port, sdk, connectionToken, evidence, report, definitions, token, model, run, guard, submit, catalog,
                controls);
        }
        finally
        {
            report["inferenceRequests"] = guard.Summarize();
        }
        var refused = guard.Failures();
        if (refused.Length > 0)
        {
            throw new InvalidOperationException($"The host inference guard refused: {string.Join("; ", refused)}.");
        }
    }

    private static async Task VerifyClientAsync(
        int port, string? sdk, string connectionToken, EvidenceStore evidence, JsonObject report,
        AIFunction[] definitions, CancellationToken token, string? model, SdkSlugifyRun? run, InferenceGuard guard,
        Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit, Func<ImmutableArray<StrategyAvailability>, Task>? catalog = null,
        SessionControls controls = default)
    {
        var configuration = controls.Configuration;
        await using var client = new CopilotClient(new()
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForTcp("127.0.0.1", port, connectionToken),
            Models = new ClientModelOptions { RequestHandler = guard }
        });
        await client.StartAsync(token);
        var status = await client.GetStatusAsync(token);
        report["runtime"] = status.Version;
        report["protocol"] = status.ProtocolVersion;
        VerifyVersion(sdk, status.Version, status.ProtocolVersion);

        if (catalog is not null)
        {
            // Discovery only: the account's catalog is read after authentication; no prompt or model request follows.
            await VerifyAccountAsync(client, report, token);
            report["stage"] = "ModelCatalog";
            var list = await client.Rpc.Models.ListAsync(token);
            // The client catalog omits each model's endpoints; a session's catalog keeps them.
            var discovery = new SdkUsageEvidence(evidence, null, retainRaw: true);
            ImmutableArray<StrategyAvailability> strategies;
            await using (var session = await client.CreateSessionAsync(CreateSessionOptions(evidence, discovery, definitions), token))
            {
                report["stage"] = "ModelRoutes";
                strategies = Strategies(list, Endpoints(await session.Rpc.Model.ListAsync(new SessionModelListRequest(), token)));
            }
            discovery.ThrowIfFailed();
            // Usage events are not request attempts: any refused request (other than the WebSocket fallback) also fails.
            if (discovery.ModelCalls != 0 || guard.Failures().Length != 0)
            {
                throw new InvalidOperationException("Strategy discovery observed an unexpected request.");
            }
            RefuseSecretCatalog(strategies, evidence);
            report["modelRequests"] = 0;
            report["stage"] = "CatalogRead";
            await catalog(strategies);
            return;
        }
        Model? selected = null;
        if (model is not null)
        {
            selected = await VerifyCatalogAsync(client, model, report, token);
        }
        else
        {
            if ((await client.GetAuthStatusAsync(token)).IsAuthenticated)
            {
                throw new InvalidOperationException("The synthetic runtime unexpectedly reports authentication.");
            }
            report["authentication"] = "Absent";
        }

        var usage = new SdkUsageEvidence(evidence, run is null && submit is null ? null : model, retainRaw: submit is null);
        var descriptions = definitions.ToDictionary(tool => tool.Name, tool => tool.Description, StringComparer.Ordinal);
        await using (var session = await client.CreateSessionAsync(CreateSessionOptions(evidence, usage, definitions, model,
            configuration, controls.ToolStop, controls.Events), token))
        {
            report["stage"] = "ExecutionPolicy";
            var execution = await session.Rpc.Options.UpdateAsync(execution: new SessionUpdateExecutionOptions
            {
                ContinueOnAutoMode = false,
                Autopilot = new AutopilotOptions { ContinuationEnabled = false, MaxContinues = 0 }
            }, cancellationToken: token);
            if (!execution.Success)
            {
                throw new InvalidOperationException("The runtime did not acknowledge disabling automatic continuation.");
            }
            report["automaticContinuation"] = "Disabled";

            if (model is not null)
            {
                report["stage"] = "SessionModel";
                var allowed = await session.Rpc.Model.SetAllowedModelsAsync([model], token);
                if (allowed.AllowedModels is not [var requested] || requested != model
                    || allowed.EffectiveAllowedModels is not [var effective] || effective != model
                    || (allowed.FallbackModel is { } fallback && fallback != model))
                {
                    throw new InvalidOperationException("The runtime did not enforce the fixed model allowlist.");
                }
                report["modelRestriction"] = "Exact";
                var current = await session.Rpc.Model.GetCurrentAsync(token);
                if (current.ModelId != model)
                {
                    throw new InvalidOperationException("The session did not select the requested model.");
                }
                report["model"] = model;
                report["reasoningEffort"] = VerifyReasoningEffort(selected?.SupportedReasoningEfforts,
                    configuration?.ReasoningEffort, current.ReasoningEffort);
                report["stage"] = "ModelRoute";
                if (!Endpoints(await session.Rpc.Model.ListAsync(new SessionModelListRequest(), token)).TryGetValue(model, out var routes)
                    || !routes.Contains(ResponsesRoute))
                {
                    throw new ComparisonBlockedException(
                        $"The runtime catalog does not state that the model is served on {ResponsesRoute}, the only inference route the host guard verifies.");
                }
                report["modelRoute"] = ResponsesRoute;
                report["stage"] = "ToolMetadata";
            }

            report["mcpBeforeInitialization"] = await VerifyMcpAsync(session, token);
            report["toolsBeforeInitialization"] =
                VerifyPreInitializationTools(ReadTools(await session.Rpc.Tools.GetCurrentMetadataAsync(token), descriptions,
                    initialized: false), SessionTools(configuration));
            await session.Rpc.Tools.InitializeAndValidateAsync(token);
            var tools = ReadTools(await session.Rpc.Tools.GetCurrentMetadataAsync(token), descriptions, initialized: true);
            report["tools"] = new JsonArray(tools?.Select(tool => (JsonNode?)tool.Name).ToArray() ?? []);
            VerifyTools(tools, SessionTools(configuration));
            report["mcpAfterInitialization"] = await VerifyMcpAsync(session, token);
            // Confirmation only: listing materialized servers may start servers on a cache miss, so it runs after the
            // configuration reads have shown none exist.
            var materialized = await session.Rpc.Mcp.ListAsync(token);
            if (materialized?.Servers is not { Count: 0 })
            {
                throw new InvalidOperationException("MCP confirmation: the session reports materialized MCP servers.");
            }
            report["mcpMaterialized"] = 0;
            if (model is not null)
            {
                // Recorded, not gating: hosted web and MCP are excluded by the session tool set, the absent MCP
                // configuration, the agent's network and the host inference guard (issue #70 design update).
                report["stage"] = "SessionPolicy";
                bool? thirdPartyMcp = null;
                IDictionary<string, bool>? flags = null;
                var rpcErrors = new JsonObject();
                try
                {
                    thirdPartyMcp = await session.Rpc.Mcp.GetThirdPartyPolicyAsync(token);
                }
                catch (RemoteRpcException exception)
                {
                    rpcErrors["thirdPartyMcp"] = exception.ErrorCode;
                }
                try
                {
                    flags = (await session.Rpc.FeatureFlags.ReadAsync(flags: [NativeWebSearchFlag], cancellationToken: token))?.Flags;
                }
                catch (RemoteRpcException exception)
                {
                    rpcErrors["nativeWebSearch"] = exception.ErrorCode;
                }
                var sessionPolicy = SessionPolicy(thirdPartyMcp, flags);
                if (rpcErrors.Count != 0)
                {
                    sessionPolicy["rpcErrorCodes"] = rpcErrors;
                }
                report["sessionPolicy"] = sessionPolicy;
            }
            token.ThrowIfCancellationRequested();
            if (submit is not null)
            {
                usage.ThrowIfFailed();
                if (usage.ModelCalls != 0 || guard.Failures().Length != 0)
                {
                    throw new InvalidOperationException("The Comparison session attempted an unexpected request before submission.");
                }
                report["stage"] = "Run";
                await submit(session, usage, guard);
            }
            else if (run is not null)
            {
                await run.ExecuteAsync(session, model!, descriptions.Keys);
            }
        }

        usage.ThrowIfFailed();
        if (submit is not null && usage.ModelObservation().Contradicted)
        {
            throw new InvalidOperationException("The observed model does not match the fixed Comparison strategy.");
        }
        if (run is null && submit is null)
        {
            if (usage.ModelCalls != 0)
            {
                throw new InvalidOperationException(model is null
                    ? "The credential-free gate observed a model request."
                    : "The preflight observed a model request.");
            }
            report["modelRequests"] = 0;
        }
        if (model is null)
        {
            report["githubCredential"] = "Not provided";
        }
        run?.RecordUsage(usage);
    }

    private static async Task<Model> VerifyCatalogAsync(CopilotClient client, string model, JsonObject report, CancellationToken token)
    {
        await VerifyAccountAsync(client, report, token);
        report["stage"] = "ModelCatalog";
        var selected = SelectModel(await client.ListModelsAsync(token), model);
        report["modelMultiplier"] = selected.Billing?.Multiplier;
        report["stage"] = "SessionCreation";
        return selected;
    }

    private static async Task VerifyAccountAsync(CopilotClient client, JsonObject report, CancellationToken token)
    {
        report["stage"] = "Authentication";
        var status = await client.GetAuthStatusAsync(token);
        var identity = await client.Rpc.Account.GetCurrentAuthAsync(token);
        if (!status.IsAuthenticated || identity.AuthInfo?.EnvVar != GitHubTokenVariable)
        {
            throw new InvalidOperationException("The runtime did not verify the configured credential source.");
        }
        report["authentication"] = GitHubTokenVariable;
        report["stage"] = "AccountPolicy";
        var user = identity.AuthInfo?.CopilotUser;
        var (policy, blocked) = AccountPolicy(user?.CopilotPlan, user?.IsMcpEnabled, user?.Endpoints?.Api);
        report["accountPolicy"] = policy;
        if (blocked is not null)
        {
            report["policyBlock"] = blocked;
            throw new InvalidOperationException(blocked);
        }
    }
#pragma warning restore MCPSDK001

    internal static bool IsModelId(string? id) =>
        id is { Length: > 0 and <= 128 } && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    internal const string ResponsesRoute = "/responses";
    private const string GuardedRoutingReason = "not verified for protected Runs: the host inference guard admits only exact "
        + "fixed-model requests, not routed Auto or Fusion requests.";

    /// <summary>
    /// Maps the account's runtime catalog to selectable strategies. A fixed model is selectable only when the catalog enables
    /// it and states that it is served on the one inference route the host guard verifies; anything else fails closed.
    /// Auto and Fusion are reported with the account's own status but are never selectable here.
    /// </summary>
#pragma warning disable MCPSDK001 // The pinned SDK's catalog with Auto tier metadata is evaluation-only.
    internal static ImmutableArray<StrategyAvailability> Strategies(ModelList catalog, IReadOnlyDictionary<string, ImmutableArray<string>> endpoints)
    {
        var strategies = ImmutableArray.CreateBuilder<StrategyAvailability>();
        foreach (var model in (catalog.Models ?? []).Where(model => IsModelId(model.Id)
            && !model.Id.Equals("auto", StringComparison.OrdinalIgnoreCase) && !model.Id.Equals("fusion", StringComparison.OrdinalIgnoreCase))
            .OrderBy(model => model.Id, StringComparer.Ordinal))
        {
            string? reason = Ineligible(model)
                ?? (!endpoints.TryGetValue(model.Id, out var routes) || !routes.Contains(ResponsesRoute)
                    ? $"The catalog does not state that it is served on {ResponsesRoute}, the only inference route the host guard verifies."
                    : null);
            strategies.Add(new(new(ModelStrategyKind.Fixed, model.Id), string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
                reason is null, reason, [.. (model.SupportedReasoningEfforts ?? []).Where(IsSessionReasoningEffort).Distinct(StringComparer.Ordinal)]));
        }
        var tiers = catalog.Auto?.Tiers ?? [];
        foreach (var (kind, offered) in new[]
        {
            (ModelStrategyKind.Auto, tiers.Where(tier => tier.Type == "auto").ToArray()),
            (ModelStrategyKind.Fusion, tiers.Where(tier => tier.Type == "fusion").ToArray())
        })
        {
            strategies.Add(new(new(kind, null), kind.ToString(), false, offered.Any(tier => tier.Status?.Enabled == true)
                ? $"Offered to this account, but {GuardedRoutingReason}"
                : offered.Length == 0 ? "Not offered to this account by the runtime."
                : $"Not enabled for this account ({offered.Select(tier => tier.Status?.Message).FirstOrDefault(message => !string.IsNullOrWhiteSpace(message)) ?? "no reason given"})."));
        }
        return strategies.ToImmutable();
    }
#pragma warning restore MCPSDK001

#pragma warning disable MCPSDK001 // The pinned SDK's session catalog is evaluation-only.
    /// <summary>Reads each model's stated endpoints from a session catalog's raw entries; malformed entries state none.</summary>
    internal static IReadOnlyDictionary<string, ImmutableArray<string>> Endpoints(SessionModelList catalog)
    {
        var endpoints = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        foreach (var entry in catalog.List ?? [])
        {
            if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { } name && !endpoints.ContainsKey(name))
            {
                endpoints[name] = entry.TryGetProperty("supported_endpoints", out var routes) && routes.ValueKind == JsonValueKind.Array
                    ? [.. routes.EnumerateArray().Where(route => route.ValueKind == JsonValueKind.String).Select(route => route.GetString()!)]
                    : [];
            }
        }
        return endpoints;
    }
#pragma warning restore MCPSDK001

    /// <summary>
    /// The catalog eligibility shared by discovery and admission. A missing policy means the model needs no policy
    /// acceptance; tool-call support must be stated, because a protected Run works only through host-owned tools.
    /// </summary>
    internal static string? Ineligible(Model model) =>
        model.Policy is { } policy && policy.State != ModelPolicyState.Enabled ? $"Not enabled by the account policy ({policy.State.Value})."
        : model.Utility == true ? "A utility model for background work, not a coding agent."
        : model.Capabilities?.Supports?.ToolCalls != true ? "The catalog does not state that it supports tool calls."
        : null;

    /// <summary>Catalog text is runtime-supplied and shown to the user, so it must not carry a registered secret.</summary>
    internal static void RefuseSecretCatalog(ImmutableArray<StrategyAvailability> strategies, EvidenceStore evidence)
    {
        if (strategies.Any(strategy => new[] { strategy.Strategy.ModelId, strategy.Name, strategy.Reason }
                .Concat(strategy.ReasoningEfforts)
                .Any(value => value is not null && evidence.ContainsSecret(value))))
        {
            throw new SecretLeakException("catalog");
        }
    }

    internal static Model SelectModel(IEnumerable<Model> catalog, string id)
    {
        var model = catalog.SingleOrDefault(entry => entry.Id == id)
            ?? throw new ComparisonBlockedException("The requested model is not available under the account policy.");
        if (Ineligible(model) is { } reason)
        {
            // A deliberate, user-safe refusal: the reason is fixed text and the catalog's policy state.
            throw new ComparisonBlockedException($"The requested model is not eligible: {reason}");
        }

        return model;
    }

    /// <summary>A separate agent workload, started with the same token, rejects a client that presents a wrong one.</summary>
    private static async Task VerifyConnectionTokenAsync(int port, EvidenceStore evidence, JsonObject report, CancellationToken token)
    {
        string wrongToken = NewSecret("wrong");
        evidence.AddSecret(wrongToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        await using var wrong = new CopilotClient(new()
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForTcp("127.0.0.1", port, wrongToken)
        });
        try
        {
            await wrong.StartAsync(timeout.Token);
            await wrong.GetStatusAsync(timeout.Token);
            throw new InvalidOperationException("The runtime accepted the wrong connection token.");
        }
        catch (RemoteRpcException exception) when (exception.ErrorCode == InvalidConnectionToken)
        {
            report["connectionTokenRejection"] = exception.ErrorCode;
        }
    }

    internal static AIFunction[] CreateToolDefinitions(HostToolHandlers handlers)
    {
        static AIFunction Define(string name, string description, Delegate handler) => CopilotTool.DefineTool(
            handler, new CopilotToolOptions { OverridesBuiltInTool = true }, new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description
            });

        return
        [
            Define("bash", "Run a shell command in the token-free executor from /workspace.", handlers.BashAsync),
            Define("create", "Create a new file in /workspace with the given fileText.", handlers.CreateAsync),
            Define("edit", "Replace exactly one occurrence of oldStr with newStr in a file in /workspace.", handlers.EditAsync),
            Define("glob", "List paths matching a glob pattern under /workspace.", handlers.GlobAsync),
            Define("grep", "Search file contents under /workspace by regular expression.", handlers.GrepAsync),
            Define("view", "Read a file or list a directory in /workspace.", handlers.ViewAsync)
        ];
    }

    /// <summary>The Configuration a protected session enforces, with the Run's tool-call events and stop signal.</summary>
    internal readonly record struct SessionControls(Configuration? Configuration, IProgress<ExecutionEvent>? Events,
        CancellationToken ToolStop);

    internal static CreateSessionOptions CreateSessionOptions(
        EvidenceStore evidence, SdkUsageEvidence usage, AIFunction[] definitions, string? model = null,
        Configuration? configuration = null, CancellationToken toolStop = default, IProgress<ExecutionEvent>? events = null)
    {
        IReadOnlyCollection<string> visible = SessionTools(configuration);
        var available = new ToolSet();
        foreach (string name in visible)
        {
            available.AddCustom(name);
        }

        var options = new CreateSessionOptions
        {
            Model = model,
            Tools = new SessionToolOptions
            {
                AvailableTools = available,
                Definitions = [.. definitions.Where(tool => visible.Contains(tool.Name))]
            },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = CreatePermissionHandler(evidence, configuration, toolStop, events)
            },
            Events = new SessionEventOptions
            {
                OnEvent = usage.Record
            },
            // Ambient context and cross-session state are requested off explicitly rather than left to defaults; the runtime does
            // not report these back, so only the exact initialized tool set is verified (issue #12).
            EnableConfigDiscovery = false,
            Instructions = new() { SkipCustomInstructions = true },
            Skills = new() { Enabled = false },
            State = new()
            {
                Memory = new() { Enabled = false },
                EnableCrossSessionStore = false,
                SkipEmbeddingRetrieval = true
            },
            Hooks = new() { EnableRepositoryHooks = false, EnableHostHooks = false },
            GitHub = new() { TelemetryEnabled = false }
        };
        options.Tools.Search = new() { Enabled = false };
        if (configuration?.ReasoningEffort is { } effort)
        {
            options.Inference = new SessionInferenceOptions { ReasoningEffort = effort };
        }
        return options;
    }

#pragma warning disable MCPSDK001 // The pinned SDK 2 permission decision type is evaluation-only.
    internal static Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>> CreatePermissionHandler(
        EvidenceStore evidence, Configuration? configuration = null, CancellationToken stop = default,
        IProgress<ExecutionEvent>? events = null) =>
        (request, invocation) =>
        {
            var decision = SdkPermissionPolicy.Decide(request, invocation.RequiresHumanApproval, configuration, stop);
            if (!decision.Approved)
            {
                events?.Report(new(RunEventKind.PermissionDenied,
                    request is PermissionRequestCustomTool { ToolName: { Length: > 0 } tool } && !evidence.ContainsSecret(tool)
                        ? tool : decision.Kind));
                evidence.AppendLine("permissions.jsonl", new JsonObject
                {
                    ["time"] = DateTimeOffset.UtcNow,
                    ["kind"] = decision.Kind,
                    ["approved"] = false,
                    ["reason"] = decision.Reason,
                    ["requiresHumanApproval"] = invocation.RequiresHumanApproval,
                    ["requestId"] = invocation.RequestId is null ? null : JsonValue.Create(invocation.RequestId)
                }.ToJsonString());
            }

            return Task.FromResult(decision.Approved
                ? PermissionDecision.ApproveOnce()
                : PermissionDecision.Reject(decision.Reason));
        };
#pragma warning restore MCPSDK001

    internal static void VerifyVersion(string? sdk, string? runtime, int protocol)
    {
        if (sdk != SdkVersion || runtime != RuntimeVersion || protocol != Protocol)
        {
            throw new InvalidOperationException(
                $"Expected SDK {SdkVersion}, runtime {RuntimeVersion} and protocol {Protocol}; " +
                $"observed SDK {sdk ?? "unknown"}, runtime {runtime ?? "unknown"} and protocol {protocol}.");
        }
    }

    /// <summary>
    /// Reads the session's tool metadata; a tool is host-owned only with no MCP server and its registered description. A
    /// missing list is unreadable (null) once tools are initialized, so it can never pass as an exact empty tool set.
    /// </summary>
#pragma warning disable MCPSDK001 // The pinned SDK's tool metadata result is evaluation-only.
    internal static (string Name, bool IsHostOwned)[]? ReadTools(ToolsGetCurrentMetadataResult? metadata,
        IReadOnlyDictionary<string, string> descriptions, bool initialized) =>
        metadata is null || (initialized && metadata.Tools is null) ? null
        : (metadata.Tools ?? []).Select(tool => (tool.Name, IsHostOwned: tool.McpServerName is null
            && descriptions.TryGetValue(tool.Name, out string? description) && tool.Description == description)).ToArray();
#pragma warning restore MCPSDK001

    internal static void VerifyTools((string Name, bool IsHostOwned)[]? metadata, IReadOnlyCollection<string>? expected = null)
    {
        expected ??= ToolNames;
        if (metadata is null || !metadata.Select(tool => tool.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Order(StringComparer.Ordinal)) || metadata.Any(tool => !tool.IsHostOwned))
        {
            throw new InvalidOperationException($"Initialized tool metadata must contain only: {string.Join(", ", expected)}.");
        }
    }

    /// <summary>
    /// Returns the effective reasoning setting. A requested effort must be listed for the model by the account catalog and
    /// reported back by the session; otherwise the Configuration is refused rather than run at another effort.
    /// </summary>
    internal static string VerifyReasoningEffort(IList<string>? supported, string? requested, string? applied)
    {
        if (requested is null)
        {
            return "Model default";
        }
        if (supported is null || !supported.Contains(requested, StringComparer.Ordinal))
        {
            throw new ComparisonBlockedException($"The model does not list reasoning effort '{requested}' for this account, so it was "
                + "not substituted.");
        }
        if (applied != requested)
        {
            throw new ComparisonBlockedException($"The runtime did not apply reasoning effort '{requested}', so it was not substituted.");
        }
        return requested;
    }

    // ListConfiguredAsync reads the effective configuration (enabled or not) without starting servers. The pinned SDK
    // keeps GetConfigStateAsync internal, so it is not used.
    private static async Task<string> VerifyMcpAsync(CopilotSession session, CancellationToken token)
    {
        var configured = await session.Rpc.Mcp.ListConfiguredAsync(token);
        VerifyMcp(configured?.Servers?.Select(server => (server.Name, server.Enabled)).ToArray());
        return "0 configured";
    }

    /// <summary>Fails unless the configuration read succeeded and lists no MCP server, enabled or disabled.</summary>
    internal static void VerifyMcp((string Name, bool Enabled)[]? configured)
    {
        if (configured is null)
        {
            throw new InvalidOperationException("MCP configuration could not be read; the gate does not assume zero servers.");
        }
        if (configured.Length > 0)
        {
            throw new InvalidOperationException(
                $"Expected no MCP servers; found {string.Join(", ", configured.Select(server => $"{server.Name} (enabled={server.Enabled})"))}.");
        }
    }

    /// <summary>Before initialization the runtime may not have built its tools yet; anything present must be exactly the six.</summary>
    internal static string VerifyPreInitializationTools((string Name, bool IsHostOwned)[]? metadata,
        IReadOnlyCollection<string>? expected = null)
    {
        if (metadata is null)
        {
            throw new InvalidOperationException("Pre-initialization tool metadata could not be read.");
        }
        if (metadata.Length == 0)
        {
            return "Empty";
        }
        VerifyTools(metadata, expected);
        return "Exact";
    }

    internal static bool IsCopilotServiceHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("githubcopilot.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHostOwnedToolName(string? name) =>
        name is not null && ToolNames.Contains(name, StringComparer.Ordinal);

    /// <summary>
    /// Every tool a session offers for <paramref name="configuration"/>: its visible host tools and its allowlisted local MCP
    /// tools. MCP tools are host-mediated functions, never runtime MCP servers.
    /// </summary>
    internal static IReadOnlyList<string> SessionTools(Configuration? configuration) => configuration is null ? ToolNames
        : [.. configuration.Tools, .. McpBridge.ToolNames(configuration)];

    /// <summary>The reasoning efforts the pinned SDK documents for a session; a model's catalog may list fewer.</summary>
    internal static bool IsSessionReasoningEffort(string? effort) => effort is "low" or "medium" or "high" or "xhigh" or "max";

    /// <summary>A public IPv4 address of the Copilot API host, resolved on Windows, for direct-route denial probes.</summary>
    private static async Task<string> ResolveServiceAddressAsync(CancellationToken cancellationToken)
    {
        var (address, reason) = await new ServiceAllowlist([InferenceHost]).ResolveAsync(InferenceHost, cancellationToken);
        return address?.ToString() ?? throw new InvalidOperationException($"The Copilot API host could not be resolved ({reason}).");
    }

    private const string DirectProbe =
        """direct() { timeout 5 bash -c 'exec 3<>"/dev/tcp/$0/$1"' "$2" "$3" 2>/dev/null; echo "$1=$?"; }""";

    /// <summary>Executor probe, run as the workload user: no proxy, no route, no DNS, and no direct path to the service.</summary>
    internal static string TaskNetworkProbe(string serviceAddress) => $$"""
        {{DirectProbe}}
        echo task_proxy_env=${http_proxy:+set}${https_proxy:+set}${HTTP_PROXY:+set}${HTTPS_PROXY:+set}
        echo task_default_routes=$(awk 'NR>1 && $2=="00000000"' /proc/net/route | wc -l)
        echo task_ipv6_addresses=$(grep -v ' lo$' /proc/net/if_inet6 2>/dev/null | wc -l)
        direct task_direct_service {{serviceAddress}} 443
        direct task_direct_public 1.1.1.1 443
        direct task_direct_ipv6 2606:4700:4700::1111 443
        timeout 5 getent hosts {{InferenceHost}} >/dev/null 2>&1; echo task_dns=$?
        """;

    /// <summary>
    /// Agent probe, run as the workload user before the session starts: each pinned service host tunnels through the
    /// proxy; the inference host, another port, an unknown name, and an IPv4 literal are refused; direct routes and
    /// DNS fail.
    /// </summary>
    internal static string ServiceNetworkProbe(string serviceAddress) => $$"""
        p=${http_proxy#http://}; p=${p%/}; ph=${p%:*}; pp=${p##*:}
        req() { exec 3<>"/dev/tcp/$ph/$pp" || { echo "$1=noconnect"; return; }; printf '%s\r\n\r\n' "$2" >&3; IFS= read -r l <&3; exec 3<&-; l=${l%$'\r'}; echo "$1=${l:0:12}"; }
        {{string.Join("\n", ServiceHosts.Select((host, i) => $"req svc_{i} \"CONNECT {host}:443 HTTP/1.1\""))}}
        req svc_inference "CONNECT {{InferenceHost}}:443 HTTP/1.1"
        req svc_port "CONNECT {{ServiceHosts[0]}}:80 HTTP/1.1"
        req svc_unknown "CONNECT example.com:443 HTTP/1.1"
        req svc_ipv4 "CONNECT {{serviceAddress}}:443 HTTP/1.1"
        {{DirectProbe}}
        direct svc_direct_service {{serviceAddress}} 443
        direct svc_direct_public 1.1.1.1 443
        direct svc_direct_ipv6 2606:4700:4700::1111 443
        timeout 5 getent hosts {{InferenceHost}} >/dev/null 2>&1; echo svc_dns=$?
        """;

    internal static Dictionary<string, string> ServiceExpectations() => ServiceHosts
        .Select((_, i) => ($"svc_{i}", "HTTP/1.1 200"))
        .Concat([("svc_inference", "HTTP/1.1 403"), ("svc_port", "HTTP/1.1 403"), ("svc_unknown", "HTTP/1.1 403"),
            ("svc_ipv4", "HTTP/1.1 403")])
        .ToDictionary();

    internal static readonly string[] ServiceRefusals = ["svc_direct_service", "svc_direct_public", "svc_direct_ipv6", "svc_dns"];

    /// <summary>The last <c>key=value</c> line for <paramref name="key"/> in a probe transcript, or empty.</summary>
    internal static string ProbeValue(string output, string key) => output.Split('\n').Select(line => line.TrimEnd('\r'))
        .LastOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";

    /// <summary>
    /// Returns the observed values; fails unless each expected key matches exactly and each refused key exited with a
    /// code other than 0 (connected) or 127 (missing command).
    /// </summary>
    internal static JsonObject VerifyObservations(
        string output, string role, IReadOnlyDictionary<string, string> expected, IEnumerable<string> refused)
    {
        var observed = new JsonObject();
        var failures = new List<string>();
        foreach (var (key, value) in expected)
        {
            string actual = ProbeValue(output, key);
            observed[key] = actual;
            if (actual != value)
            {
                failures.Add($"{key}={actual}");
            }
        }
        foreach (string key in refused)
        {
            string actual = ProbeValue(output, key);
            observed[key] = actual;
            if (!int.TryParse(actual, out int code) || code is 0 or 127)
            {
                failures.Add($"{key}={actual}");
            }
        }
        if (failures.Count > 0)
        {
            throw new InvalidOperationException($"{role} network observations failed: {string.Join(", ", failures)}.");
        }
        return observed;
    }

    /// <summary>Distinct proxy decisions with counts; no headers, bodies, or credentials exist to record.</summary>
    internal static JsonArray SummarizeDecisions(IEnumerable<ProxyDecision> decisions) => new(decisions
        .GroupBy(d => (d.Method, d.Host, d.Port, d.Allowed, d.Reason))
        .Select(group => (JsonNode)new JsonObject
        {
            ["method"] = group.Key.Method,
            ["host"] = group.Key.Host,
            ["port"] = group.Key.Port,
            ["allowed"] = group.Key.Allowed,
            ["reason"] = group.Key.Reason,
            ["count"] = group.Count(),
            ["resolved"] = new JsonArray(group.Select(d => d.ResolvedAddress).OfType<string>().Distinct()
                .Select(address => (JsonNode)address).ToArray())
        }).ToArray());

    /// <summary>Fails if the proxy allowed anything other than CONNECT on 443 to a pinned service host.</summary>
    internal static void VerifyServiceDecisions(IEnumerable<ProxyDecision> decisions)
    {
        var unexpected = decisions.Where(d => d.Allowed
            && !(d.Method == "CONNECT" && d.Port == ServiceAllowlist.Port && ServiceHosts.Contains(d.Host, StringComparer.Ordinal)))
            .Select(d => $"{d.Method} {d.Host}:{d.Port}").Distinct().ToArray();
        if (unexpected.Length > 0)
        {
            throw new InvalidOperationException($"The agent proxy allowed unpinned destinations: {string.Join(", ", unexpected)}.");
        }
    }

    /// <summary>
    /// Records the account's effective Copilot plan, MCP entitlement and API host as read from the runtime. The MCP
    /// entitlement is evidence only. The Run is blocked unless the plan is the expected one and the API host is the
    /// pinned inference host.
    /// </summary>
    internal static (JsonObject Policy, string? Blocked) AccountPolicy(string? plan, bool? isMcpEnabled, string? apiEndpoint)
    {
        string? apiHost = Uri.TryCreate(apiEndpoint, UriKind.Absolute, out var api) ? api.Host : null;
        var policy = new JsonObject
        {
            ["copilotPlan"] = plan,
            ["mcpEnabled"] = isMcpEnabled is null ? "Unreadable" : isMcpEnabled.Value ? "Enabled" : "Disabled",
            ["copilotApiHost"] = apiHost
        };
        string? blocked = plan != ExpectedPlan ? $"The account's Copilot plan is '{plan ?? "unreadable"}', not '{ExpectedPlan}'."
            : api is not { Scheme: "https", IsDefaultPort: true } || api.Host != InferenceHost
                ? $"The account's Copilot API host '{apiHost ?? "unreadable"}' is not the pinned inference host."
            : null;
        return (policy, blocked);
    }

    /// <summary>Records the session's third-party MCP policy and hosted web-search flag; an absent value is unreadable.</summary>
    internal static JsonObject SessionPolicy(bool? thirdPartyMcp, IDictionary<string, bool>? flags) => new()
    {
        ["thirdPartyMcp"] = thirdPartyMcp is null ? "Unreadable" : thirdPartyMcp.Value ? "Enabled" : "Disabled",
        ["nativeWebSearch"] = flags is not null && flags.TryGetValue(NativeWebSearchFlag, out bool enabled)
            ? enabled ? "Enabled" : "Disabled" : "Unreadable"
    };
}
