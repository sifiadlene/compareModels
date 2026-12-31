using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Copilot;
using Xunit;

namespace IsolatedCopilotRun.Tests;

#pragma warning disable MCPSDK001 // The pinned SDK 2 request interception hook is evaluation-only.
public sealed class InferenceGuardTransportTests
{
    [Theory]
    [InlineData("""{"model":"test-model","tools":[{"type":"function","name":"view"}]}""", true)]
    [InlineData("""{"model":"test-model","tools":[{"type":"function","name":"unknown"}]}""", false)]
    [InlineData("""{"model":"test-model","tools":[{"type":"function","function":42}]}""", false)]
    public async Task HttpHook_RefusesWithoutForwardingOrReplaysTheExactRequest(string body, bool allowed)
    {
        using var upstream = new RecordingTransport();
        using var client = new HttpClient(upstream);
        var guard = new InferenceGuard("api.example.test", ["view"], comparison: true, model: "test-model", transport: client);
        guard.AllowInference(true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/responses")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Content.Headers.Add("X-Example", "metadata");
        var hook = typeof(InferenceGuard).GetMethod("SendRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var response = await (Task<HttpResponseMessage>)hook.Invoke(guard, [request, Context(request.RequestUri!)])!;

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(allowed ? 1 : 0, upstream.Calls);
        Assert.Equal(allowed ? body : null, upstream.Body);
        Assert.Equal(allowed ? "metadata" : null, upstream.Metadata);
        Assert.Equal(allowed, Assert.Single(guard.Decisions).Allowed);
    }

    [Fact]
    public void WebSocketHook_RefusesUninspectedTransport()
    {
        var guard = new InferenceGuard("api.example.test", ["view"]);
        var hook = typeof(InferenceGuard).GetMethod("OpenWebSocketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var error = Assert.Throws<TargetInvocationException>(() =>
            hook.Invoke(guard, [Context(new("wss://api.example.test/responses"))]));
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.False(Assert.Single(guard.Decisions).Allowed);
        Assert.Empty(guard.Failures());
    }

    // The pinned SDK constructs this context internally before invoking its protected transport hooks.
    private static CopilotRequestContext Context(Uri url) => (CopilotRequestContext)typeof(CopilotRequestContext)
        .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, IReadOnlyList<string>>)], null)!
        .Invoke(["test-request", url.AbsoluteUri, new Dictionary<string, IReadOnlyList<string>>()]);

    private sealed class RecordingTransport : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Body { get; private set; }
        public string? Metadata { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Metadata = request.Content.Headers.GetValues("X-Example").Single();
            return new(HttpStatusCode.OK);
        }
    }
}
