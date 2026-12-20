using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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
    private const string ArchiveName = $"github-copilot-{RuntimeVersion}-linux-x64.tgz";
    private const string ArchiveSha256 = "1024a7b2e52576173bb07773a19078d38500110f46d72ec6b167de18020f9e03";
    private static readonly string[] ToolNames = ["bash", "create", "edit", "glob", "grep", "view"];

    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var paths = new RunPaths(Path.Combine(IsolatedRun.RunsRoot, $"sdk-gate-{Guid.NewGuid():N}"));
        var evidence = new EvidenceStore(paths.Evidence);
        Console.WriteLine($"SDK gate evidence: {paths.Evidence}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        string connectionToken = GateRunner.NewSecret("conn");
        evidence.AddSecret(connectionToken);
        var report = new JsonObject { ["outcome"] = "Blocked", ["windows"] = Environment.OSVersion.Version.ToString() };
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
            var executor = await RunImages.PrepareTaskImageAsync("", "comparemodels-sdk-gate-executor", Console.WriteLine,
                token, paths.Work);
            await VerifyInContainersAsync(paths, image, executor, sdk, connectionToken, evidence, report, token);
            Directory.Delete(paths.Work, recursive: true);
            report["cleanup"] = "Complete";
            token.ThrowIfCancellationRequested();
            report["outcome"] = "Passed";
        }
        catch (Exception exception)
        {
            report["reason"] = evidence.ContainsSecret(exception.Message) ? $"{exception.GetType().Name}: secret redacted" : exception.Message;
            if (Directory.Exists(paths.Work))
            {
                report["workRetained"] = paths.Work;
            }
        }

        evidence.WriteJson("sdk-gate.json", report);
        Console.WriteLine($"SDK gate: {report["outcome"]} {report["reason"]}".TrimEnd());
        return report["outcome"]!.GetValue<string>() == "Passed" ? 0 : 1;
    }

    private static async Task<PreparedImage> PrepareImageAsync(string directory, CancellationToken cancellationToken)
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
            [runtime, library, Path.Combine(images, "start-runtime"), Path.Combine(images, "drop-workload")],
            "", "comparemodels-sdk-agent", Console.WriteLine, cancellationToken, runImageDirectory: directory);
    }

    private static async Task VerifyInContainersAsync(
        RunPaths paths, PreparedImage agentImage, PreparedImage executorImage, string? sdk, string connectionToken,
        EvidenceStore evidence, JsonObject report, CancellationToken cancellationToken)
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
                await VerifyContainerAsync(executor, executorImage, "none", hasWorkspace: true, cancellationToken);
                report["executorImage"] = executorImage.ImageId;
                report["executorNetwork"] = "none";
                report["executorMounts"] = new JsonArray(PermissionPolicy.Workspace);
                var definitions = CreateToolDefinitions(HostToolHandlers.ForExecutor(executor, evidence));
                await VerifyInAgentAsync(paths, agentImage, sdk, connectionToken, evidence, report, definitions, cancellationToken);
                await VerifyLocalDispatchAsync(definitions, cancellationToken);
                report["executorLocalDispatch"] = "Passed";
            }
            finally
            {
                ContainerOperations.StopAndDeleteContainer(executor);
            }
        }
        finally
        {
            wsl.Terminate();
        }
    }

    private static async Task VerifyContainerAsync(
        Container container, PreparedImage image, string network, bool hasWorkspace, CancellationToken cancellationToken)
    {
        var inspection = Wsl.Inspect(container);
        if (inspection.GetProperty("Image").GetString() != image.ImageId
            || inspection.GetProperty("HostConfig").GetProperty("NetworkMode").GetString() != network
            || inspection.GetProperty("Mounts").GetArrayLength() != (hasWorkspace ? 1 : 0))
        {
            throw new InvalidOperationException($"Invalid {network} container image, network, or mounts.");
        }

        // The pinned SDK's Inspect mount entries do not use the Docker Destination/RW schema.
        var mounts = await Wsl.ProbeAsync(container, ["/usr/bin/awk",
            "{for(i=7;i<=NF;i++) if($i==\"-\"){if($(i+1)==\"virtiofs\" || $(i+1)==\"9p\"){split($6,m,\",\"); print $5, m[1]} break}}",
            "/proc/self/mountinfo"], cancellationToken);
        if (mounts.ExitCode != 0 || mounts.Output.Trim() != (hasWorkspace ? $"{PermissionPolicy.Workspace} rw" : ""))
        {
            throw new InvalidOperationException($"Unexpected host shares in {network} container.");
        }
    }

    private static async Task VerifyLocalDispatchAsync(AIFunction[] definitions, CancellationToken cancellationToken)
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
                != new HostToolResult("rejected", "", null, "path outside /workspace"))
        {
            throw new InvalidOperationException("Local SDK executor dispatch did not pass the write, read, and denial controls.");
        }
    }

    private static async Task VerifyInAgentAsync(
        RunPaths paths, PreparedImage image, string? sdk, string connectionToken, EvidenceStore evidence,
        JsonObject report, AIFunction[] definitions, CancellationToken cancellationToken)
    {
        string name = $"cmsdk-{Guid.NewGuid():N}"[..18];
        using var wsl = Wsl.StartSession(name, paths.SessionStorage("agent"));
        try
        {
            await Wsl.LoadImageAsync(wsl, image, cancellationToken);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            using var container = Wsl.CreateRoleContainer(wsl, image, name, ContainerNetworkingMode.Bridged, [],
            [
                new ContainerPortMapping((ushort)port, AgentRuntime.ContainerPort, PortProtocol.TCP)
                {
                    WindowsAddress = new Windows.Networking.HostName("127.0.0.1")
                }
            ]);
            try
            {
                await VerifyContainerAsync(container, image, "bridge", hasWorkspace: false, cancellationToken);
                using var relay = (await Wsl.StartWorkloadAsync(container,
                    ["/usr/bin/socat", $"TCP-LISTEN:{AgentRuntime.ContainerPort},fork,reuseaddr", $"TCP:127.0.0.1:{AgentRuntime.CliPort}"],
                    null, null, cancellationToken)).Process;
                using var runtime = (await Wsl.StartWorkloadAsync(container, ["/opt/copilot/start-runtime"],
                    $"listening on port {AgentRuntime.CliPort}", [connectionToken], cancellationToken)).Process;
                await VerifySessionAsync(port, sdk, connectionToken, evidence, report, definitions, cancellationToken);
            }
            finally
            {
                ContainerOperations.StopAndDeleteContainer(container);
            }
        }
        finally
        {
            wsl.Terminate();
        }
    }

