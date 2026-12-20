using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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
    private const string ToolDescription = "Non-executable SDK gate declaration.";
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
            await VerifyInContainerAsync(paths, image, sdk, connectionToken, evidence, report, token);
            Directory.Delete(paths.Work, recursive: true);
            report["cleanup"] = "Complete";
            token.ThrowIfCancellationRequested();
            report["outcome"] = "Passed";
        }
        catch (Exception exception)
        {
            report["reason"] = evidence.ContainsSecret(exception.Message) ? $"{exception.GetType().Name}: secret redacted" : exception.Message;
            GateRunner.TryDelete(paths.Work, Console.Error.WriteLine);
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

    private static async Task VerifyInContainerAsync(
        RunPaths paths, PreparedImage image, string? sdk, string connectionToken, EvidenceStore evidence,
        JsonObject report, CancellationToken cancellationToken)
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
                string? runningImage = Wsl.Inspect(container).GetProperty("Image").GetString();
                if (runningImage != image.ImageId)
                {
                    throw new InvalidOperationException($"Agent container image {runningImage} does not match {image.ImageId}.");
                }

                using var relay = (await Wsl.StartWorkloadAsync(container,
                    ["/usr/bin/socat", $"TCP-LISTEN:{AgentRuntime.ContainerPort},fork,reuseaddr", $"TCP:127.0.0.1:{AgentRuntime.CliPort}"],
                    null, null, cancellationToken)).Process;
                using var runtime = (await Wsl.StartWorkloadAsync(container, ["/opt/copilot/start-runtime"],
                    $"listening on port {AgentRuntime.CliPort}", [connectionToken], cancellationToken)).Process;
                await VerifySessionAsync(port, sdk, connectionToken, evidence, report, cancellationToken);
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
        CancellationToken cancellationToken)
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
        await using (var session = await client.CreateSessionAsync(CreateSessionOptions(evidence, usage), token))
        {
            await session.Rpc.Tools.InitializeAndValidateAsync(token);
            var metadata = await session.Rpc.Tools.GetCurrentMetadataAsync(token);
            var tools = metadata?.Tools?.Select(tool =>
                (tool.Name, IsHostOwned: tool.McpServerName is null && tool.Description == ToolDescription)).ToArray();
            report["tools"] = new JsonArray(tools?.Select(tool => (JsonNode?)tool.Name).ToArray() ?? []);
            VerifyTools(tools);
        }

        usage.ThrowIfFailed();
    }
#pragma warning restore MCPSDK001

    internal static CreateSessionOptions CreateSessionOptions(EvidenceStore evidence, SdkUsageEvidence usage)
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
                Definitions = ToolNames.Select(name => CopilotTool.DefineTool(
                    (Func<string>)(() => throw new InvalidOperationException("The SDK gate does not execute tools.")),
                    new CopilotToolOptions { OverridesBuiltInTool = true },
                    new AIFunctionFactoryOptions { Name = name, Description = ToolDescription }))
                    .ToArray()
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
