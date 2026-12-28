using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

internal static class SdkRuntimeGate
{
    private const string SdkVersion = "2.0.16";
    private const string RuntimeVersion = "1.0.129";
    private const int Protocol = 4;
    private const string ArchiveName = $"github-copilot-{RuntimeVersion}-linux-x64.tgz";
    private const string ArchiveSha256 = "1024a7b2e52576173bb07773a19078d38500110f46d72ec6b167de18020f9e03";
    private const string GitHubTokenVariable = "COPILOT_GITHUB_TOKEN";
    private const int InvalidConnectionToken = -32002;
    private static readonly string[] ToolNames = ["bash", "create", "edit", "glob", "grep", "view"];

    /// <summary>Returns null when MXC can enforce the role policies; replaced in tests.</summary>
    internal static Func<string?> UnsupportedReason { get; set; } = TaskNetworkPolicy.GetUnsupportedReason;

    public static Task<int> RunAsync(CancellationToken cancellationToken, string? model = null) =>
        RunCoreAsync(cancellationToken, model, live: false);

    public static Task<int> RunSlugifyAsync(string model, CancellationToken cancellationToken) =>
        RunCoreAsync(cancellationToken, model, live: true);

    private static string NewSecret(string prefix) =>
        prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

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

            if (string.IsNullOrWhiteSpace(githubToken) || githubToken.Length < 8 || githubToken.Any(char.IsWhiteSpace))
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

    internal static async Task<PreparedImage> PrepareImageAsync(string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        string archivePath = Path.Combine(directory, ArchiveName);
        using (var http = new HttpClient())
        await using (var source = await http.GetStreamAsync(
            $"https://github.com/github/copilot-cli/releases/download/v{RuntimeVersion}/{ArchiveName}", cancellationToken))
        await using (var target = File.Create(archivePath))
        {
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
        return await RunImages.PrepareAsync("sdk-agent.Dockerfile",
            [runtime, library, Path.Combine(images, "start-runtime"), Path.Combine(images, "drop-workload"), Path.Combine(images, "check-state")],
            "", "comparemodels-sdk-agent", Console.WriteLine, cancellationToken, runImageDirectory: directory);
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
        finally
        {
            executor.Dispose();
            report["executorContainerDeleted"] = true;
            report["executorSessionReleased"] = true;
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
        SdkSlugifyRun? run, RunLedger ledger)
    {
        // The credential-free agent needs no endpoint; TEST-NET-1 is unroutable, so the proxy permits nothing reachable.
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]));
        var network = TaskNetworkPolicy.Allowlisted(proxy.ProxyUri);
        report["agentNetwork"] = "MXC WSLc: direct egress, ingress and host loopback denied; app-owned allowlist proxy";
        report["agentTransport"] = "stdio relay to a single-accept loopback listener; no port mapping";
        string storage = paths.SessionStorage("agent");
        TimeSpan lifetime = TimeSpan.FromMinutes(run is null ? 10 : run.RunTimeoutMinutes + 10);
        var agent = await MxcAgent.StartAsync(image, network, $"{ledger.RunId}-agent", storage,
            githubToken is null ? [connectionToken] : [connectionToken, githubToken], lifetime, cancellationToken, ledger);
        try
        {
            (report["agentPrivilege"], report["runtimeProcessPrivilege"]) = IsolationChecks.VerifyAgent(agent.Diagnostics);
            report["agentMounts"] = new JsonArray();
            report["runtimeProcessVisibility"] = await IsolationChecks.VerifyProcessVisibilityAsync(executor, cancellationToken);
            await VerifySessionAsync(agent.Port, sdk, connectionToken, evidence, report, definitions, cancellationToken, model, run);
            if (model is not null)
            {
                report["stage"] = "AgentCleanup";
            }
        }
        finally
        {
            await agent.DisposeAsync();
            report["agentContainerDeleted"] = true;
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
    }

#pragma warning disable MCPSDK001 // The pinned SDK's actual initialized tool metadata is evaluation-only.
    private static async Task VerifySessionAsync(
        int port, string? sdk, string connectionToken, EvidenceStore evidence, JsonObject report,
        AIFunction[] definitions, CancellationToken cancellationToken, string? model, SdkSlugifyRun? run)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var client = new CopilotClient(new()
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForTcp("127.0.0.1", port, connectionToken)
        });
        await client.StartAsync(token);
        var status = await client.GetStatusAsync(token);
        report["runtime"] = status.Version;
        report["protocol"] = status.ProtocolVersion;
        VerifyVersion(sdk, status.Version, status.ProtocolVersion);

        if (model is not null)
        {
            await VerifyCatalogAsync(client, model, report, token);
        }
        else
        {
            if ((await client.GetAuthStatusAsync(token)).IsAuthenticated)
            {
                throw new InvalidOperationException("The synthetic runtime unexpectedly reports authentication.");
            }
            report["authentication"] = "Absent";
        }

        var usage = new SdkUsageEvidence(evidence, run is null ? null : model);
        var descriptions = definitions.ToDictionary(tool => tool.Name, tool => tool.Description, StringComparer.Ordinal);
        await using (var session = await client.CreateSessionAsync(CreateSessionOptions(evidence, usage, definitions, model), token))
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
                report["stage"] = "ToolMetadata";
            }

            (string Name, bool IsHostOwned)[]? ReadTools(ToolsGetCurrentMetadataResult? metadata) => metadata is null ? null
                : (metadata.Tools ?? []).Select(tool => (tool.Name, IsHostOwned: tool.McpServerName is null
                    && descriptions.TryGetValue(tool.Name, out string? description) && tool.Description == description)).ToArray();

            report["mcpBeforeInitialization"] = await VerifyMcpAsync(session, token);
            report["toolsBeforeInitialization"] =
                VerifyPreInitializationTools(ReadTools(await session.Rpc.Tools.GetCurrentMetadataAsync(token)));
            await session.Rpc.Tools.InitializeAndValidateAsync(token);
            var tools = ReadTools(await session.Rpc.Tools.GetCurrentMetadataAsync(token));
            report["tools"] = new JsonArray(tools?.Select(tool => (JsonNode?)tool.Name).ToArray() ?? []);
            VerifyTools(tools);
            report["mcpAfterInitialization"] = await VerifyMcpAsync(session, token);
            // Confirmation only: listing materialized servers may start servers on a cache miss, so it runs after the
            // configuration reads have shown none exist.
            var materialized = await session.Rpc.Mcp.ListAsync(token);
            if (materialized?.Servers is not { Count: 0 })
            {
                throw new InvalidOperationException("MCP confirmation: the session reports materialized MCP servers.");
            }
            report["mcpMaterialized"] = 0;
            token.ThrowIfCancellationRequested();
            if (run is not null)
            {
                await run.ExecuteAsync(session, model!, descriptions.Keys);
            }
        }

        usage.ThrowIfFailed();
        if (model is null)
        {
            if (usage.ModelCalls != 0)
            {
                throw new InvalidOperationException("The credential-free gate observed a model request.");
            }
            report["modelRequests"] = 0;
            report["githubCredential"] = "Not provided";
        }
        run?.RecordUsage(usage);
    }

    private static async Task VerifyCatalogAsync(CopilotClient client, string model, JsonObject report, CancellationToken token)
    {
        report["stage"] = "Authentication";
        var status = await client.GetAuthStatusAsync(token);
        var identity = await client.Rpc.Account.GetCurrentAuthAsync(token);
        if (!status.IsAuthenticated || identity.AuthInfo?.EnvVar != GitHubTokenVariable)
        {
            throw new InvalidOperationException("The runtime did not verify the configured credential source.");
        }
        report["authentication"] = GitHubTokenVariable;
        report["stage"] = "ModelCatalog";
        var selected = SelectModel(await client.ListModelsAsync(token), model);
        report["modelMultiplier"] = selected.Billing?.Multiplier;
        report["stage"] = "SessionCreation";
    }
