using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class HostToolHandlersTests : IDisposable
{
    private const string Canary = "ghu_canarysecretvalue";
    private readonly string _root = Directory.CreateTempSubdirectory("icr-tools-").FullName;
    private readonly List<(IReadOnlyList<string> CommandLine, string? StandardInput, TimeSpan Timeout)> _calls = [];
    private readonly EvidenceStore _evidence;
    private Func<ExecutorProcessResult> _next = () => new("completed", 0, "ok");
    private Func<Task> _kill = () => Task.CompletedTask;
    private int _kills;

    public HostToolHandlersTests()
    {
        _evidence = new EvidenceStore(Path.Combine(_root, "evidence"));
        _evidence.AddSecret(Canary);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private HostToolHandlers Handlers(ComparisonCore.Configuration? configuration = null) => new(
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
        _evidence, configuration: configuration);

    private sealed class Events : IProgress<ComparisonCore.ExecutionEvent>
    {
        public List<ComparisonCore.ExecutionEvent> Items { get; } = [];
        public void Report(ComparisonCore.ExecutionEvent value)
        {
            lock (Items)
            {
                Items.Add(value);
            }
        }
    }

    [Fact]
    public async Task ConfiguredTools_BlockDirectDispatchOfDeniedAndHiddenTools()
    {
        var configuration = ComparisonPreflight.Effective(new ComparisonCore.ConfigurationDraft("read-only",
            new(ComparisonCore.ModelStrategyKind.Fixed, "test-model"), ["view", "grep"], ["grep"]));
        var tools = Handlers(configuration);

        Assert.Equal("rejected", (await tools.GrepAsync("pattern")).Status);
        Assert.Equal("rejected", (await tools.CreateAsync("new.txt", "text")).Status);
        Assert.Empty(_calls);
        Assert.Equal("completed", (await tools.ViewAsync("existing.txt")).Status);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task StoppedRun_RejectsNewCallsWithoutDispatchingThem()
    {
        var events = new Events();
        using var stop = new CancellationTokenSource();
        var tools = new HostToolHandlers((commandLine, standardInput, timeout, _) =>
        {
            _calls.Add((commandLine, standardInput, timeout));
            return Task.FromResult(_next());
        }, () => Task.CompletedTask, _evidence, events, stop.Token);

        await tools.ViewAsync("slugify.py");
        stop.Cancel();
        var ended = await tools.BashAsync("ls", 5);

        Assert.Single(_calls);
        Assert.Equal(("rejected", "run ended"), (ended.Status, ended.Reason));
        Assert.Equal("run ended", Records()[^1].GetProperty("reason").GetString());
        Assert.Equal(
            [new(ComparisonCore.RunEventKind.ToolStarted, "view"), new(ComparisonCore.RunEventKind.ToolCompleted, "view"),
                new(ComparisonCore.RunEventKind.ToolFailed, "bash")],
            events.Items);
    }

    [Fact]
    public async Task StoppedRun_CancelsTheCallInFlightAndStopsTheWorkload()
    {
        using var stop = new CancellationTokenSource();
        var dispatched = new TaskCompletionSource();
        var tools = new HostToolHandlers(async (_, _, _, token) =>
        {
            dispatched.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new("completed", 0, "");
        }, () =>
        {
            _kills++;
            return Task.CompletedTask;
        }, _evidence, stop: stop.Token);

        var call = tools.BashAsync("sleep 300", 600);
        await dispatched.Task;
        stop.Cancel();
        var ended = await call.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("run ended", ended.Reason);
        Assert.Equal(1, _kills);
    }

    private JsonElement[] Records() => File.ReadAllLines(Path.Combine(_evidence.Directory, "tools.jsonl"))
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    [Theory]
    [InlineData("slugify.py", "/workspace/slugify.py")]
    [InlineData("/workspace/a/./b/../c.txt", "/workspace/a/./b/../c.txt")]
    [InlineData("../etc/passwd", null)]
    [InlineData("/workspace/../etc/passwd", null)]
    [InlineData("/etc/passwd", null)]
    [InlineData("/workspacex/file", null)]
    [InlineData("a\nb", null)]
    [InlineData("", null)]
    public void ResolvePath_AnchorsRelativePathsAndRejectsEscapes(string path, string? expected) =>
        Assert.Equal(expected, HostToolHandlers.ResolvePath(path));

    [Fact]
    public async Task EntryPoints_DispatchOneWorkspaceBoundArgvEach()
    {
        var tools = Handlers();

        await tools.BashAsync("ls", 5);
        await tools.ViewAsync("slugify.py");
        await tools.CreateAsync("new.txt", "text");
        await tools.EditAsync("slugify.py", "old", "new");
        await tools.GrepAsync("def ");
        await tools.GlobAsync("**/*.py");

        Assert.Equal(6, _calls.Count);
        Assert.Equal([HostToolHandlers.ConfineWorkspace, "bash", "/bin/bash", "-c", "ls"], _calls[0].CommandLine);
        Assert.All(_calls.Skip(1), call => Assert.Equal([HostToolHandlers.ConfineWorkspace, "files"], call.CommandLine.Take(2)));
        Assert.Equal(TimeSpan.FromSeconds(5), _calls[0].Timeout);
        Assert.Equal("/workspace/slugify.py", _calls[1].CommandLine[^1]);
        Assert.Equal("/workspace/new.txt", _calls[2].CommandLine[^1]);
        Assert.Equal("text", _calls[2].StandardInput);
        Assert.Equal(["/workspace/slugify.py", "old", "new"], _calls[3].CommandLine.Skip(6).Take(3));
        Assert.Equal(["def ", "/workspace"], _calls[4].CommandLine.Skip(6));
        Assert.Equal(["**/*.py", "/workspace"], _calls[5].CommandLine.Skip(6));
        Assert.All(_calls.Skip(1), call => Assert.Equal(HostToolHandlers.FileToolTimeout, call.Timeout));
        Assert.Equal(1, _kills);
        Assert.All(Records(), record => Assert.Equal("completed", record.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task SessionOptions_RegisterOnlyVisibleToolsWithTheConfiguredReasoningAndPermissions()
    {
        var configuration = ComparisonPreflight.Effective(new ComparisonCore.ConfigurationDraft("read-only",
            new(ComparisonCore.ModelStrategyKind.Fixed, "test-model"), ["view", "grep"], ["grep"], "high"));
        var options = SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence),
            SdkRuntimeGate.CreateToolDefinitions(Handlers()), "test-model", configuration);

        Assert.Equal(["grep", "view"], options.Tools!.Definitions!.OfType<AIFunction>().Select(tool => tool.Name).Order());
        Assert.Equal(new ToolSet().AddCustom("grep").AddCustom("view"), options.Tools.AvailableTools);
        Assert.Equal("high", options.Inference?.ReasoningEffort);
        var auto = new PermissionInvocation { ApprovalPolicy = new() { HostAutoApprovalAllowed = true, CanAcceptAssistedApproval = false } };
        Assert.Equal("reject", (await options.Permissions!.OnRequest!(Custom("grep"), auto)).Kind);
        Assert.Equal("approve-once", (await options.Permissions.OnRequest(Custom("view"), auto)).Kind);

        var none = SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence),
            SdkRuntimeGate.CreateToolDefinitions(Handlers()), "test-model", configuration with { Tools = [], DeniedTools = [] });
        Assert.Empty(none.Tools!.Definitions!);
        Assert.Empty(none.Tools.AvailableTools!);
        Assert.Null(SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence), []).Inference.ReasoningEffort);

        static PermissionRequestCustomTool Custom(string name) => new() { ToolName = name, ToolDescription = "ignored" };
    }

    [Fact]
    public void SessionOptions_RequestAmbientContextAndStateOffExplicitlyForEverySession()
    {
        var configuration = ComparisonPreflight.Effective(new ComparisonCore.ConfigurationDraft("explicit",
            new(ComparisonCore.ModelStrategyKind.Fixed, "test-model")));
        foreach (var options in new[]
        {
            SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence), [], "test-model", configuration),
            SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence), [])
        })
        {
            Assert.False(options.EnableConfigDiscovery);
            Assert.True(options.Instructions?.SkipCustomInstructions);
            Assert.False(options.Skills?.Enabled);
            Assert.False(options.State?.Memory?.Enabled);
            Assert.False(options.State?.EnableCrossSessionStore);
            Assert.True(options.State?.SkipEmbeddingRetrieval);
            Assert.False(options.Tools?.Search?.Enabled);
            Assert.False(options.Hooks?.EnableRepositoryHooks);
            Assert.False(options.Hooks?.EnableHostHooks);
            Assert.False(options.GitHub?.TelemetryEnabled);
        }
    }
    [Fact]
    public async Task SdkDefinitions_ForwardNamedArgumentsAndReturnHandlerOutput()
    {
        var definitions = SdkRuntimeGate.CreateToolDefinitions(Handlers());
        var options = SdkRuntimeGate.CreateSessionOptions(_evidence, new SdkUsageEvidence(_evidence), definitions);
        var registered = options.Tools!.Definitions!.OfType<AIFunction>().ToDictionary(tool => tool.Name);

        var calls = new (string Name, AIFunctionArguments Arguments)[]
        {
            ("bash", new() { ["command"] = "ls", ["timeoutSeconds"] = 5 }),
            ("create", new() { ["path"] = "new.txt", ["fileText"] = "text" }),
            ("edit", new() { ["path"] = "new.txt", ["oldStr"] = "text", ["newStr"] = "new" }),
            ("glob", new() { ["pattern"] = "*.txt", ["path"] = "subdir" }),
            ("grep", new() { ["pattern"] = "new" }),
            ("view", new() { ["path"] = "new.txt" })
        };

        Assert.Equal(calls.Select(call => call.Name), registered.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, arguments) in calls)
        {
            object? result = await registered[name].InvokeAsync(arguments);
            Assert.Equal(new HostToolResult("completed", "ok", 0, null),
                Assert.IsType<JsonElement>(result).Deserialize<HostToolResult>(JsonSerializerOptions.Web));
        }

        Assert.Equal(TimeSpan.FromSeconds(5), _calls[0].Timeout);
        Assert.Equal("ls", _calls[0].CommandLine[^1]);
        Assert.Equal("text", _calls[1].StandardInput);
        Assert.Equal(["/workspace/new.txt", "text", "new"], _calls[2].CommandLine.Skip(6).Take(3));
        Assert.Equal(["*.txt", "/workspace/subdir"], _calls[3].CommandLine.Skip(6));
        Assert.Equal(["new", "/workspace"], _calls[4].CommandLine.Skip(6));
        Assert.Equal("/workspace/new.txt", _calls[5].CommandLine[^1]);
    }

    [Fact]
    public async Task SdkDefinition_PreservesRejectedPathResultWithoutDispatching()
    {
        var view = SdkRuntimeGate.CreateToolDefinitions(Handlers()).Single(tool => tool.Name == "view");

        object? result = await view.InvokeAsync(new() { ["path"] = "../outside.txt" });

        Assert.Equal(new HostToolResult("rejected", "", null, "path outside /workspace"),
            Assert.IsType<JsonElement>(result).Deserialize<HostToolResult>(JsonSerializerOptions.Web));
        Assert.Empty(_calls);
        Assert.Equal("rejected", Assert.Single(Records()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task PathEscapes_AreRejectedBeforeDispatchOrFromTheExecutorCheck()
    {
        var tools = Handlers();

        var results = new[]
        {
            await tools.ViewAsync("../etc/passwd"),
            await tools.CreateAsync("/etc/cron.d/x", "x"),
            await tools.EditAsync("/workspace/../root/x", "a", "b"),
            await tools.GrepAsync("x", "/proc"),
            await tools.GlobAsync("../*"),
            await tools.GlobAsync("/etc/*")
        };
        Assert.Empty(_calls);

        _next = () => new("completed", 86, "");
        results = [.. results, await tools.ViewAsync("link-to-etc/passwd")];

        Assert.All(results, result =>
        {
            Assert.Equal("rejected", result.Status);
            Assert.Equal("path outside /workspace", result.Reason);
        });
        Assert.Equal(7, Records().Length);
        Assert.All(Records(), record => Assert.Equal("path outside /workspace", record.GetProperty("reason").GetString()));
    }

    [Theory]
    [InlineData("oversize", "output exceeds 65536 bytes")]
    [InlineData("timeout", "timed out after 30 seconds")]
    public async Task OversizeAndTimeout_AreRejectedRecordedAndCleanedUp(string status, string reason)
    {
        _next = () => new(status, null, "");

        var result = await Handlers().ViewAsync("big.txt");

        Assert.Equal(new HostToolResult("rejected", "", null, reason), result);
        Assert.Equal(1, _kills);
        var record = Assert.Single(Records());
        Assert.Equal("view", record.GetProperty("tool").GetString());
        Assert.Equal(reason, record.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Secrets_NeverReachTheExecutorOrEvidence()
    {
        var tools = Handlers();

        var inArgs = await tools.BashAsync($"echo {Canary}");
        var inStdin = await tools.CreateAsync("token.txt", $"token={Canary}");
        var inEdit = await tools.EditAsync("a.txt", "x", Canary);
        Assert.Empty(_calls);

        _next = () => new("completed", 0, $"leaked {Canary}");
        var inOutput = await tools.ViewAsync("a.txt");

        Assert.All([inArgs, inStdin, inEdit], result => Assert.Equal("argument contains a registered secret", result.Reason));
        Assert.Equal(new HostToolResult("rejected", "", null, "output contains a registered secret"), inOutput);
        Assert.DoesNotContain(Canary, File.ReadAllText(Path.Combine(_evidence.Directory, "tools.jsonl")));
        Assert.Empty(_evidence.ScanTree(_evidence.Directory));
    }

    [Fact]
    public async Task FailedCleanup_PoisonsTheExecutor()
    {
        _kill = () => throw new InvalidOperationException("Workload processes survived termination: 1");
        var tools = Handlers();

        var first = await tools.BashAsync("sleep 1 &");
        var second = await tools.ViewAsync("a.txt");

        Assert.Equal("executor cleanup unverified", first.Reason);
        Assert.Equal("executor cleanup unverified", second.Reason);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task Evidence_RecordsOnlyBoundedFields()
    {
        _next = () => new("completed", 3, "raw-output");

        var result = await Handlers().BashAsync("raw-command; exit 3");

        Assert.Equal(new HostToolResult("failed", "raw-output", 3, "exit code 3"), result);
        string line = File.ReadAllText(Path.Combine(_evidence.Directory, "tools.jsonl"));
        Assert.DoesNotContain("raw-command", line);
        Assert.DoesNotContain("raw-output", line);
        Assert.Equal(
            ["argsSha256", "durationMs", "exitCode", "outputBytes", "reason", "status", "time", "tool"],
            Records()[0].EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task UnavailableConfinement_IsRejectedAndRecorded()
    {
        _next = () => new("completed", 91, "confine-workspace: unavailable\n");

        var result = await Handlers().BashAsync("touch /tmp/x");

        Assert.Equal(new HostToolResult("rejected", "", null, "workspace confinement unavailable"), result);
        Assert.Equal("workspace confinement unavailable", Assert.Single(Records()).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ExecutorException_IsRecordedAndCleanedUp()
    {
        _next = () => throw new IOException("pipe closed");

        var result = await Handlers().CreateAsync("a.txt", "x");

        Assert.Equal(new HostToolResult("rejected", "", null, "executor failure"), result);
        Assert.Equal(1, _kills);
        Assert.Equal("executor failure", Assert.Single(Records()).GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(601)]
    public async Task Bash_RejectsOutOfRangeTimeouts(int seconds)
    {
        var result = await Handlers().BashAsync("ls", seconds);

        Assert.Equal("invalid timeout", result.Reason);
        Assert.Empty(_calls);
    }
}
