using System.Text.Json;
using IsolatedCopilotRun;
using MxcTaskNetwork;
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
    private readonly string _root = Directory.CreateTempSubdirectory("icr-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TaskLoad_RejectsAllowlistedNetworkAsUnsupported()
    {
        File.WriteAllText(Path.Combine(_root, "task.json"), """{"network":"allowlisted"}""");

        var error = Assert.Throws<InvalidDataException>(() => TaskDefinition.Load(_root));
        Assert.Equal("Unsupported Task network policy 'allowlisted'.", error.Message);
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
    public void SdkGate_RejectsAnyConfiguredMcpServerAndUnreadableMcpState()
    {
        SdkRuntimeGate.VerifyMcp([]);
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyMcp(null));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyMcp([("local-stdio", true)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyMcp([("remote-http", true)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyMcp([("configured-but-disabled", false)]));
    }

    [Fact]
    public void SdkGate_AllowsOnlyEmptyOrExactHostToolsBeforeInitialization()
    {
        (string Name, bool IsHostOwned)[] tools =
            [("view", true), ("bash", true), ("edit", true), ("create", true), ("grep", true), ("glob", true)];

        Assert.Equal("Empty", SdkRuntimeGate.VerifyPreInitializationTools([]));
        Assert.Equal("Exact", SdkRuntimeGate.VerifyPreInitializationTools(tools));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyPreInitializationTools(null));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyPreInitializationTools([("web_fetch", true)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyPreInitializationTools([("view", false)]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyPreInitializationTools([.. tools, ("github-mcp/search", false)]));
    }

#pragma warning disable MCPSDK001 // The pinned SDK's tool metadata types are evaluation-only.
    [Fact]
    public void ToolMetadata_MissingAfterInitializationIsUnreadableNotEmpty()
    {
        var descriptions = new Dictionary<string, string> { ["view"] = "View a file." };
        var missing = new Microsoft.Copilot.Rpc.ToolsGetCurrentMetadataResult { Tools = null! };

        // Before initialization the runtime may not have built its tools; afterwards a missing list is never "no tools".
        Assert.Empty(SdkRuntimeGate.ReadTools(missing, descriptions, initialized: false)!);
        Assert.Null(SdkRuntimeGate.ReadTools(missing, descriptions, initialized: true));
        Assert.Null(SdkRuntimeGate.ReadTools(null, descriptions, initialized: false));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools(
            SdkRuntimeGate.ReadTools(missing, descriptions, initialized: true), []));

        var listed = new Microsoft.Copilot.Rpc.ToolsGetCurrentMetadataResult
        {
            Tools = [new() { Name = "view", Description = "View a file." }, new() { Name = "grep", Description = "other" }]
        };
        Assert.Equal([("view", true), ("grep", false)], SdkRuntimeGate.ReadTools(listed, descriptions, initialized: true)!);
    }
#pragma warning restore MCPSDK001

    [Fact]
    public void AgentResponse_IsRetainedAsTranscriptWithoutCredentialsAndWithinItsLimit()
    {
        static bool Secret(string? text) => text?.Contains("ghp_secret", StringComparison.Ordinal) == true;
        var patch = new ComparisonCore.RunArtifacts("diff --git");

        Assert.Null(ComparisonRunAdapter.RetainResponse(null, null, Secret));
        Assert.Equal(patch, ComparisonRunAdapter.RetainResponse(patch, null, Secret));
        // A no-edit Configuration's answer is kept as text beside the (empty) patch; it is never applied to the project.
        Assert.Equal(new ComparisonCore.RunArtifacts("", "The bug is in Parse."),
            ComparisonRunAdapter.RetainResponse(new(""), "The bug is in Parse.", Secret));
        Assert.Equal(new ComparisonCore.RunArtifacts(null, "Answer without capture"),
            ComparisonRunAdapter.RetainResponse(null, "Answer without capture", Secret));
        Assert.Equal(new ComparisonCore.RunArtifacts("diff --git", ""), ComparisonRunAdapter.RetainResponse(patch, "", Secret));

        var withheld = ComparisonRunAdapter.RetainResponse(patch, "token ghp_secret here", Secret)!;
        Assert.Equal("diff --git", withheld.CodePatch);
        Assert.DoesNotContain("ghp_secret", withheld.Transcript);
        Assert.Contains("withheld", withheld.Transcript);

        string limit = new('a', ComparisonRunAdapter.MaxTranscriptCharacters);
        Assert.Equal(limit, ComparisonRunAdapter.RetainResponse(null, limit, Secret)!.Transcript);
        string truncated = ComparisonRunAdapter.RetainResponse(null, limit + "tail", Secret)!.Transcript!;
        Assert.StartsWith(limit, truncated);
        Assert.DoesNotContain("tail", truncated);
        Assert.EndsWith("[truncated]", truncated);

        // An emoji straddling the limit must not leave a lone high surrogate, which UTF-8 artifact writing rejects.
        string straddling = new string('a', ComparisonRunAdapter.MaxTranscriptCharacters - 1) + "\U0001F600tail";
        string kept = ComparisonRunAdapter.RetainResponse(null, straddling, Secret)!.Transcript!;
        Assert.Equal(new string('a', ComparisonRunAdapter.MaxTranscriptCharacters - 1) + "[truncated]", kept);
        _ = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(kept);
    }

    [Fact]
    public void ConfiguredToolsAndReasoning_AreVerifiedExactlyWithoutFallback()
    {
        string[] visible = ["grep", "view"];
        SdkRuntimeGate.VerifyTools([("view", true), ("grep", true)], visible);
        SdkRuntimeGate.VerifyTools([], []);
        Assert.Equal("Exact", SdkRuntimeGate.VerifyPreInitializationTools([("view", true), ("grep", true)], visible));
        // Hidden tools must not be initialized, and requested ones must not be missing.
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([("view", true), ("grep", true), ("edit", true)], visible));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([("view", true)], visible));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyTools([("bash", true)], []));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyPreInitializationTools([("edit", true)], visible));

        Assert.Equal("Model default", SdkRuntimeGate.VerifyReasoningEffort(null, null, null));
        Assert.Equal("Model default", SdkRuntimeGate.VerifyReasoningEffort(["low"], null, "low"));
        Assert.Equal("high", SdkRuntimeGate.VerifyReasoningEffort(["low", "high"], "high", "high"));
        foreach (var (supported, requested, applied) in new (string[]?, string, string?)[]
        {
            (null, "high", "high"), ([], "high", "high"), (["low"], "high", "high"),
            (["low", "high"], "high", "low"), (["low", "high"], "high", null)
        })
        {
            var refusal = Assert.Throws<ComparisonCore.ComparisonBlockedException>(
                () => SdkRuntimeGate.VerifyReasoningEffort(supported, requested, applied));
            Assert.Contains("not substituted", refusal.Message);
        }
    }

    [Fact]
    public async Task SdkGate_BlocksBeforeStartingAnyWorkloadOrProcessWhenMxcIsUnsupported()
    {
        var original = SdkRuntimeGate.UnsupportedReason;
        var console = Console.Out;
        var captured = new StringWriter();
        SdkRuntimeGate.UnsupportedReason = () => "MXC WSLc is unavailable: test.";
        Console.SetOut(captured);
        int exitCode;
        try
        {
            exitCode = await SdkRuntimeGate.RunAsync(CancellationToken.None);
        }
        finally
        {
            Console.SetOut(console);
            SdkRuntimeGate.UnsupportedReason = original;
        }

        string evidence = captured.ToString().Split('\n')[0]["SDK gate evidence: ".Length..].Trim();
        string run = Path.GetDirectoryName(evidence)!;
        try
        {
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(evidence, "sdk-gate.json")));
            Assert.Equal(1, exitCode);
            Assert.Equal("Blocked", report.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("MXC WSLc is unavailable: test.", report.RootElement.GetProperty("reason").GetString());
            foreach (string started in new[] { "wsl", "agentImage", "executorPrivilege", "agentPrivilege", "unreleasedRoles" })
            {
                Assert.False(report.RootElement.TryGetProperty(started, out _), started);
            }
            Assert.False(Directory.Exists(Path.Combine(run, "work")));
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }

    [Theory]
    [InlineData("enterprise", false, "https://api.enterprise.githubcopilot.com", null)]
    [InlineData("enterprise", true, "https://api.enterprise.githubcopilot.com", null)]
    [InlineData("business", false, "https://api.enterprise.githubcopilot.com", "plan is 'business'")]
    [InlineData(null, false, "https://api.enterprise.githubcopilot.com", "plan is 'unreadable'")]
    [InlineData("enterprise", false, "https://api.individual.githubcopilot.com", "'api.individual.githubcopilot.com' is not the pinned")]
    [InlineData("enterprise", false, "http://api.enterprise.githubcopilot.com", "is not the pinned")]
    [InlineData("enterprise", false, null, "'unreadable' is not the pinned")]
    public void SdkPreflight_RecordsMcpEntitlementAndBlocksUnlessPlanAndApiHostArePinned(
        string? plan, bool? mcpEnabled, string? api, string? blockedFragment)
    {
        var (policy, blocked) = SdkRuntimeGate.AccountPolicy(plan, mcpEnabled, api);

        Assert.Equal(plan, policy["copilotPlan"]?.GetValue<string>());
        Assert.Equal(mcpEnabled == true ? "Enabled" : "Disabled", policy["mcpEnabled"]!.GetValue<string>());
        if (blockedFragment is null)
        {
            Assert.Null(blocked);
        }
        else
        {
            Assert.Contains(blockedFragment, blocked);
        }
    }

    [Fact]
    public void InferenceGuard_ForwardsOnlyHostFunctionToolsToThePinnedApiHost()
    {
        string[] tools = ["bash", "view"];
        var api = new Uri("https://api.enterprise.githubcopilot.com/chat/completions");
        byte[] Body(string json) => System.Text.Encoding.UTF8.GetBytes(json);

        Assert.Equal(("bash,view", (string?)null), InferenceGuard.Inspect(api,
            Body("""{"tools":[{"type":"function","function":{"name":"view"}},{"type":"function","name":"bash"}]}"""),
            SdkRuntimeGate.InferenceHost, tools));
        Assert.Equal(("", (string?)null), InferenceGuard.Inspect(api, [], SdkRuntimeGate.InferenceHost, tools));
        Assert.Null(InferenceGuard.Inspect(api, Body("""{"messages":[]}"""), SdkRuntimeGate.InferenceHost, tools).Refusal);
        foreach (var (url, json, fragment) in new[]
        {
            (api, """{"tools":[{"type":"web_search"}]}""", "tool type 'web_search'"),
            (api, """{"tools":[{"type":"mcp","server_label":"github"}]}""", "tool type 'mcp'"),
            (api, """{"tools":[{"type":"function","name":"web_fetch"}]}""", "tool 'web_fetch' is not host-owned"),
            (api, """{"tools":[{"type":"function","function":{"name":"github-mcp-server-search"}}]}""", "is not host-owned"),
            (api, """{"web_search_options":{}}""", "web_search_options"),
            (api, """{"tools":{}}""", "not an array"),
            (api, "not json", "not JSON"),
            (new Uri("https://example.com/chat/completions"), "{}", "not the pinned"),
            (new Uri("http://api.enterprise.githubcopilot.com/models"), "", "not the pinned")
        })
        {
            Assert.Contains(fragment, InferenceGuard.Inspect(url, Body(json), SdkRuntimeGate.InferenceHost, tools).Refusal);
        }
        var meta = new Uri(api, "/meta");
        var responses = new Uri(api, "/responses");
        string approved = """{"model":"gpt-6-luna","tools":[{"type":"function","name":"bash"}]}""";

        Assert.Equal(("bash", (string?)null), InferenceGuard.Inspect(responses, Body(approved), SdkRuntimeGate.InferenceHost, tools, "gpt-6-luna"));
        foreach (string json in new[]
        {
            approved.Replace("gpt-6-luna", "gpt-6.1-terra"),
            approved.Replace("gpt-6-luna", "GPT-6-LUNA"),
            """{"model":"auto"}""",
            """{"model":7}""",
            """{"messages":[]}"""
        })
        {
            Assert.Contains("approved model", InferenceGuard.Inspect(responses, Body(json), SdkRuntimeGate.InferenceHost, tools, "gpt-6-luna").Refusal);
        }

        Assert.True(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Get, meta, 0, inferenceEnabled: false));
        Assert.False(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Post, responses, 2, inferenceEnabled: false));
        Assert.True(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Post, responses, 2, inferenceEnabled: true));
        Assert.False(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Post, responses, 0, inferenceEnabled: true));
        Assert.False(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Get, responses, 0, inferenceEnabled: true));
        Assert.False(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Post, new Uri(api, "/responses?mode=other"), 2, inferenceEnabled: true));
        Assert.False(InferenceGuard.ComparisonRouteAllowed(HttpMethod.Post, new Uri(api, "/chat/completions"), 2, inferenceEnabled: true));
    }

    [Fact]
    public void InferenceGuard_FailsOnRefusedRequestsButNotOnARefusedWebSocket()
    {
        var guard = new InferenceGuard(SdkRuntimeGate.InferenceHost, ["bash"]);
        guard.Decisions.Enqueue(new("WEBSOCKET", "api.enterprise.githubcopilot.com", "/responses", null, "", false, "websocket"));
        guard.Decisions.Enqueue(new("POST", "api.enterprise.githubcopilot.com", "/responses", null, "bash", true, "allowed"));
        Assert.Empty(guard.Failures());

        guard.Decisions.Enqueue(new("POST", "api.enterprise.githubcopilot.com", "/responses", null, "", false, "tool type 'mcp'"));
        Assert.Equal(["POST api.enterprise.githubcopilot.com/responses: tool type 'mcp'"], guard.Failures());
    }

    [Fact]
    public void SdkPreflight_RecordsSessionMcpAndHostedWebSearchPolicy()
    {
        var policy = SdkRuntimeGate.SessionPolicy(true, new Dictionary<string, bool> { ["NATIVE_WEB_SEARCH"] = false });
        Assert.Equal("Enabled", policy["thirdPartyMcp"]!.GetValue<string>());
        Assert.Equal("Disabled", policy["nativeWebSearch"]!.GetValue<string>());
        Assert.Equal("Unreadable", SdkRuntimeGate.SessionPolicy(false, null)["nativeWebSearch"]!.GetValue<string>());
        Assert.Equal("Unreadable", SdkRuntimeGate.SessionPolicy(null, null)["thirdPartyMcp"]!.GetValue<string>());
    }

    [Fact]
    public void SdkPreflight_NetworkObservationsRequireExactAnswersAndRealRefusals()
    {
        var expected = new Dictionary<string, string> { ["svc_0"] = "HTTP/1.1 200", ["svc_unknown"] = "HTTP/1.1 403" };
        string passing = "noise\nsvc_0=HTTP/1.1 200\r\nsvc_unknown=HTTP/1.1 403\nsvc_direct=1\nsvc_dns=2\n";

        var observed = SdkRuntimeGate.VerifyObservations(passing, "Agent", expected, ["svc_direct", "svc_dns"]);

        Assert.Equal("HTTP/1.1 200", observed["svc_0"]!.GetValue<string>());
        Assert.Equal("1", observed["svc_direct"]!.GetValue<string>());
        foreach (string failing in new[]
        {
            passing.Replace("svc_unknown=HTTP/1.1 403", "svc_unknown=HTTP/1.1 200"),
            passing.Replace("svc_direct=1", "svc_direct=0"),
            passing.Replace("svc_dns=2", "svc_dns=127"),
            passing.Replace("svc_0=HTTP/1.1 200\r\n", "")
        })
        {
            Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyObservations(failing, "Agent", expected, ["svc_direct", "svc_dns"]));
        }
    }

    [Fact]
    public void SdkPreflight_RejectsAnyAllowedDecisionOutsidePinnedServiceConnect()
    {
        string host = SdkRuntimeGate.ServiceHosts[0];
        SdkRuntimeGate.VerifyServiceDecisions(
            [new("CONNECT", host, 443, true, "service-allowlisted", "140.82.112.6"),
             new("CONNECT", "example.com", 443, false, "hostname-not-supported")]);
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyServiceDecisions(
            [new("CONNECT", "198.51.100.7", 443, true, "allowlisted")]));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.VerifyServiceDecisions(
            [new("GET", host, 443, true, "allowlisted")]));

        var summary = SdkRuntimeGate.SummarizeDecisions(
            [new("CONNECT", host, 443, true, "service-allowlisted", "140.82.112.6"),
             new("CONNECT", host, 443, true, "service-allowlisted", "140.82.112.6")]);
        var entry = Assert.Single(summary)!;
        Assert.Equal(2, entry["count"]!.GetValue<int>());
        Assert.Equal("140.82.112.6", Assert.Single(entry["resolved"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public void SdkPreflight_SelectsOnlyTheExactEligibleCatalogEntry()
    {
        var eligible = ToolModel("eligible");
        var denied = ToolModel("denied");
        denied.Policy = new Sdk2ModelPolicy { State = Sdk2ModelPolicyState.Disabled };
        var utility = ToolModel("utility");
        utility.Utility = true;
        Sdk2Model[] catalog = [eligible, denied, utility, new Sdk2Model { Id = "unstated-tools" }];

        Assert.Same(eligible, SdkRuntimeGate.SelectModel(catalog, "eligible"));
        Assert.Throws<ComparisonCore.ComparisonBlockedException>(() => SdkRuntimeGate.SelectModel(catalog, "ELIGIBLE"));
        Assert.Throws<ComparisonCore.ComparisonBlockedException>(() => SdkRuntimeGate.SelectModel(catalog, "denied"));
        Assert.Throws<ComparisonCore.ComparisonBlockedException>(() => SdkRuntimeGate.SelectModel(catalog, "utility"));
        Assert.Throws<ComparisonCore.ComparisonBlockedException>(() => SdkRuntimeGate.SelectModel(catalog, "unstated-tools"));
        Assert.Throws<InvalidOperationException>(() => SdkRuntimeGate.SelectModel([eligible, eligible], "eligible"));
    }

    private static Sdk2Model ToolModel(string id) =>
        new() { Id = id, Name = id, Capabilities = new() { Supports = new() { ToolCalls = true } } };

#pragma warning disable MCPSDK001 // The pinned SDK's catalogs are evaluation-only.
    [Fact]
    public void StrategyDiscovery_SelectsOnlyEnabledToolModelsOnTheGuardedRoute()
    {
        var sessionCatalog = new Microsoft.Copilot.Rpc.SessionModelList
        {
            List = [.. new[]
            {
                """{"id":"served","supported_endpoints":["/responses","ws:/responses"]}""",
                """{"id":"messages","supported_endpoints":["/v1/messages"]}""",
                """{"id":"denied","supported_endpoints":["/responses"]}""",
                """{"id":"utility","supported_endpoints":["/responses"]}""",
                """{"id":"no-tools","supported_endpoints":["/responses"]}""",
                """{"id":"malformed","supported_endpoints":"/responses"}"""
            }.Select(entry => JsonDocument.Parse(entry).RootElement)]
        };
        Microsoft.Copilot.Rpc.AutoTierDescriptor Tier(string type, bool enabled) =>
            new() { Type = type, Status = new() { Enabled = enabled } };
        var catalog = new Microsoft.Copilot.Rpc.ModelList
        {
            Models =
            [
                new Sdk2Model
                {
                    Id = "served", Name = "Served", Capabilities = new() { Supports = new() { ToolCalls = true } },
                    SupportedReasoningEfforts = ["low", "none", "high", "high", "undocumented"]
                },
                ToolModel("messages"),
                ToolModel("unlisted"),
                ToolModel("malformed"),
                new Sdk2Model { Id = "denied", Policy = new Sdk2ModelPolicy { State = Sdk2ModelPolicyState.Disabled } },
                new Sdk2Model { Id = "utility", Utility = true },
                new Sdk2Model { Id = "no-tools", Capabilities = new() { Supports = new() { ToolCalls = false } } },
                ToolModel("has space")
            ],
            Auto = new() { Tiers = [Tier("auto", true), Tier("fusion", false)] }
        };

        var strategies = SdkRuntimeGate.Strategies(catalog, SdkRuntimeGate.Endpoints(sessionCatalog));

        var selectable = Assert.Single(strategies, strategy => strategy.Available);
        Assert.Equal(new ComparisonCore.ModelStrategy(ComparisonCore.ModelStrategyKind.Fixed, "served"), selectable.Strategy);
        Assert.Equal("Served", selectable.Name);
        // Only the session efforts the pinned SDK documents are offered; anything else stays unselectable.
        Assert.Equal("low,high", string.Join(",", selectable.ReasoningEfforts));
        Assert.All(strategies.Where(strategy => strategy != selectable), strategy => Assert.Empty(strategy.ReasoningEfforts));
        Assert.Equal(["denied", "malformed", "messages", "no-tools", "unlisted", "utility", null, null],
            strategies.Where(strategy => !strategy.Available).Select(strategy => strategy.Strategy.ModelId));
        Assert.Contains("Offered to this account", strategies.Single(strategy => strategy.Strategy.Kind == ComparisonCore.ModelStrategyKind.Auto).Reason);
        Assert.Contains("Not enabled", strategies.Single(strategy => strategy.Strategy.Kind == ComparisonCore.ModelStrategyKind.Fusion).Reason);
        Assert.All(SdkRuntimeGate.Strategies(new(), SdkRuntimeGate.Endpoints(new())), strategy =>
            Assert.Equal("Not offered to this account by the runtime.", strategy.Reason));

        string root = Path.Combine(Path.GetTempPath(), $"catalog-secret-{Guid.NewGuid():N}");
        var evidence = new EvidenceStore(root);
        evidence.AddSecret("synthetic-registered-secret");
        SdkRuntimeGate.RefuseSecretCatalog(strategies, evidence);
        foreach (var leaked in new[]
        {
            selectable with { Name = "Model synthetic-registered-secret" },
            selectable with { Strategy = selectable.Strategy with { ModelId = "synthetic-registered-secret" } },
            selectable with { Reason = "status synthetic-registered-secret" },
            selectable with { ReasoningEfforts = ["synthetic-registered-secret"] }
        })
        {
            Assert.Throws<SecretLeakException>(() => SdkRuntimeGate.RefuseSecretCatalog([.. strategies, leaked], evidence));
        }
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

#pragma warning restore MCPSDK001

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
    public void ConfiguredPermissions_ApproveOnlyTheExactAllowlistedMcpToolNames()
    {
        var configuration = ComparisonPreflight.Effective(new("mcp", new(ComparisonCore.ModelStrategyKind.Fixed, "test-model"),
            ["view"], McpServers: [new("notes", ["python3", "notes.py"], ["read_note"])]));

        Assert.True(SdkPermissionPolicy.Decide(CustomTool("mcp_notes_read_note"), false, configuration).Approved);
        foreach (string tool in new[] { "mcp_notes_write_note", "mcp_notes_", "mcp_other_read_note", "MCP_NOTES_READ_NOTE" })
        {
            Assert.Equal((false, "request is not for a configured host-owned tool"),
                SdkPermissionPolicy.Decide(CustomTool(tool), false, configuration) is var decision ? (decision.Approved, decision.Reason) : default);
        }
        // Without a Configuration nothing beyond the six host tools is approved.
        Assert.False(SdkPermissionPolicy.Decide(CustomTool("mcp_notes_read_note"), false).Approved);
        Assert.False(SdkPermissionPolicy.Decide(CustomTool("mcp_notes_read_note", skipPermission: true), false, configuration).Approved);
    }

    [Fact]
    public async Task ConfiguredPermissions_DenyVisibleToolsAndLateRequestsWithoutPrompting()
    {
        var evidence = new EvidenceStore(_root);
        evidence.AddSecret("conn_registered_session_secret");
        using var stop = new CancellationTokenSource();
        var configuration = ComparisonPreflight.Effective(new("read-only", new(ComparisonCore.ModelStrategyKind.Fixed, "test-model"),
            ["edit", "view"], ["edit"]));
        var events = new List<ComparisonCore.ExecutionEvent>();
        var handler = SdkRuntimeGate.CreatePermissionHandler(evidence, configuration, stop.Token, new SyncProgress(events.Add));
        var invocation = new Sdk2PermissionInvocation
        {
            RequestId = "test-request",
            ApprovalPolicy = new() { HostAutoApprovalAllowed = true, CanAcceptAssistedApproval = false }
        };
        Assert.False(invocation.RequiresHumanApproval);
        Assert.Equal("approve-once", (await handler(CustomTool("view"), invocation)).Kind);
        // Deny takes precedence over visibility; hidden, non-tool, nameless and human-help requests are refused unprompted.
        Assert.Equal("reject", (await handler(CustomTool("edit"), invocation)).Kind);
        Assert.Equal("reject", (await handler(CustomTool("bash"), invocation)).Kind);
        Assert.Equal("reject", (await handler(ReadRequest("/workspace/a", "/workspace/a"), invocation)).Kind);
        Assert.Equal("reject", (await handler(CustomTool(""), invocation)).Kind);
        Assert.Equal("reject", (await handler(CustomTool(null!), invocation)).Kind);
        Assert.Equal("reject", (await handler(CustomTool("view", skipPermission: true), invocation)).Kind);
        // A tool name carrying a registered secret is never reported as the event name.
        Assert.Equal("reject", (await handler(CustomTool("x-conn_registered_session_secret"), invocation)).Kind);
        Assert.Equal("reject", (await handler(CustomTool("view"), new Sdk2PermissionInvocation())).Kind);
        stop.Cancel();
        Assert.Equal("reject", (await handler(CustomTool("view"), invocation)).Kind);

        var outcomes = File.ReadAllLines(Path.Combine(_root, "permissions.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("reason").GetString()!).ToArray();
        Assert.Equal(["tool permission denied by the Configuration", "request is not for a configured host-owned tool",
            "request is not for a configured host-owned tool", "request is not for a configured host-owned tool",
            "request is not for a configured host-owned tool", "request is not for a configured host-owned tool",
            "request is not for a configured host-owned tool", "human approval required", "Run has ended"], outcomes);
        Assert.Equal(["edit", "bash", "read", "custom-tool", "custom-tool", "view", "custom-tool", "view", "view"],
            events.Select(item => Assert.IsType<string>(item.Name)));
        Assert.All(events, item => Assert.Equal(ComparisonCore.RunEventKind.PermissionDenied, item.Kind));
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

    private sealed class SyncProgress(Action<ComparisonCore.ExecutionEvent> report) : IProgress<ComparisonCore.ExecutionEvent>
    {
        public void Report(ComparisonCore.ExecutionEvent value) => report(value);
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

}
