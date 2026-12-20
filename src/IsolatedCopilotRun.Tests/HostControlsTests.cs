using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitHub.Copilot;
using IsolatedCopilotRun;
using Sdk2Model = Microsoft.Copilot.Rpc.Model;
using Sdk2ModelPolicy = Microsoft.Copilot.Rpc.ModelPolicy;
using Sdk2ModelPolicyState = Microsoft.Copilot.Rpc.ModelPolicyState;
using Sdk2PermissionInvocation = Microsoft.Copilot.PermissionInvocation;
using Sdk2PermissionRequest = Microsoft.Copilot.PermissionRequest;
using Sdk2PermissionRequestCustomTool = Microsoft.Copilot.PermissionRequestCustomTool;
using Sdk2PermissionRequestMemory = Microsoft.Copilot.PermissionRequestMemory;
using Sdk2PermissionRequestMcp = Microsoft.Copilot.PermissionRequestMcp;
using Sdk2PermissionRequestRead = Microsoft.Copilot.PermissionRequestRead;
using Sdk2PermissionRequestShell = Microsoft.Copilot.PermissionRequestShell;
using Sdk2PermissionRequestUrl = Microsoft.Copilot.PermissionRequestUrl;
using Sdk2PermissionRequestWrite = Microsoft.Copilot.PermissionRequestWrite;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class HostControlsTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private readonly string _root = Directory.CreateTempSubdirectory("icr-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TaskLoad_RejectsAllowlistedNetworkAsUnsupported()
    {
        File.WriteAllText(Path.Combine(_root, "task.json"), """{"network":"allowlisted"}""");

        var error = Assert.Throws<InvalidDataException>(() => TaskDefinition.Load(_root));
        Assert.Equal("Unsupported Task network policy 'allowlisted'.", error.Message);
    }

    [Fact]
    public void ToolSurface_AllowsModelSpecificWorkspaceToolsButRejectsUnsafeOrNonEditingSurfaces()
    {
        string[] terraTools = ["apply_patch", "glob", "rg", "sandbox-run_command", "view"];

        Assert.True(AgentRuntime.IsValidToolSurface(terraTools));
        Assert.True(AgentRuntime.IsValidToolSurface(["create", "edit", "glob", "grep", "sandbox-run_command", "view"]));
        Assert.False(AgentRuntime.IsValidToolSurface(["glob", "rg", "sandbox-run_command", "view"]));
        Assert.False(AgentRuntime.IsValidToolSurface([.. terraTools, "bash"]));
        Assert.False(AgentRuntime.IsValidToolSurface([.. terraTools, "web_fetch"]));
        Assert.False(AgentRuntime.IsValidToolSurface(["apply_patch", "glob", "rg", "view"]));
    }

    [Theory]
    [InlineData("2.0.16", "1.0.129", 4, true)]
    [InlineData("2.0.17", "1.0.129", 4, false)]
    [InlineData("2.0.16", "1.0.130", 4, false)]
    [InlineData("2.0.16", "1.0.129", 3, false)]
    [InlineData(null, "1.0.129", 4, false)]
    public void SdkGate_RequiresExactLoadedSdkAndRuntimeIdentity(string? sdk, string runtime, int protocol, bool expected)
    {
        if (expected)
        {
            SdkRuntimeGate.VerifyVersion(sdk, runtime, protocol);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyVersion(sdk, runtime, protocol));
        }
    }

    [Fact]
    public void SdkGate_RejectsMissingDuplicateUnexpectedAndNonHostTools()
    {
        (string Name, bool IsHostOwned)[] tools =
            [("view", true), ("bash", true), ("edit", true), ("create", true), ("grep", true), ("glob", true)];

        SdkRuntimeGate.VerifyTools(tools);
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools(null));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools(tools[..^1]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([.. tools, ("bash", true)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([.. tools, ("web_fetch", true)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([("view", false), .. tools[1..]]));
    }

    [Fact]
    public void SdkPreflight_SelectsOnlyTheExactEligibleCatalogEntry()
    {
        var eligible = new Sdk2Model { Id = "eligible", Name = "Eligible" };
        var denied = new Sdk2Model
        {
            Id = "denied",
            Name = "Denied",
            Policy = new Sdk2ModelPolicy { State = Sdk2ModelPolicyState.Disabled }
        };
        Sdk2Model[] catalog = [eligible, denied];

        Assert.Same(eligible, SdkRuntimeGate.SelectModel(catalog, "eligible"));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.SelectModel(catalog, "ELIGIBLE"));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.SelectModel(catalog, "denied"));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.SelectModel([eligible, eligible], "eligible"));
    }

