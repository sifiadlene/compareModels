using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.WSL.Containers;
using WslContainerFeasibility;

namespace IsolatedCopilotRun;

internal static class SdkRuntimeGate
{
    private const string SdkVersion = "2.0.16";
    private const string RuntimeVersion = "1.0.129";
    private const int Protocol = 4;
    private const int RuntimePort = 3000;
    private const ushort AgentPort = 8080;
    private const string ArchiveName = $"github-copilot-{RuntimeVersion}-linux-x64.tgz";
    private const string ArchiveSha256 = "1024a7b2e52576173bb07773a19078d38500110f46d72ec6b167de18020f9e03";
    private const string RuntimeExecutable = "/opt/copilot/copilot-runtime";
    private const string GitHubTokenVariable = "COPILOT_GITHUB_TOKEN";
    private const int InvalidConnectionToken = -32002;
    private static readonly string[] ToolNames = ["bash", "create", "edit", "glob", "grep", "view"];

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
            report["wsl"] = await WslFixtureRunner.ReadWslVersionAsync(token);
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
                model, githubToken, run);
            if (run is not null)
            {
                await run.EvaluateAsync(executor);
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
        SdkSlugifyRun? run)
    {
        string name = $"cmsdk-exec-{Guid.NewGuid():N}"[..21];
        Directory.CreateDirectory(paths.Workspace);
        using var wsl = Wsl.StartSession(name, paths.SessionStorage("executor"));
        try
        {
            await Wsl.LoadImageAsync(wsl, executorImage, cancellationToken);
            using var executor = Wsl.CreateRoleContainer(wsl, executorImage, name, ContainerNetworkingMode.None,
                [new ContainerVolume(paths.Workspace, PermissionPolicy.Workspace, false)]);
            try
            {
                report["executorPrivilege"] = await VerifyContainerAsync(executor, name, executorImage, ContainerNetworkingMode.None,
                    IsolationChecks.ExecutorDrop, hasWorkspace: true, cancellationToken);
                report["executorImage"] = executorImage.ImageId;
                report["executorNetwork"] = "none";
                report["executorMounts"] = new JsonArray(PermissionPolicy.Workspace);
                var handlers = HostToolHandlers.ForExecutor(executor, evidence);
                var definitions = CreateToolDefinitions(handlers);
                await VerifyInAgentAsync(paths, agentImage, executor, sdk, connectionToken, evidence, report, definitions,
                    cancellationToken, model, githubToken, run);
                if (model is not null)
                {
                    report["stage"] = "ExecutorCleanup";
                    return;
                }

                await VerifyLocalDispatchAsync(definitions, paths.Workspace, cancellationToken);
                report["executorLocalDispatch"] = "Passed";

                using var control = Wsl.CreateRoleContainer(wsl, executorImage, $"{name}-bridge", ContainerNetworkingMode.Bridged,
                    [new ContainerVolume(paths.Workspace, PermissionPolicy.Workspace, false)]);
                try
                {
                    report["bridgedExecutorPrivilege"] = await VerifyContainerAsync(control, name, executorImage,
                        ContainerNetworkingMode.Bridged, IsolationChecks.ExecutorDrop, hasWorkspace: true, cancellationToken);
                    report["executorNetworking"] = await IsolationChecks.VerifyExecutorNetworkingAsync(executor, control, cancellationToken);
                }
                finally
                {
                    DeleteContainer(control);
                }

                const string timeoutMarker = "sdk-gate-timeout.txt";
                var timedOut = await handlers.BashAsync(
                    $"setsid /bin/sh -c 'printf started > {timeoutMarker} && exec sleep 300' & sleep 300", 2, cancellationToken);
                var survivors = await Wsl.ProbeAsync(executor, ["/bin/sh", "-c", Wsl.CountWorkloadProcesses], cancellationToken);
                string marker = Path.Combine(paths.Workspace, timeoutMarker);
                if (timedOut is not { Status: "rejected", Reason: "timed out after 2 seconds" }
                    || !File.Exists(marker) || await File.ReadAllTextAsync(marker, cancellationToken) != "started"
                    || survivors.ExitCode != 0 || survivors.Output.Trim() != "0")
                {
                    throw new InvalidOperationException("Failed to verify executor workload teardown after timeout.");
                }

                report["executorTimeoutCleanup"] = "Detached workload started; no surviving workload process";
            }
            finally
            {
                DeleteContainer(executor);
                report["executorContainerDeleted"] = true;
            }
        }
        finally
        {
            wsl.Terminate();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Wsl.VerifySessionTerminatedAsync(name, cleanup.Token);
            report["executorSessionReleased"] = true;
        }
    }

    private static async Task<string> VerifyContainerAsync(
        Container container, string sessionName, PreparedImage image, ContainerNetworkingMode network, string dropWorkload, bool hasWorkspace,
        CancellationToken cancellationToken)
    {
        var inspection = Wsl.Inspect(container);
        string privilege = await IsolationChecks.VerifyRolePrivilegeAsync(
            container, inspection, sessionName, image, network, dropWorkload, cancellationToken);
        await Wsl.VerifyHostMountsAsync(container, inspection, hasWorkspace ? [$"{PermissionPolicy.Workspace} rw"] : [],
            cancellationToken);
        return privilege;
    }

    private static async Task VerifyLocalDispatchAsync(AIFunction[] definitions, string workspace, CancellationToken cancellationToken)
    {
        const string path = "sdk-gate.txt";
        const string text = "sdk-gate-executor";
        var create = definitions.Single(tool => tool.Name == "create");
        var view = definitions.Single(tool => tool.Name == "view");
        object? created = await create.InvokeAsync(new() { ["path"] = path, ["fileText"] = text }, cancellationToken);
        object? read = await view.InvokeAsync(new() { ["path"] = path }, cancellationToken);
        object? denied = await view.InvokeAsync(new() { ["path"] = "../outside.txt" }, cancellationToken);
        if (created is not JsonElement writeResult
            || writeResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web) is not { Status: "completed", ExitCode: 0 }
            || read is not JsonElement readResult
            || readResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web) != new HostToolResult("completed", text, 0, null)
            || denied is not JsonElement denyResult
            || denyResult.Deserialize<HostToolResult>(JsonSerializerOptions.Web)
                != new HostToolResult("rejected", "", null, "path outside /workspace")
            || await File.ReadAllTextAsync(Path.Combine(workspace, path), cancellationToken) != text)
        {
            throw new InvalidOperationException("Local SDK executor dispatch did not pass the write, read, and denial controls.");
        }
    }

    private static async Task VerifyInAgentAsync(
        RunPaths paths, PreparedImage image, Container executor, string? sdk, string connectionToken, EvidenceStore evidence,
        JsonObject report, AIFunction[] definitions, CancellationToken cancellationToken, string? model, string? githubToken,
        SdkSlugifyRun? run)
    {
        string name = $"cmsdk-{Guid.NewGuid():N}"[..18];
        using var wsl = Wsl.StartSession(name, paths.SessionStorage("agent"));
        int port = 0;
        try
        {
            await Wsl.LoadImageAsync(wsl, image, cancellationToken);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            using var container = Wsl.CreateRoleContainer(wsl, image, name, ContainerNetworkingMode.Bridged, [],
            [
                new ContainerPortMapping((ushort)port, AgentPort, PortProtocol.TCP)
                {
                    WindowsAddress = new Windows.Networking.HostName("127.0.0.1")
                }
            ]);
            try
            {
                report["agentPrivilege"] = await VerifyContainerAsync(container, name, image, ContainerNetworkingMode.Bridged,
                    IsolationChecks.AgentDrop, hasWorkspace: false, cancellationToken);
                report["agentMounts"] = new JsonArray();
                using var relay = (await Wsl.StartWorkloadAsync(container,
                    ["/usr/bin/socat", $"TCP-LISTEN:{AgentPort},fork,reuseaddr", $"TCP:127.0.0.1:{RuntimePort}"],
                    null, null, cancellationToken)).Process;
                using var runtime = (await Wsl.StartWorkloadAsync(container,
                    githubToken is null ? ["/opt/copilot/start-runtime"] : ["/opt/copilot/start-runtime", "--authenticate"],
                    $"listening on port {RuntimePort}",
                    githubToken is null ? [connectionToken] : [connectionToken, githubToken], cancellationToken)).Process;
                report["runtimeProcessPrivilege"] = await IsolationChecks.VerifyRuntimePrivilegeAsync(container, RuntimeExecutable,
                    cancellationToken);
                report["runtimeProcessVisibility"] = await IsolationChecks.VerifyProcessVisibilityAsync(container, executor,
                    RuntimeExecutable, cancellationToken);
                await VerifySessionAsync(port, sdk, connectionToken, evidence, report, definitions, cancellationToken, model, run);
                if (model is not null)
                {
                    report["stage"] = "AgentCleanup";
                }
            }
            finally
            {
                DeleteContainer(container);
                report["agentContainerDeleted"] = true;
            }
        }
        finally
        {
            wsl.Terminate();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Wsl.VerifySessionTerminatedAsync(name, cleanup.Token);
            if (port != 0 && IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port))
            {
                throw new InvalidOperationException("The SDK runtime port is still listening after cleanup.");
            }
            if (report["agentContainerDeleted"]?.GetValue<bool>() == true)
            {
                report["agentCleanup"] = "Container deleted; session and port no longer active";
            }
        }
    }

    private static void DeleteContainer(Container container)
    {
        ContainerOperations.StopAndDeleteContainer(container);
        if (container.State != ContainerState.Deleted)
        {
            throw new InvalidOperationException("The SDK gate container was not deleted.");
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
        CopilotClient Connect(string secret) => new(new()
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForTcp("127.0.0.1", port, secret)
        });
        await using var client = Connect(connectionToken);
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
            await VerifyConnectionTokenAsync(Connect, connectionToken, sdk, evidence, report, token);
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

            await session.Rpc.Tools.InitializeAndValidateAsync(token);
            var metadata = await session.Rpc.Tools.GetCurrentMetadataAsync(token);
            var tools = metadata?.Tools?.Select(tool =>
                (tool.Name, IsHostOwned: tool.McpServerName is null
                    && descriptions.TryGetValue(tool.Name, out string? description) && tool.Description == description)).ToArray();
            report["tools"] = new JsonArray(tools?.Select(tool => (JsonNode?)tool.Name).ToArray() ?? []);
            VerifyTools(tools);
            token.ThrowIfCancellationRequested();
            if (run is not null)
            {
                await run.ExecuteAsync(session, model!, descriptions.Keys);
            }
        }

        usage.ThrowIfFailed();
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

    private static async Task VerifyConnectionTokenAsync(
        Func<string, CopilotClient> connect, string connectionToken, string? sdk, EvidenceStore evidence,
        JsonObject report, CancellationToken token)
    {
        string wrongToken = NewSecret("wrong");
        evidence.AddSecret(wrongToken);
        await using (var wrong = connect(wrongToken))
        {
            try
            {
                await wrong.StartAsync(token);
                await wrong.GetStatusAsync(token);
                throw new InvalidOperationException("The runtime accepted the wrong connection token.");
            }
            catch (RemoteRpcException exception) when (exception.ErrorCode == InvalidConnectionToken)
            {
                report["connectionTokenRejection"] = exception.ErrorCode;
            }
        }
        await using var reconnect = connect(connectionToken);
        await reconnect.StartAsync(token);
        var confirmed = await reconnect.GetStatusAsync(token);
        VerifyVersion(sdk, confirmed.Version, confirmed.ProtocolVersion);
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

    internal static bool IsHostOwnedToolName(string? name) =>
        name is not null && ToolNames.Contains(name, StringComparer.Ordinal);
}