#pragma warning disable MCPSDK001 // The pinned SDK's actual initialized tool metadata is evaluation-only.
    private static async Task VerifySessionAsync(
        int port, string? sdk, string connectionToken, EvidenceStore evidence, JsonObject report,
        AIFunction[] definitions, CancellationToken cancellationToken)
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

        var usage = new SdkUsageEvidence(evidence);
        var descriptions = definitions.ToDictionary(tool => tool.Name, tool => tool.Description, StringComparer.Ordinal);
        await using (var session = await client.CreateSessionAsync(CreateSessionOptions(evidence, usage, definitions), token))
        {
            await session.Rpc.Tools.InitializeAndValidateAsync(token);
            var metadata = await session.Rpc.Tools.GetCurrentMetadataAsync(token);
            var tools = metadata?.Tools?.Select(tool =>
                (tool.Name, IsHostOwned: tool.McpServerName is null
                    && descriptions.TryGetValue(tool.Name, out string? description) && tool.Description == description)).ToArray();
            report["tools"] = new JsonArray(tools?.Select(tool => (JsonNode?)tool.Name).ToArray() ?? []);
            VerifyTools(tools);
        }

        usage.ThrowIfFailed();
    }
#pragma warning restore MCPSDK001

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
        EvidenceStore evidence, SdkUsageEvidence usage, AIFunction[] definitions)
    {
        var available = new ToolSet();
        foreach (string name in ToolNames)
        {
            available.AddCustom(name);
        }

        return new CreateSessionOptions
        {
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
