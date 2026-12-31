using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using ComparisonCore;
using Microsoft.Extensions.AI;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class McpBridgeTests : IDisposable
{
    private const string Canary = "ghu_canarysecretvalue";
    private static readonly McpServerSettings Notes = new("notes", ["python3", "tools/notes.py"], ["read_note"]);
    private readonly string _root = Directory.CreateTempSubdirectory("icr-mcp-").FullName;
    private readonly List<(IReadOnlyList<string> CommandLine, string? StandardInput, TimeSpan Timeout)> _calls = [];
    private readonly EvidenceStore _evidence;
    private Func<ExecutorProcessResult> _next = () => new("completed", 0, Listing(ReadNote, WriteNote));
    private Func<Task> _kill = () => Task.CompletedTask;
    private int _kills;

    public McpBridgeTests()
    {
        _evidence = new EvidenceStore(Path.Combine(_root, "evidence"));
        _evidence.AddSecret(Canary);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string ReadNote = """
        {"name":"read_note","description":"Read a note by key.","inputSchema":{"type":"object","title":"read_noteArguments",
         "properties":{"key":{"type":"string","title":"Key","description":"The note key."},
                       "limit":{"type":"integer","default":10},"exact":{"type":"boolean"},"weight":{"type":"number"}},
         "required":["key"]}}
        """;

    private const string WriteNote = """
        {"name":"write_note","description":"Write a note.","inputSchema":{"type":"object","properties":{"key":{"type":"string"}}}}
        """;

    private static string Listing(params string[] tools) =>
        """{"jsonrpc":"2.0","id":2,"result":{"tools":[""" + string.Join(",", tools) + "]}}";

    private static string CallResult(string result) => """{"jsonrpc":"2.0","id":2,"result":""" + result + "}";

    /// <summary>The value as JSON Unicode escapes, which a raw scan of the reply text would not match.</summary>
    private static string Escaped(string value) => string.Concat(value.Select(c => $"\\u{(int)c:x4}"));

    private McpBridge Bridge(McpServerSettings? server = null) => new(server ?? Notes,
        (commandLine, standardInput, timeout, _) =>
        {
            _calls.Add((commandLine, standardInput, timeout));
            return Task.FromResult(_next());
        },
        () =>
        {
            _kills++;
            return _kill();
        },
        _evidence);

    [Fact]
    public async Task Listing_ExposesOnlyAllowlistedToolsWithACanonicalBoundedSchema()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);

        var tool = Assert.Single(bridge.Tools);
        Assert.Equal(("read_note", "mcp_notes_read_note", "Read a note by key."), (tool.Name, tool.ModelName, tool.Description));
        Assert.Equal("""
            {"type":"object","properties":{"exact":{"type":"boolean"},"key":{"type":"string","description":"The note key."},"limit":{"type":"integer"},"weight":{"type":"number"}},"required":["key"],"additionalProperties":false}
            """, tool.InputSchema.ToJsonString());
        Assert.Matches("^[0-9a-f]{64}$", bridge.Contract);
        var call = Assert.Single(_calls);
        // The host never runs the server itself: the in-guest driver starts the configured argv for one request.
        Assert.Equal(["python3", "-I", "-c", McpBridge.Driver, "python3", "tools/notes.py"], call.CommandLine);
        Assert.Equal("tools/list", JsonNode.Parse(call.StandardInput!)!["method"]!.GetValue<string>());
        Assert.Equal(McpBridge.CallTimeout, call.Timeout);
    }

    public static TheoryData<string, int?, string, string> Refusals => new()
    {
        { "timeout", null, "", "did not respond within" },
        { "oversize", null, "", "more output" },
        { "invalid-utf8", null, "", "malformed" },
        { "completed", 2, "", "closed before responding" },
        { "completed", 3, "", "malformed" },
        { "completed", 4, "", "more output" },
        { "completed", 5, "", "refused initialization" },
        { "completed", 6, "", "could not run" },
        { "completed", 7, "", "its command was not found" },
        { "failed", null, "", "could not run" },
        { "completed", 0, Listing(ReadNote.Replace("\"description\":\"Read a note by key.\"", "\"description\":5")), "malformed" },
        { "completed", 0, Listing(ReadNote.Replace("\"description\":\"The note key.\"", "\"description\":1")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"required\":[\"key\"]", "\"required\":\"key\"")), "unsupported input schema" },
        { "completed", 127, "python3: not found", "python3" },
        { "completed", 0, "not json", "malformed" },
        { "completed", 0, "[]", "malformed" },
        { "completed", 0, """{"jsonrpc":"2.0","id":3,"result":{"tools":[]}}""", "malformed" },
        { "completed", 0, """{"jsonrpc":"1.0","id":2,"result":{"tools":[]}}""", "malformed" },
        { "completed", 0, """{"jsonrpc":"2.0","id":2,"error":{"code":-32601,"message":"no"}}""", "error -32601" },
        { "completed", 0, """{"jsonrpc":"2.0","id":2,"result":{}}""", "malformed" },
        { "completed", 0, """{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"read_note"}]}}""", "malformed" },
        { "completed", 0, Listing(WriteNote), "does not offer allowlisted tool 'read_note'" },
        { "completed", 0, Listing(ReadNote, ReadNote), "duplicate" },
        { "completed", 0, Listing(ReadNote.Replace("\"read_note\"", "\"" + Escaped(Canary) + "\""),
            ReadNote.Replace("\"read_note\"", "\"" + Escaped(Canary) + "\"")), "registered secret" },
        { "completed", 0, Listing(ReadNote.Replace("\"type\":\"string\",\"title\"", "\"type\":\"array\",\"title\"")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"title\":\"Key\",", "\"$ref\":\"#/x\",")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"type\":\"object\",\"title\"", "\"type\":\"string\",\"title\"")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"required\":[\"key\"]", "\"required\":[\"missing\"]")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"key\":{", "\"bad key\":{").Replace("[\"key\"]", "[]")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("\"limit\":{\"type\":\"integer\",\"default\":10}", "\"limit\":{\"type\":\"integer\",\"default\":\"x\"}")), "unsupported input schema" },
        { "completed", 0, Listing(ReadNote.Replace("Read a note by key.", new string('d', 1025))), "description" },
        { "completed", 0, Listing(ReadNote.Replace("Read a note by key.", "token " + Canary)), "registered secret" },
        { "completed", 0, Listing(ReadNote.Replace("Read a note by key.", "token " + Escaped(Canary))), "registered secret" },
        { "completed", 0, Listing(ReadNote.Replace("The note key.", Escaped(Canary))), "registered secret" },
        { "completed", 0, Listing([.. Enumerable.Range(0, McpBridge.MaxListedTools + 1).Select(index => WriteNote.Replace("write_note", $"tool{index}"))]), "more than" },
        { "completed", 0, Listing(ReadNote.Replace("\"weight\":{\"type\":\"number\"}", string.Join(",",
            Enumerable.Range(0, McpBridge.MaxProperties).Select(index => $"\"p{index}\":{{\"type\":\"string\"}}")))), "unsupported input schema" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Listing_RefusesUnreachableSlowMalformedOrIncompleteServers(string status, int? exitCode, string output, string expected)
    {
        _next = () => new(status, exitCode, output);
        var bridge = Bridge();

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => bridge.ListAsync(CancellationToken.None));

        Assert.StartsWith("Local MCP server 'notes'", refusal.Message);
        Assert.Contains(expected, refusal.Message);
        Assert.DoesNotContain(Canary, refusal.Message);
        Assert.Empty(bridge.Tools);
    }

    [Fact]
    public async Task Listing_RefusesWhenTheServerCannotBeRun()
    {
        var bridge = new McpBridge(Notes, (_, _, _, _) => throw new InvalidOperationException("wrapper failed"), () =>
        {
            _kills++;
            return Task.CompletedTask;
        }, _evidence);

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => bridge.ListAsync(CancellationToken.None));
        Assert.Contains("could not run", refusal.Message);
        Assert.Equal(1, _kills);
    }

    [Fact]
    public async Task Contract_ChangesWithTheAdmittedDescriptionOrSchemaButNotWithListingOrder()
    {
        var first = Bridge(Notes with { AllowedTools = ["read_note", "write_note"] });
        await first.ListAsync(CancellationToken.None);
        _next = () => new("completed", 0, Listing(WriteNote, ReadNote));
        var reordered = Bridge(Notes with { AllowedTools = ["write_note", "read_note"] });
        await reordered.ListAsync(CancellationToken.None);
        _next = () => new("completed", 0, Listing(ReadNote.Replace("Read a note", "Fetch a note"), WriteNote));
        var changed = Bridge(Notes with { AllowedTools = ["read_note", "write_note"] });
        await changed.ListAsync(CancellationToken.None);

        Assert.Equal(first.Contract, reordered.Contract);
        Assert.NotEqual(first.Contract, changed.Contract);
        // A contract approved earlier is enforced: a server that now advertises something else is refused.
        _next = () => new("completed", 0, Listing(ReadNote.Replace("Read a note", "Fetch a note")));
        var admitted = Bridge(Notes with { Contract = new string('0', 64) });
        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => admitted.ListAsync(CancellationToken.None));
        Assert.Contains("changed since it was admitted", refusal.Message);
    }

    public static TheoryData<string, string> InvalidArguments => new()
    {
        { "{}", "missing required argument 'key'" },
        { """{"key":"a","other":1}""", "unexpected argument 'other'" },
        { """{"key":1}""", "argument 'key' must be a string" },
        { """{"key":"a","limit":1.5}""", "argument 'limit' must be an integer" },
        { """{"key":"a","limit":"1"}""", "argument 'limit' must be an integer" },
        { """{"key":"a","weight":true}""", "argument 'weight' must be a number" },
        { """{"key":"a","exact":"yes"}""", "argument 'exact' must be a boolean" },
        { """{"key":null}""", "argument 'key' must be a string" },
        { $$"""{"key":"{{new string('k', McpBridge.MaxArgumentBytes)}}"}""", "arguments exceed 16384 bytes" },
        { $$"""{"key":"{{Canary}}"}""", "argument contains a registered secret" }
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task Call_ValidatesArgumentsAgainstTheAdmittedContractBeforeDispatch(string arguments, string reason)
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _calls.Clear();

        var result = await bridge.CallAsync(bridge.Tools[0], JsonNode.Parse(arguments)!.AsObject(), CancellationToken.None);

        Assert.Equal(new HostToolResult("rejected", "", null, reason), result);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Call_SendsOnlyTheServerToolNameAndValidatedArguments()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _next = () => new("completed", 0, CallResult("""{"content":[{"type":"text","text":"alpha"},{"type":"text","text":"beta"}]}"""));

        var result = await bridge.CallAsync(bridge.Tools[0], JsonNode.Parse("""{"key":"k","limit":3,"exact":true,"weight":0.5}""")!.AsObject(),
            CancellationToken.None);

        Assert.Equal(new HostToolResult("completed", "alpha\nbeta", 0, null), result);
        var request = JsonNode.Parse(_calls[^1].StandardInput!)!;
        Assert.Equal("tools/call", request["method"]!.GetValue<string>());
        Assert.Equal("""{"name":"read_note","arguments":{"key":"k","limit":3,"exact":true,"weight":0.5}}""",
            request["params"]!.ToJsonString());
    }

    public static TheoryData<string, int?, string, HostToolResult> CallOutcomes => new()
    {
        { "completed", 0, CallResult("""{"content":[{"type":"text","text":"bad key"}],"isError":true}"""),
            new("failed", "bad key", null, "MCP tool reported an error") },
        { "completed", 0, CallResult("""{"content":[{"type":"image","data":"AA==","mimeType":"image/png"}]}"""),
            new("rejected", "", null, "unsupported MCP content") },
        { "completed", 0, CallResult("""{"content":"text"}"""), new("rejected", "", null, "malformed MCP reply") },
        { "completed", 0, """{"jsonrpc":"2.0","id":2,"error":{"code":-32602,"message":"bad"}}""",
            new("failed", "", null, "MCP error -32602") },
        { "completed", 0, CallResult($$"""{"content":[{"type":"text","text":"{{Canary}}"}]}"""),
            new("rejected", "", null, "output contains a registered secret") },
        { "completed", 0, CallResult($$"""{"content":[{"type":"text","text":"{{Escaped(Canary)}}"}]}"""),
            new("rejected", "", null, "output contains a registered secret") },
        { "completed", 0, CallResult($$"""{"content":[{"type":"text","text":"{{Escaped(Canary)}}"}],"isError":true}"""),
            new("rejected", "", null, "output contains a registered secret") },
        { "completed", 0, CallResult("""{"content":[{"type":"text","text":"x"}],"isError":"true"}"""),
            new("rejected", "", null, "malformed MCP reply") },
        { "completed", 0, CallResult("""{"content":[{"type":"text","text":"x"}],"isError":null}"""),
            new("rejected", "", null, "malformed MCP reply") },
        { "completed", 2, "", new("rejected", "", null, "MCP server closed before responding") },
        { "completed", 3, "", new("rejected", "", null, "malformed MCP reply") },
        { "completed", 5, "", new("rejected", "", null, "MCP server refused initialization") },
        { "completed", 7, "", new("rejected", "", null, "MCP server command not found") },
        { "completed", 127, "", new("rejected", "", null, "python3 is not available in the Task image") },
        { "completed", 0, CallResult("""{"content":[{"text":"untyped"}]}"""), new("rejected", "", null, "malformed MCP reply") },
        { "timeout", null, "", new("rejected", "", null, "timed out after 60 seconds") },
        { "oversize", null, "", new("rejected", "", null, "MCP reply exceeds the output limit") }
    };

    [Theory]
    [MemberData(nameof(CallOutcomes))]
    public async Task Call_MapsServerRepliesWithoutTrustingThem(string status, int? exitCode, string output, HostToolResult expected)
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _next = () => new(status, exitCode, output);

        Assert.Equal(expected, await bridge.CallAsync(bridge.Tools[0], JsonNode.Parse("""{"key":"k"}""")!.AsObject(),
            CancellationToken.None));
    }

    [Fact]
    public async Task Call_AfterAnUnverifiedCleanupIsRefusedWithoutDispatch()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _next = () => throw new IOException("exec lost");
        _kill = () => throw new InvalidOperationException("survivors");

        Assert.Equal("MCP server failure", (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Reason);
        int dispatched = _calls.Count;
        Assert.Equal("MCP workload cleanup unverified",
            (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Reason);
        Assert.Equal(dispatched, _calls.Count);
    }

    [Fact]
    public async Task Call_CancellationStopsTheServerAndPropagates()
    {
        var bridge = new McpBridge(Notes, async (commandLine, standardInput, timeout, token) =>
        {
            _calls.Add((commandLine, standardInput, timeout));
            if (_calls.Count == 1)
            {
                return new("completed", 0, Listing(ReadNote));
            }
            await Task.Delay(Timeout.Infinite, token);
            return new("completed", 0, "");
        }, () =>
        {
            _kills++;
            return Task.CompletedTask;
        }, _evidence);
        await bridge.ListAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, cancel.Token));
        Assert.Equal(2, _kills); // once after listing, once for the cancelled call
    }

    [Fact]
    public async Task Call_RefusesAToolThisBridgeDidNotAdmit()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _calls.Clear();
        var forged = bridge.Tools[0] with { Name = "write_note", ModelName = "mcp_notes_write_note" };

        Assert.Equal(new HostToolResult("rejected", "", null, "tool not admitted by this MCP server"),
            await bridge.CallAsync(forged, new() { ["key"] = "k" }, CancellationToken.None));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Call_EveryDispatchStopsTheServerAndAnUnverifiedStopPoisonsTheBridge()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        Assert.Equal(1, _kills);
        _next = () => new("completed", 0, CallResult("""{"content":[{"type":"text","text":"ok"}]}"""));
        Assert.Equal("completed", (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Status);
        Assert.Equal(2, _kills);

        _kill = () => throw new InvalidOperationException("survivors");
        Assert.Equal("MCP workload cleanup unverified",
            (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Reason);
        int dispatched = _calls.Count;
        Assert.Equal("MCP workload cleanup unverified",
            (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Reason);
        Assert.Equal(dispatched, _calls.Count);
    }

    [Fact]
    public async Task Listing_RefusesWhenAFailedServerCannotBeStopped()
    {
        _next = () => new("timeout", null, "");
        _kill = () => throw new InvalidOperationException("survivors");

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => Bridge().ListAsync(CancellationToken.None));

        Assert.Contains("workload cleanup unverified", refusal.Message);
    }

    [Fact]
    public async Task Call_ATimeoutWhoseServerCannotBeStoppedReportsUnverifiedCleanup()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        _next = () => new("timeout", null, "");
        _kill = () => throw new InvalidOperationException("survivors");

        Assert.Equal("MCP workload cleanup unverified",
            (await bridge.CallAsync(bridge.Tools[0], new() { ["key"] = "k" }, CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task Functions_AcceptJsonNodeAndClrArgumentsAndCheckNulls()
    {
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        var configuration = ComparisonPreflight.Effective(new ConfigurationDraft("mcp", new(ModelStrategyKind.Fixed, "model"),
            McpServers: [Notes]));
        var handlers = new HostToolHandlers((_, _, _, _) => throw new InvalidOperationException(), () => Task.CompletedTask,
            _evidence, configuration: configuration);
        var function = Assert.Single(bridge.CreateFunctions(handlers));
        _next = () => new("completed", 0, CallResult("""{"content":[{"type":"text","text":"ok"}]}"""));

        await function.InvokeAsync(new() { ["key"] = JsonValue.Create("k"), ["limit"] = 3 });
        Assert.Equal("""{"name":"read_note","arguments":{"key":"k","limit":3}}""",
            JsonNode.Parse(_calls[^1].StandardInput!)!["params"]!.ToJsonString());
        int dispatched = _calls.Count;
        var rejected = await function.InvokeAsync(new() { ["key"] = null });
        Assert.Equal("argument 'key' must be a string",
            Assert.IsType<JsonElement>(rejected).Deserialize<HostToolResult>(JsonSerializerOptions.Web)!.Reason);
        Assert.Equal(dispatched, _calls.Count);
    }

    [Fact]
    public async Task Functions_CallerCancellationStopsTheServerAndRecordsTheCancelledCall()
    {
        var bridge = new McpBridge(Notes, async (commandLine, standardInput, timeout, token) =>
        {
            _calls.Add((commandLine, standardInput, timeout));
            if (_calls.Count == 1)
            {
                return new("completed", 0, Listing(ReadNote));
            }
            await Task.Delay(Timeout.Infinite, token);
            return new("completed", 0, "");
        }, () =>
        {
            _kills++;
            return Task.CompletedTask;
        }, _evidence);
        await bridge.ListAsync(CancellationToken.None);
        var configuration = ComparisonPreflight.Effective(new ConfigurationDraft("mcp", new(ModelStrategyKind.Fixed, "model"),
            McpServers: [Notes]));
        var handlers = new HostToolHandlers((_, _, _, _) => throw new InvalidOperationException(), () => Task.CompletedTask,
            _evidence, configuration: configuration);
        var function = Assert.Single(bridge.CreateFunctions(handlers));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await function.InvokeAsync(new() { ["key"] = "k" }, cancel.Token));

        Assert.True(_kills >= 1);
        var record = JsonNode.Parse(File.ReadAllLines(Path.Combine(_root, "evidence", "tools.jsonl"))[^1])!;
        Assert.Equal("mcp_notes_read_note", record["tool"]!.GetValue<string>());
        Assert.Contains("cancelled", record.ToJsonString());
    }

    [Fact]
    public async Task Functions_RouteThroughHostToolGatingAndRecordTheModelName()
    {
        var configuration = ComparisonPreflight.Effective(new ConfigurationDraft("mcp", new(ModelStrategyKind.Fixed, "model"),
            ["view"], McpServers: [Notes]));
        var bridge = Bridge();
        await bridge.ListAsync(CancellationToken.None);
        var events = new List<ExecutionEvent>();
        using var stop = new CancellationTokenSource();
        var handlers = new HostToolHandlers((_, _, _, _) => throw new InvalidOperationException("executor must not run"),
            () => Task.CompletedTask, _evidence, new SyncProgress(events.Add), stop.Token, configuration);
        var function = Assert.Single(bridge.CreateFunctions(handlers));
        Assert.Equal(("mcp_notes_read_note", "Read a note by key."), (function.Name, function.Description));
        Assert.Equal(bridge.Tools[0].InputSchema.ToJsonString(), function.JsonSchema.GetRawText());
        _next = () => new("completed", 0, CallResult("""{"content":[{"type":"text","text":"alpha"}]}"""));

        var completed = await function.InvokeAsync(new() { ["key"] = JsonSerializer.SerializeToElement("k") });
        Assert.Equal(new HostToolResult("completed", "alpha", 0, null),
            Assert.IsType<JsonElement>(completed).Deserialize<HostToolResult>(JsonSerializerOptions.Web));
        int dispatched = _calls.Count;
        stop.Cancel();
        var ended = await function.InvokeAsync(new() { ["key"] = JsonSerializer.SerializeToElement("k") });
        Assert.Equal("run ended", Assert.IsType<JsonElement>(ended).Deserialize<HostToolResult>(JsonSerializerOptions.Web)!.Reason);
        Assert.Equal(dispatched, _calls.Count);

        Assert.Equal([(RunEventKind.ToolStarted, "mcp_notes_read_note"), (RunEventKind.ToolCompleted, "mcp_notes_read_note"),
            (RunEventKind.ToolFailed, "mcp_notes_read_note")], events.Select(item => (item.Kind, item.Name)));
        var records = File.ReadAllLines(Path.Combine(_root, "evidence", "tools.jsonl")).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.Equal(["mcp_notes_read_note", "mcp_notes_read_note"], records.Select(record => record["tool"]!.GetValue<string>()));
        Assert.DoesNotContain(records, record => record.ToJsonString().Contains("\"k\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Functions_RefuseAToolTheConfigurationDoesNotAllow()
    {
        var bridge = Bridge(Notes with { AllowedTools = ["read_note", "write_note"] });
        await bridge.ListAsync(CancellationToken.None);
        var configuration = ComparisonPreflight.Effective(new ConfigurationDraft("mcp", new(ModelStrategyKind.Fixed, "model"),
            McpServers: [Notes]));
        var handlers = new HostToolHandlers((_, _, _, _) => throw new InvalidOperationException(), () => Task.CompletedTask,
            _evidence, configuration: configuration);
        int listed = _calls.Count;

        var write = bridge.CreateFunctions(handlers).Single(function => function.Name == "mcp_notes_write_note");
        var result = await write.InvokeAsync(new() { ["key"] = JsonSerializer.SerializeToElement("k") });

        Assert.Equal("tool not permitted by the Configuration",
            Assert.IsType<JsonElement>(result).Deserialize<HostToolResult>(JsonSerializerOptions.Web)!.Reason);
        Assert.Equal(listed, _calls.Count);
    }

    private sealed class SyncProgress(Action<ExecutionEvent> report) : IProgress<ExecutionEvent>
    {
        public void Report(ExecutionEvent value) => report(value);
    }
}
