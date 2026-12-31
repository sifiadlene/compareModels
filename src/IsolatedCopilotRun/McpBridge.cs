using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ComparisonCore;
using Microsoft.Extensions.AI;

namespace IsolatedCopilotRun;

/// <summary>An allowlisted MCP tool as admitted: the server's name, the session name and the bounded input contract.</summary>
public sealed record McpTool(string Name, string ModelName, string Description, JsonObject InputSchema);

/// <summary>
/// Host-mediated access to one local MCP server. The server never talks to the agent: every listing or call runs
/// <see cref="Driver"/> in the server's own token-free, network-denied workload through <paramref name="run"/>, which
/// starts the configured command, performs the MCP stdio handshake and returns one reply. Only allowlisted tools whose
/// input schema fits a bounded subset are exposed; arguments are checked against that contract before dispatch, and
/// replies are parsed without trusting them.
/// </summary>
public sealed partial class McpBridge(McpServerSettings server, ExecutorToolRunner run, Func<Task> killWorkload,
    EvidenceStore evidence)
{
    public const int MaxListedTools = 128;
    public const int MaxProperties = 32;
    public const int MaxDescription = 1024;
    public const int MaxArgumentBytes = 16 * 1024;
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// In-guest MCP client. Reads one request line from stdin, starts the server (stderr discarded, cwd /workspace),
    /// initializes it, sends the request as id 2, refuses server-to-client requests and prints only the final reply. A paged
    /// tools/list is followed through its cursors in the same server session (at most 16 pages) and printed as one reply.
    /// Exit codes: 2 server closed, 3 malformed reply, 4 oversize reply, 5 initialization refused, 6 driver error,
    /// 7 server command not found.
    /// </summary>
    public const string Driver = """
        import json, subprocess, sys
        LIMIT = 1 << 20
        PAGES = 16
        TOOLS = 128
        p = None
        def send(message):
            p.stdin.write((json.dumps(message) + "\n").encode())
            p.stdin.flush()
        def receive(expected):
            while True:
                line = p.stdout.readline(LIMIT + 1)
                if not line:
                    sys.exit(2)
                if len(line) > LIMIT:
                    sys.exit(4)
                line = line.strip()
                if not line:
                    continue
                try:
                    message = json.loads(line)
                except ValueError:
                    sys.exit(3)
                if not isinstance(message, dict):
                    sys.exit(3)
                if "method" in message:
                    if "id" in message:
                        send({"jsonrpc": "2.0", "id": message["id"], "error": {"code": -32601, "message": "not supported"}})
                    continue
                if message.get("id") != expected or message.get("jsonrpc") != "2.0":
                    sys.exit(3)
                return message, line
        def pages(result):
            tools = []
            for page in range(3, 3 + PAGES):
                if not isinstance(result.get("tools"), list):
                    sys.exit(3)
                tools.extend(result["tools"])
                cursor = result.get("nextCursor")
                if cursor is None or len(tools) > TOOLS:
                    return json.dumps({"jsonrpc": "2.0", "id": 2, "result": {"tools": tools}}).encode()
                if not isinstance(cursor, str):
                    sys.exit(3)
                send({"jsonrpc": "2.0", "id": page, "method": "tools/list", "params": {"cursor": cursor}})
                message, _ = receive(page)
                if not isinstance(message.get("result"), dict):
                    sys.exit(3)
                result = message["result"]
            sys.exit(4)
        def main():
            global p
            request = json.loads(sys.stdin.readline())
            try:
                p = subprocess.Popen(sys.argv[1:], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.DEVNULL, cwd="/workspace")
            except OSError:
                sys.exit(7)
            try:
                send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18",
                      "capabilities": {}, "clientInfo": {"name": "compareModels", "version": "1"}}})
                initialized, _ = receive(1)
                if "result" not in initialized:
                    sys.exit(5)
                send({"jsonrpc": "2.0", "method": "notifications/initialized"})
                send({"jsonrpc": "2.0", "id": 2, "method": request["method"], "params": request.get("params", {})})
                message, reply = receive(2)
                if request["method"] == "tools/list" and isinstance(message.get("result"), dict) \
                        and "nextCursor" in message["result"]:
                    reply = pages(message["result"])
            except (BrokenPipeError, ConnectionResetError):
                sys.exit(2)
            if len(reply) > 60000:
                sys.exit(4)
            sys.stdout.buffer.write(reply + b"\n")
            sys.stdout.flush()
        try:
            main()
        except SystemExit:
            raise
        except BaseException:
            sys.exit(6)
        finally:
            if p is not None:
                try:
                    p.kill()
                except OSError:
                    pass
        """;

    private static readonly string[] ArgumentTypes = ["string", "integer", "number", "boolean"];
    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private bool _poisoned;

    public McpServerSettings Server => server;

    /// <summary>The admitted tools, ordered by name; empty until <see cref="ListAsync"/> succeeds.</summary>
    public ImmutableArray<McpTool> Tools { get; private set; } = [];

    /// <summary>SHA-256 of the admitted tool contract; null until <see cref="ListAsync"/> succeeds.</summary>
    public string? Contract { get; private set; }

    public static string ModelName(string server, string tool) => $"mcp_{server}_{tool}";

    /// <summary>The session tool names a Configuration's MCP servers add; server names contain no underscore.</summary>
    public static IEnumerable<string> ToolNames(Configuration configuration) => configuration.McpServers.IsDefault ? []
        : configuration.McpServers.SelectMany(item => item.AllowedTools.Select(tool => ModelName(item.Name, tool)));

    /// <summary>Lists the server's tools and admits the allowlisted ones, or refuses the server.</summary>
    public async Task ListAsync(CancellationToken cancellationToken)
    {
        var outcome = await DispatchAsync(new JsonObject { ["method"] = "tools/list", ["params"] = new JsonObject() },
            cancellationToken);
        string? failure = outcome.Failure switch
        {
            null => null,
            "timeout" => $"did not respond within {CallTimeout.TotalSeconds:0} seconds",
            "oversize" => "produced more output than the bridge accepts",
            "malformed" => "returned a malformed reply",
            "closed" => "closed before responding",
            "initialize" => "refused initialization",
            "python3" => "could not start: python3 is required in the Task packages",
            "command" => "could not start: its command was not found",
            "cleanup" => "could not be stopped: workload cleanup unverified",
            _ => "could not run"
        };
        if (failure is null && evidence.ContainsSecret(outcome.Output!))
        {
            failure = "returned a registered secret";
        }
        if (failure is null)
        {
            var (result, refusal) = ReadResult(outcome.Output!);
            failure = refusal ?? Admit(result!["tools"]);
        }
        if (failure is not null)
        {
            throw new ComparisonBlockedException($"Local MCP server '{server.Name}' {failure}.");
        }
    }

    private string? Admit(JsonNode? listed)
    {
        if (listed is not JsonArray tools)
        {
            return "returned a malformed reply";
        }
        if (tools.Count > MaxListedTools)
        {
            return $"lists more than {MaxListedTools} tools";
        }
        var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var entry in tools)
        {
            if (entry is not JsonObject tool || !TryString(tool["name"], out string? name) || tool["inputSchema"] is null)
            {
                return "returned a malformed reply";
            }
            if (evidence.ContainsSecret(name!))
            {
                return "returned a registered secret";
            }
            if (!byName.TryAdd(name!, tool))
            {
                return $"lists a duplicate tool '{Safe(name!)}'";
            }
        }
        var admitted = new List<McpTool>();
        foreach (string name in server.AllowedTools.Order(StringComparer.Ordinal))
        {
            if (!byName.TryGetValue(name, out var tool))
            {
                return $"does not offer allowlisted tool '{name}'";
            }
            string description = "";
            if (tool["description"] is { } text && !TryString(text, out description!))
            {
                return "returned a malformed reply";
            }
            if (description.Length > MaxDescription)
            {
                return $"describes tool '{name}' with a description over {MaxDescription} characters";
            }
            if (Canonical(tool["inputSchema"]) is not { } schema)
            {
                return $"declares an unsupported input schema for tool '{name}'";
            }
            admitted.Add(new(name, ModelName(server.Name, name),
                description.Length > 0 ? description : $"Tool {name} from local MCP server {server.Name}.", schema));
        }
        // The raw reply was scanned, but JSON escapes can hide a secret that decodes into metadata the model receives.
        if (admitted.Any(tool => evidence.ContainsSecret(tool.Description)
            || evidence.ContainsSecret(tool.InputSchema.ToJsonString(Unescaped))))
        {
            return "returned a registered secret";
        }
        string contract = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(new JsonArray(
            [.. admitted.Select(tool => (JsonNode)new JsonObject
            {
                ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.InputSchema.DeepClone()
            })]).ToJsonString())));
        if (server.Contract is not null && server.Contract != contract)
        {
            return "changed since it was admitted; prepare the Task again to review it";
        }
        Tools = [.. admitted];
        Contract = contract;
        return null;
    }

    /// <summary>The bounded schema subset: an object of named scalar properties, rewritten without extras.</summary>
    private static JsonObject? Canonical(JsonNode? node)
    {
        if (node is not JsonObject schema || schema.Any(item => item.Key is not ("type" or "title" or "description" or "properties"
                or "required" or "additionalProperties" or "$schema"))
            || !TryString(schema["type"], out string? type) || type != "object"
            || schema["additionalProperties"] is { } additional && additional.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }
        var properties = new JsonObject();
        var declared = schema["properties"] is null ? new JsonObject() : schema["properties"] as JsonObject;
        if (declared is null || declared.Count > MaxProperties)
        {
            return null;
        }
        foreach (var (name, value) in declared.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!PropertyName().IsMatch(name) || value is not JsonObject property
                || property.Any(item => item.Key is not ("type" or "title" or "description" or "default"))
                || !TryString(property["type"], out string? kind) || !ArgumentTypes.Contains(kind)
                || property["default"] is { } fallback && Check(kind!, fallback) is not null)
            {
                return null;
            }
            var canonical = new JsonObject { ["type"] = kind };
            if (property["description"] is { } text)
            {
                if (!TryString(text, out string? description) || description!.Length > MaxDescription)
                {
                    return null;
                }
                canonical["description"] = description;
            }
            properties[name] = canonical;
        }
        var required = new List<string>();
        if (schema["required"] is { } listed)
        {
            if (listed is not JsonArray names)
            {
                return null;
            }
            foreach (var entry in names)
            {
                if (!TryString(entry, out string? name) || !properties.ContainsKey(name!) || required.Contains(name!))
                {
                    return null;
                }
                required.Add(name!);
            }
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. required.Order(StringComparer.Ordinal).Select(name => (JsonNode)name)]),
            ["additionalProperties"] = false
        };
    }

    /// <summary>Calls one admitted tool. Arguments are checked against its contract before the server is started.</summary>
    public async Task<HostToolResult> CallAsync(McpTool tool, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (_poisoned)
        {
            return Reject("MCP workload cleanup unverified");
        }
        if (!Tools.Contains(tool))
        {
            return Reject("tool not admitted by this MCP server");
        }
        if (Validate(tool, arguments) is { } invalid)
        {
            return Reject(invalid);
        }
        var outcome = await DispatchAsync(new JsonObject
        {
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool.Name, ["arguments"] = arguments.DeepClone() }
        }, cancellationToken);
        if (outcome.Failure is { } failure)
        {
            return Reject(failure switch
            {
                "timeout" => $"timed out after {CallTimeout.TotalSeconds:0} seconds",
                "oversize" => "MCP reply exceeds the output limit",
                "malformed" => "malformed MCP reply",
                "closed" => "MCP server closed before responding",
                "initialize" => "MCP server refused initialization",
                "python3" => "python3 is not available in the Task image",
                "command" => "MCP server command not found",
                "cleanup" => "MCP workload cleanup unverified",
                _ => "MCP server failure"
            });
        }
        if (evidence.ContainsSecret(outcome.Output!))
        {
            return Reject("output contains a registered secret");
        }
        var (result, refusal) = ReadResult(outcome.Output!);
        if (refusal is not null)
        {
            return refusal.StartsWith("reported", StringComparison.Ordinal)
                ? new("failed", "", null, $"MCP {refusal["reported ".Length..]}")
                : Reject("malformed MCP reply");
        }
        if (result!["content"] is not JsonArray content)
        {
            return Reject("malformed MCP reply");
        }
        var text = new List<string>();
        foreach (var item in content)
        {
            if (item is not JsonObject block || !TryString(block["type"], out string? type))
            {
                return Reject("malformed MCP reply");
            }
            if (type != "text" || !TryString(block["text"], out string? value))
            {
                return Reject("unsupported MCP content");
            }
            text.Add(value!);
        }
        string output = string.Join('\n', text);
        // Text content arrives JSON-decoded, so a secret escaped in the reply is visible only here.
        if (evidence.ContainsSecret(output))
        {
            return Reject("output contains a registered secret");
        }
        if (result.TryGetPropertyValue("isError", out var error)
            && error?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Reject("malformed MCP reply");
        }
        return error?.GetValueKind() == JsonValueKind.True
            ? new("failed", output, null, "MCP tool reported an error")
            : new("completed", output, 0, null);
    }

    private string? Validate(McpTool tool, JsonObject arguments)
    {
        string json = arguments.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > MaxArgumentBytes)
        {
            return $"arguments exceed {MaxArgumentBytes} bytes";
        }
        if (evidence.ContainsSecret(json))
        {
            return "argument contains a registered secret";
        }
        var properties = tool.InputSchema["properties"]!.AsObject();
        foreach (var required in tool.InputSchema["required"]!.AsArray())
        {
            string name = required!.GetValue<string>();
            if (!arguments.ContainsKey(name))
            {
                return $"missing required argument '{name}'";
            }
        }
        foreach (var (name, value) in arguments)
        {
            if (!properties.TryGetPropertyValue(name, out var property))
            {
                return $"unexpected argument '{Safe(name)}'";
            }
            if (Check(property!["type"]!.GetValue<string>(), value) is { } type)
            {
                return $"argument '{name}' must be {type}";
            }
        }
        return null;
    }

    /// <summary>Returns the expected type phrase when <paramref name="value"/> does not have the scalar type.</summary>
    private static string? Check(string type, JsonNode? value)
    {
        var kind = value?.GetValueKind();
        return type switch
        {
            "string" when kind != JsonValueKind.String => "a string",
            "integer" when kind != JsonValueKind.Number || !JsonSerializer.SerializeToElement(value).TryGetInt64(out _) => "an integer",
            "number" when kind != JsonValueKind.Number => "a number",
            "boolean" when kind is not (JsonValueKind.True or JsonValueKind.False) => "a boolean",
            _ => null
        };
    }

    private readonly record struct Outcome(string? Failure, string? Output);

    private async Task<Outcome> DispatchAsync(JsonObject request, CancellationToken cancellationToken)
    {
        ExecutorProcessResult result;
        try
        {
            result = await run(["python3", "-I", "-c", Driver, .. server.Command], request.ToJsonString(), CallTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await CleanupAsync();
            throw;
        }
        catch (Exception)
        {
            await CleanupAsync();
            return new("failure", null);
        }
        // The driver stops the server, but only the survivor check proves nothing is left before the next call.
        if (!await CleanupAsync())
        {
            return new("cleanup", null);
        }
        return result switch
        {
            { Status: "timeout" } => new("timeout", null),
            { Status: "oversize" } or { ExitCode: 4 } => new("oversize", null),
            { Status: "invalid-utf8" } or { ExitCode: 3 } => new("malformed", null),
            { Status: not "completed" } => new("failure", null),
            { ExitCode: 0 } => new(null, result.Output),
            { ExitCode: 2 } => new("closed", null),
            { ExitCode: 5 } => new("initialize", null),
            { ExitCode: 7 } => new("command", null),
            { ExitCode: 127 } => new("python3", null),
            _ => new("failure", null)
        };
    }

    /// <summary>Reads a JSON-RPC 2.0 reply with id 2: its result object, or a refusal ("reported error N" for an error reply).</summary>
    private static (JsonObject? Result, string? Refusal) ReadResult(string output)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(output);
        }
        catch (JsonException)
        {
            return (null, "returned a malformed reply");
        }
        if (root is not JsonObject reply || !TryString(reply["jsonrpc"], out string? version) || version != "2.0"
            || reply["id"] is not JsonValue id || id.GetValueKind() != JsonValueKind.Number || !id.TryGetValue(out int number) || number != 2)
        {
            return (null, "returned a malformed reply");
        }
        if (reply["error"] is JsonObject error && error["code"] is JsonValue code && code.TryGetValue(out int value))
        {
            return (null, $"reported error {value}");
        }
        return reply["result"] is JsonObject result ? (result, null) : (null, "returned a malformed reply");
    }

    private async Task<bool> CleanupAsync()
    {
        try
        {
            await killWorkload();
            return true;
        }
        catch (Exception)
        {
            _poisoned = true;
            return false;
        }
    }

    /// <summary>Session functions for the admitted tools, each gated like a host tool by <paramref name="handlers"/>.</summary>
    public AIFunction[] CreateFunctions(HostToolHandlers handlers) =>
        [.. Tools.Select(tool => (AIFunction)new McpFunction(this, tool, handlers))];

    private sealed class McpFunction(McpBridge bridge, McpTool tool, HostToolHandlers handlers) : AIFunction
    {
        private readonly JsonElement _schema = JsonDocument.Parse(tool.InputSchema.ToJsonString()).RootElement.Clone();

        public override string Name => tool.ModelName;

        public override string Description => tool.Description;

        public override JsonElement JsonSchema => _schema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var values = new JsonObject();
            foreach (var (name, value) in arguments)
            {
                values[name] = value switch
                {
                    null => null,
                    JsonElement element => JsonNode.Parse(element.GetRawText()),
                    JsonNode node => node.DeepClone(),
                    _ => JsonSerializer.SerializeToNode(value)
                };
            }
            var result = await handlers.InvokeMcpAsync(tool.ModelName, values.ToJsonString(),
                token => bridge.CallAsync(tool, values, token), cancellationToken);
            return JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
        }
    }

    private static HostToolResult Reject(string reason) => new("rejected", "", null, reason);

    private static bool TryString(JsonNode? node, out string? value)
    {
        value = node is JsonValue item && item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;
        return value is not null;
    }

    // Names come from the server, so only bounded, printable identifiers are repeated in refusals.
    private static string Safe(string name) => NameText().IsMatch(name) ? name : "(unprintable)";

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z")]
    private static partial Regex PropertyName();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex NameText();
}
