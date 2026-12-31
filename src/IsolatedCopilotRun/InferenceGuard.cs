using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

#pragma warning disable MCPSDK001 // The pinned SDK 2 request interception types are evaluation-only.
internal sealed record InferenceDecision(
    string Method, string Host, string Path, string? InteractionType, string Tools, bool Allowed, string Reason);

/// <summary>
/// Host-side guard on every model-layer request the runtime issues (issue #70). A request is forwarded only to the
/// pinned Copilot API host over HTTPS on 443, and only when every tool it offers is one of the host-owned function
/// tools. Provider-hosted tools (web search, MCP, any non-function type) can only run when a request offers them, so
/// refusing such requests makes them unavailable regardless of account policy. In a Comparison, a request must also name
/// exactly the approved model, so routed or substituted models are refused before forwarding. Headers and bodies are
/// never recorded.
/// </summary>
internal sealed class InferenceGuard(string apiHost, IReadOnlyCollection<string> toolNames, bool comparison = false,
    string? model = null, HttpClient? transport = null)
    : CopilotRequestHandler(transport ?? (comparison ? ComparisonTransport : null))
{
    private static readonly HttpClient ComparisonTransport = new(new HttpClientHandler { AllowAutoRedirect = false });
    private volatile bool _inferenceEnabled;
    public ConcurrentQueue<InferenceDecision> Decisions { get; } = new();

    internal void AllowInference(bool enabled) => _inferenceEnabled = enabled;

    internal static bool ComparisonRouteAllowed(HttpMethod method, Uri? url, int bodyLength, bool inferenceEnabled) =>
        url is { IsAbsoluteUri: true, Query.Length: 0 }
        && ((method == HttpMethod.Get && url.AbsolutePath == "/meta" && bodyLength == 0)
            || (inferenceEnabled && method == HttpMethod.Post && url.AbsolutePath == "/responses" && bodyLength > 0));

    protected override async Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CopilotRequestContext ctx)
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ctx.CancellationToken);
        var (tools, refusal) = comparison && !ComparisonRouteAllowed(request.Method, request.RequestUri, body.Length, _inferenceEnabled)
            ? ("", "request is outside the verified Comparison routes or the Run has not started")
            : Inspect(request.RequestUri, body, apiHost, toolNames, comparison ? model : null);
        Decisions.Enqueue(new(request.Method.Method, request.RequestUri?.Host ?? "", request.RequestUri?.AbsolutePath ?? "",
            ctx.InteractionType, tools, refusal is null, refusal ?? "allowed"));
        if (refusal is not null)
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent($"Refused by the host inference guard: {refusal}")
            };
        }

        if (request.Content is not null)
        {
            var replay = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers)
            {
                replay.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            request.Content = replay;
        }
        return await base.SendRequestAsync(request, ctx);
    }

    protected override Task<CopilotWebSocketHandler> OpenWebSocketAsync(CopilotRequestContext ctx)
    {
        Uri.TryCreate(ctx.Url, UriKind.Absolute, out var url);
        Decisions.Enqueue(new(WebSocket, url?.Host ?? "", url?.AbsolutePath ?? "", ctx.InteractionType, "", false,
            "websocket transport is not inspected"));
        throw new InvalidOperationException("Refused by the host inference guard: websocket transport is not inspected.");
    }

    private const string WebSocket = "WEBSOCKET";

    /// <summary>
    /// Refused requests that fail an attempt. A refused WebSocket is enforcement, not a failure: the runtime falls back
    /// to HTTPS requests, which are inspected.
    /// </summary>
    public string[] Failures() => Decisions.Where(d => !d.Allowed && d.Method != WebSocket)
        .Select(d => $"{d.Method} {d.Host}{d.Path}: {d.Reason}").Distinct().ToArray();

    internal bool AdmittedInference => Decisions.Any(d => d is { Allowed: true, Method: "POST", Path: "/responses" });

    /// <summary>Returns the offered tool names and a refusal reason, or null when the request may be forwarded.</summary>
    internal static (string Tools, string? Refusal) Inspect(
        Uri? url, byte[] body, string apiHost, IReadOnlyCollection<string> toolNames, string? model = null)
    {
        if (url is not { Scheme: "https", IsDefaultPort: true } || !url.Host.Equals(apiHost, StringComparison.OrdinalIgnoreCase))
        {
            return ("", $"destination '{url?.Host}' is not the pinned Copilot API host");
        }
        if (body.Length == 0)
        {
            return ("", null);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return ("", "request body is not JSON");
        }
        if (root is not JsonObject request)
        {
            return ("", "request body is not a JSON object");
        }
        if (model is not null && (request["model"] is not JsonValue requested || !requested.TryGetValue(out string? id) || id != model))
        {
            return ("", "request does not name exactly the approved model");
        }
        if (request.ContainsKey("web_search_options"))
        {
            return ("", "request enables web_search_options");
        }
        if (request["tools"] is not { } tools)
        {
            return ("", null);
        }
        if (tools is not JsonArray offered)
        {
            return ("", "tools is not an array");
        }

        var names = new List<string>();
        foreach (var tool in offered)
        {
            string? type = (tool as JsonObject)?["type"] is JsonValue t && t.TryGetValue(out string? s) ? s : null;
            if (type != "function")
            {
                return (string.Join(",", names), $"tool type '{type ?? "unreadable"}' is not a host function");
            }
            var name = tool!["name"] ?? (tool["function"] as JsonObject)?["name"];
            string? toolName = name is JsonValue v && v.TryGetValue(out string? n) ? n : null;
            if (toolName is null || !toolNames.Contains(toolName))
            {
                return (string.Join(",", names), $"tool '{toolName ?? "unreadable"}' is not host-owned");
            }
            names.Add(toolName);
        }
        return (string.Join(",", names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)), null);
    }

    /// <summary>Distinct decisions with counts; no headers, bodies, or credentials are recorded.</summary>
    public JsonArray Summarize() => new(Decisions
        .GroupBy(d => d)
        .Select(group => (JsonNode)new JsonObject
        {
            ["method"] = group.Key.Method,
            ["host"] = group.Key.Host,
            ["path"] = group.Key.Path,
            ["interactionType"] = group.Key.InteractionType,
            ["tools"] = group.Key.Tools,
            ["allowed"] = group.Key.Allowed,
            ["reason"] = group.Key.Reason,
            ["count"] = group.Count()
        }).ToArray());
}