#pragma warning restore MCPSDK001

    internal static Model SelectModel(IEnumerable<Model> catalog, string id)
    {
        var model = catalog.SingleOrDefault(entry => entry.Id == id);
        if (model is null || (model.Policy is { } policy && policy.State != ModelPolicyState.Enabled))
        {
            throw new InvalidOperationException("The requested model is not available under the account policy.");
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

    internal static CreateSessionOptions CreateSessionOptions(
        EvidenceStore evidence, SdkUsageEvidence usage, AIFunction[] definitions, string? model = null)
    {
        var available = new ToolSet();
        foreach (string name in ToolNames)
        {
            available.AddCustom(name);
        }

        return new CreateSessionOptions
        {
            Model = model,
            Tools = new SessionToolOptions
            {
                AvailableTools = available,
                Definitions = definitions
            },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = CreatePermissionHandler(evidence)
            },
            Events = new SessionEventOptions
            {
                OnEvent = usage.Record
            }
        };
    }

#pragma warning disable MCPSDK001 // The pinned SDK 2 permission decision type is evaluation-only.
    internal static Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>> CreatePermissionHandler(
        EvidenceStore evidence) =>
        (request, invocation) =>
        {
            var decision = SdkPermissionPolicy.Decide(request, invocation.RequiresHumanApproval);
            if (!decision.Approved)
            {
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

    internal static void VerifyTools((string Name, bool IsHostOwned)[]? metadata)
    {
        if (metadata is null || !metadata.OrderBy(tool => tool.Name, StringComparer.Ordinal).Select(tool => tool.Name)
                .SequenceEqual(ToolNames) || metadata.Any(tool => !tool.IsHostOwned))
        {
            throw new InvalidOperationException($"Initialized tool metadata must contain only: {string.Join(", ", ToolNames)}.");
        }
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
    internal static string VerifyPreInitializationTools((string Name, bool IsHostOwned)[]? metadata)
    {
        if (metadata is null)
        {
            throw new InvalidOperationException("Pre-initialization tool metadata could not be read.");
        }
        if (metadata.Length == 0)
        {
            return "Empty";
        }
        VerifyTools(metadata);
        return "Exact";
    }

    internal static bool IsCopilotServiceHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("githubcopilot.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHostOwnedToolName(string? name) =>
        name is not null && ToolNames.Contains(name, StringComparer.Ordinal);
}