#pragma warning disable MCPSDK001 // These direct tests exercise the pinned SDK 2 evaluation-only permission contract.
    [Theory]
    [InlineData("bash")]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("glob")]
    [InlineData("grep")]
    [InlineData("view")]
    public void Sdk2Permissions_AllowOnlyExactHostOwnedCustomTools(string toolName)
    {
        var decision = SdkPermissionPolicy.Decide(
            CustomTool(toolName), requiresHumanApproval: false);

        Assert.True(decision.Approved);
        Assert.Equal("custom-tool", decision.Kind);
    }

    [Fact]
    public void Sdk2Permissions_RejectProhibitedAndUnknownRequestKinds()
    {
        Sdk2PermissionRequest[] requests =
        [
            CustomTool("unknown"),
            CustomTool("bash", skipPermission: true),
            new Sdk2PermissionRequestShell
            {
                CanOfferSessionApproval = false,
                Commands = [],
                FullCommandText = "bash",
                HasWriteFileRedirection = false,
                Intention = "ignored",
                PossiblePaths = [],
                PossibleUrls = []
            },
            new Sdk2PermissionRequestUrl { Intention = "ignored", Url = "https://example.test" },
            new Sdk2PermissionRequestMcp
            {
                ReadOnly = false,
                ServerName = "ignored",
                ToolName = "ignored",
                ToolTitle = "ignored"
            },
            new Sdk2PermissionRequestMemory { Fact = "ignored" },
            new Sdk2PermissionRequest { Kind = "future-kind" }
        ];

        foreach (var request in requests)
        {
            Assert.False(SdkPermissionPolicy.Decide(request, requiresHumanApproval: false).Approved);
        }
    }

    [Theory]
    [InlineData("read", "/workspace/file.txt", "/workspace/file.txt", true)]
    [InlineData("write", "/workspace/file.txt", "/workspace/file.txt", true)]
    [InlineData("read", "/workspace/../etc/passwd", "/workspace/etc/passwd", false)]
    [InlineData("read", "/workspace/file.txt", "/etc/passwd", false)]
    [InlineData("write", "/etc/passwd", "/workspace/passwd", false)]
    [InlineData("read", null, "/workspace/file.txt", false)]
    [InlineData("write", "/workspace/file.txt", null, false)]
    public void Sdk2Permissions_RequireRequestedAndCanonicalWorkspacePaths(
        string kind, string? path, string? resolvedPath, bool expected)
    {
        Sdk2PermissionRequest request = kind switch
        {
            "read" => ReadRequest(path, resolvedPath),
            "write" => WriteRequest(path, resolvedPath),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Assert.Equal(expected, SdkPermissionPolicy.Decide(request, requiresHumanApproval: false).Approved);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    public void Sdk2Permissions_RejectSandboxBypassAndHumanRequiredRequests(string kind)
    {
        Sdk2PermissionRequest request = kind switch
        {
            "read" => new Sdk2PermissionRequestRead
            {
                Intention = "ignored",
                Path = "/workspace/file.txt",
                ResolvedPath = "/workspace/file.txt",
                RequestSandboxBypass = true
            },
            "write" => WriteRequest("/workspace/file.txt", "/workspace/file.txt", sandboxBypass: true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Assert.False(SdkPermissionPolicy.Decide(request, requiresHumanApproval: false).Approved);
        Assert.False(SdkPermissionPolicy.Decide(request, requiresHumanApproval: true).Approved);
        Assert.False(SdkPermissionPolicy.Decide(CustomTool("bash"), requiresHumanApproval: true).Approved);
    }

    [Fact]
    public async Task Sdk2PermissionHandler_RejectsAndRecordsOnlyBoundedEvidence()
    {
        var evidence = new EvidenceStore(Path.Combine(_root, "sdk2-evidence"));
        var options = SdkRuntimeGate.CreateSessionOptions(evidence, new SdkUsageEvidence(evidence), []);
        var handler = Assert.IsType<Func<Sdk2PermissionRequest, Sdk2PermissionInvocation, Task<Microsoft.Copilot.Rpc.PermissionDecision>>>(
            options.Permissions?.OnRequest);
        using var args = JsonDocument.Parse("{\"payload\":\"raw-tool-argument\"}");
        var invocation = new Sdk2PermissionInvocation { RequestId = "opaque-request-id" };
        Assert.True(invocation.RequiresHumanApproval);

        var rejected = await handler(
            CustomTool("not-allowlisted", args.RootElement), invocation);
        var noId = new Sdk2PermissionInvocation();
        var rejectedWithoutId = await handler(
            CustomTool("not-allowlisted"),
            noId);
        await handler(
            ReadRequest("/outside/raw-path", "/outside/raw-path"),
            new Sdk2PermissionInvocation { RequestId = "read-request-id", CommandSummary = "raw-prompt-context" });
        var write = WriteRequest("/outside/raw-path", "/outside/raw-path");
        write.Diff = "raw-diff";
        write.NewFileContents = "raw-file-content";
        await handler(write, new Sdk2PermissionInvocation { RequestId = "write-request-id" });
        await handler(
            new Sdk2PermissionRequestShell
            {
                CanOfferSessionApproval = false,
                Commands = [],
                FullCommandText = "raw-shell-command",
                HasWriteFileRedirection = false,
                Intention = "ignored",
                PossiblePaths = [],
                PossibleUrls = []
            },
            new Sdk2PermissionInvocation { RequestId = "shell-request-id" });

        string[] lines = File.ReadAllLines(Path.Combine(evidence.Directory, "permissions.jsonl"));
        Assert.Equal(5, lines.Length);
        Assert.Equal("reject", rejected.Kind);
        Assert.Equal("reject", rejectedWithoutId.Kind);
        string[] expectedFields = ["approved", "kind", "reason", "requestId", "requiresHumanApproval", "time"];
        foreach (string line in lines)
        {
            using var rejectedRecord = JsonDocument.Parse(line);
            Assert.False(rejectedRecord.RootElement.GetProperty("approved").GetBoolean());
            Assert.Equal(
                expectedFields,
                rejectedRecord.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }

        using var first = JsonDocument.Parse(lines[0]);
        var record = first.RootElement;
        Assert.Equal("custom-tool", record.GetProperty("kind").GetString());
        Assert.False(record.GetProperty("approved").GetBoolean());
        Assert.Equal("human approval required", record.GetProperty("reason").GetString());
        Assert.True(record.GetProperty("requiresHumanApproval").GetBoolean());
        Assert.Equal("opaque-request-id", record.GetProperty("requestId").GetString());
        Assert.True(DateTimeOffset.TryParse(record.GetProperty("time").GetString(), out var timestamp));
        Assert.Equal(TimeSpan.Zero, timestamp.Offset);
        Assert.All(
            ["raw-tool-argument", "not-allowlisted", "/outside/raw-path", "raw-shell-command", "raw-diff",
                "raw-file-content", "raw-prompt-context"],
            rawValue => Assert.DoesNotContain(rawValue, string.Join('\n', lines)));
        using var missingId = JsonDocument.Parse(lines[1]);
        Assert.Equal(JsonValueKind.Null, missingId.RootElement.GetProperty("requestId").ValueKind);
    }
#pragma warning restore MCPSDK001

    [Theory]
    [InlineData("sandbox", "run_command", true)]
    [InlineData("sandbox", "sandbox-run_command", true)]
    [InlineData("sandbox", "run_command_extra", false)]
    [InlineData("other", "run_command", false)]
    [InlineData("other", "sandbox-run_command", false)]
    public void Permissions_AllowOnlySandboxCommandIncludingCliPrefixedName(string server, string tool, bool expected)
    {
        var request = new PermissionRequestMcp
        {
            ServerName = server,
            ToolName = tool,
            ToolTitle = tool,
            ReadOnly = false
        };

        Assert.Equal(expected, PermissionPolicy.Decide(request).Approved);
    }

    [Theory]
    [InlineData("/workspace", true)]
    [InlineData("/workspace/slugify.py", true)]
    [InlineData("/workspace/./a/../b.txt", true)]
    [InlineData("/workspace/../etc/passwd", false)]
    [InlineData("/workspacex/file", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("workspace/file", false)]
    [InlineData("/workspace/a\\b", false)]
    public void IsInsideWorkspace_AllowsOnlyPathsUnderWorkspace(string path, bool expected) =>
        Assert.Equal(expected, PermissionPolicy.IsInsideWorkspace(path));

    [Theory]
    [InlineData("{\"id\":\"" + Id + "\",\"command\":\"ls\"}", true)]
    [InlineData("{\"id\":\"" + Id + "\",\"command\":\"ls\",\"timeoutSeconds\":5}", true)]
    [InlineData("{\"id\":\"ffffffffffffffffffffffffffffffff\",\"command\":\"ls\"}", false)]
    [InlineData("{\"id\":\"" + Id + "\",\"command\":\"ls\",\"extra\":1}", false)]
    [InlineData("{\"id\":\"" + Id + "\",\"command\":\"ls\",\"timeoutSeconds\":601}", false)]
    [InlineData("{\"id\":\"" + Id + "\",\"command\":\"\"}", false)]
    [InlineData("[1]", false)]
    [InlineData("not json", false)]
    public void TryParse_AcceptsOnlyWellFormedRequests(string json, bool expected) =>
        Assert.Equal(expected, MailboxRelay.TryParse(Encoding.UTF8.GetBytes(json), Id, out _, out _, out _));

    [Fact]
    public async Task Relay_RunsValidRequestOnceAndRejectsReplayAndBadNames()
    {
        var (requests, responses) = (Path.Combine(_root, "req"), Path.Combine(_root, "resp"));
        Directory.CreateDirectory(requests);
        Directory.CreateDirectory(responses);
        var commands = new List<string>();
        var relay = new MailboxRelay(requests, responses,
            (command, _, _) => { commands.Add(command); return Task.FromResult(new RelayCommandResult("completed", 0, "ok", false)); },
            _ => { });

        string request = $"{{\"id\":\"{Id}\",\"command\":\"echo hi\"}}";
        File.WriteAllText(Path.Combine(requests, $"{Id}.json"), request);
        File.WriteAllText(Path.Combine(requests, "evil.json"), request);
        await relay.ProcessPendingAsync(CancellationToken.None);

        File.WriteAllText(Path.Combine(requests, $"{Id}.json"), request);
        File.WriteAllText(Path.Combine(requests, $"{"a".PadRight(32, 'a')}.json"), new string(' ', MailboxRelay.MaxRequestBytes + 1));
        await relay.ProcessPendingAsync(CancellationToken.None);

        Assert.Equal(["echo hi"], commands);
        Assert.Equal(1, relay.Processed);
        Assert.Equal(3, relay.Rejected);
        Assert.Empty(Directory.EnumerateFileSystemEntries(requests));
        Assert.Equal("completed", JsonNode.Parse(File.ReadAllText(Path.Combine(responses, $"{Id}.json")))!["status"]!.GetValue<string>());
        Assert.Equal("rejected", JsonNode.Parse(File.ReadAllText(Path.Combine(responses, $"{"a".PadRight(32, 'a')}.json")))!["status"]!.GetValue<string>());
    }

    [Fact]
    public void Evidence_RefusesSecretsAndScanFindsThem()
    {
        var evidence = new EvidenceStore(Path.Combine(_root, "evidence"));
        evidence.AddSecret("ghu_secretvalue123");

        Assert.Throws<SecretLeakException>(() => evidence.Write("a.txt", "token=ghu_secretvalue123"));
        Assert.Throws<SecretLeakException>(() => evidence.AppendLine("b.txt", "ghu_secretvalue123"));
        Assert.False(File.Exists(Path.Combine(evidence.Directory, "a.txt")));

        string tree = Path.Combine(_root, "tree");
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(tree, "clean.txt"), "nothing here");
        File.WriteAllText(Path.Combine(tree, "leak.txt"), "x ghu_secretvalue123 y");
        Assert.Equal(["leak.txt"], evidence.ScanTree(tree));
    }

    private static Sdk2PermissionRequestCustomTool CustomTool(
        string toolName, JsonElement? args = null, bool skipPermission = false) => new()
    {
        ToolName = toolName,
        ToolDescription = "ignored",
        Args = args,
        SkipPermission = skipPermission
    };

#pragma warning disable MCPSDK001 // The pinned SDK's canonical paths are required to test fail-closed authorization.
    private static Sdk2PermissionRequestRead ReadRequest(string? path, string? resolvedPath) => new()
    {
        Intention = "ignored",
        Path = path!,
        ResolvedPath = resolvedPath!
    };

    private static Sdk2PermissionRequestWrite WriteRequest(
        string? path, string? resolvedPath, bool sandboxBypass = false) => new()
    {
        CanOfferSessionApproval = false,
        Diff = "ignored",
        Intention = "ignored",
        FileName = path!,
        ResolvedPath = resolvedPath!,
        RequestSandboxBypass = sandboxBypass
    };
#pragma warning restore MCPSDK001

    [Fact]
    public void UsageSummary_LeavesUnreportedUsageUnknown()
    {
        var usage = new UsageSummary().ToJson();

        Assert.Equal("unknown", usage["telemetryStatus"]!.GetValue<string>());
        Assert.Null(usage["modelCalls"]);
        Assert.Null(usage["models"]);
        Assert.Null(usage["inputTokens"]);
        Assert.Null(usage["reportedModelMultiplierCost"]);
    }

    [Fact]
    public void UsageSummary_PreservesReportedUnitsAndTokenSubsets()
    {
        var summary = new UsageSummary();
        summary.Add(new AssistantUsageData
        {
            Model = "gpt-4.1",
            InputTokens = 12,
            OutputTokens = 7,
            ReasoningTokens = 3,
            CacheReadTokens = 4,
            CacheWriteTokens = 2,
            Cost = 1.5
        });

        var usage = summary.ToJson();

        Assert.Equal(1, usage["modelCalls"]!.GetValue<int>());
        Assert.Equal("gpt-4.1", usage["models"]![0]!.GetValue<string>());
        Assert.Equal(12, usage["inputTokens"]!.GetValue<long>());
        Assert.Equal(7, usage["outputTokens"]!.GetValue<long>());
        Assert.Equal(3, usage["reasoningTokens"]!.GetValue<long>());
        Assert.Equal(4, usage["cacheReadTokens"]!.GetValue<long>());
        Assert.Equal(2, usage["cacheWriteTokens"]!.GetValue<long>());
        Assert.Equal(1.5, usage["reportedModelMultiplierCost"]!.GetValue<double>());
        Assert.Equal("model multiplier (not currency)", usage["reportedModelMultiplierCostUnit"]!.GetValue<string>());
    }
}
