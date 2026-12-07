using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using InferHub.Shared.Mcp;

namespace InferHub.Tests;

/// <summary>
/// Phase 165: the MCP core both hosts share (165 D2), the bodies the service tools build (165 D1, D4) and the stdio bridge
/// (165 D5). Pure: no socket, no host. The hosts' own wire is in <c>McpServicesTests</c> and <c>UsersAndMcpTests</c>.
/// </summary>
public class McpProtocolTests
{
    [Fact]
    public async Task TheEnvelopeAnswersRequestsAndStaysQuietForNotifications()
    {
        var host = new FakeHost();

        var initialize = await Handle(host, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal("2025-03-26", (string?)initialize!["result"]!["protocolVersion"]);
        Assert.Equal("2025-03-26", host.Session);

        var unknownVersion = await Handle(host, """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");
        Assert.Equal(McpProtocol.ProtocolVersions[0], (string?)unknownVersion!["result"]!["protocolVersion"]);

        Assert.Null(await Handle(host, """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Equal(-32601, (int)(await Handle(host, """{"jsonrpc":"2.0","id":3,"method":"resources/list"}"""))!["error"]!["code"]!);
        Assert.Equal(-32602, (int)(await Handle(host, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"nope"}}"""))!["error"]!["code"]!);
        Assert.Equal(-32600, (int)(await Handle(host, """{"id":5,"method":"ping"}"""))!["error"]!["code"]!);

        var batch = await Handle(host, """[{"jsonrpc":"2.0","id":6,"method":"ping"},{"jsonrpc":"2.0","method":"notifications/initialized"}]""");
        Assert.Single(batch!.AsArray());
    }

    [Fact]
    public async Task TranscribeSendsAFormTheRouteCanReadAndRendersItsText()
    {
        McpSubRequest? seen = null;
        var tool = McpServiceTools.Services.Single(t => t.Name == "transcribe");

        var result = await tool.InvokeAsync(
            new JsonObject { ["model"] = "whisper", ["audio"] = Convert.ToBase64String("RIFF....WAVE"u8.ToArray()), ["filename"] = "../x/meeting.wav", ["language"] = "bg" },
            (request, _) =>
            {
                seen = request;
                return Task.FromResult(new McpSubResponse(200, "application/json", """{"text":"Здравей"}"""u8.ToArray()));
            },
            new McpToolSettings(),
            CancellationToken.None);

        Assert.Equal("Здравей", (string?)result["content"]![0]!["text"]);
        Assert.Equal("/v1/audio/transcriptions", seen!.Pattern);
        Assert.StartsWith("multipart/form-data; boundary=", seen.ContentType);
        var form = Encoding.UTF8.GetString(seen.Body!);
        Assert.Contains("name=\"language\"\r\n\r\nbg\r\n", form);
        Assert.Contains("filename=\"meeting.wav\"", form); // the caller's path is not passed on
        Assert.Contains("RIFF....WAVE", form);
    }

    [Fact]
    public async Task AFinishedVideoLargerThanTheInlineLimitIsAnsweredWithItsRoute()
    {
        var tool = McpServiceTools.Services.Single(t => t.Name == "get_video");
        Task<McpSubResponse> Send(McpSubRequest request, CancellationToken _) => Task.FromResult(request.Pattern.EndsWith("/content")
            ? new McpSubResponse(200, "video/mp4", new byte[64])
            : new McpSubResponse(200, "application/json", """{"id":"video_1","status":"completed","progress":100}"""u8.ToArray()));

        var small = await tool.InvokeAsync(new JsonObject { ["id"] = "video_1" }, Send, new McpToolSettings(1024), CancellationToken.None);
        Assert.Equal("resource", (string?)small["content"]![1]!["type"]);
        Assert.Equal("video/mp4", (string?)small["content"]![1]!["resource"]!["mimeType"]);

        var large = await tool.InvokeAsync(new JsonObject { ["id"] = "video_1" }, Send, new McpToolSettings(16), CancellationToken.None);
        Assert.Single(large["content"]!.AsArray());
        Assert.Contains("GET /v1/videos/video_1/content", (string)large["content"]![0]!["text"]!);
    }

    [Fact]
    public async Task ARouteThatAnswersSomethingOtherThanJsonIsAToolError()
    {
        var tool = McpServiceTools.Services.Single(t => t.Name == "search_collection");
        var result = await tool.InvokeAsync(
            new JsonObject { ["collection"] = "c", ["query"] = "q" },
            (_, _) => Task.FromResult(new McpSubResponse(200, "text/html", "<html>"u8.ToArray())),
            new McpToolSettings(),
            CancellationToken.None);

        Assert.True((bool)result["isError"]!);
    }

    [Fact]
    public async Task TheBridgeCarriesTheSessionAndInitializesAgainWhenTheServerForgetsIt()
    {
        var server = new FakeServer();
        var output = new StringWriter();
        var bridge = new McpStdioBridge(new HttpClient(server), new Uri("http://hub.test/mcp"), "secret", output, TextWriter.Null);

        var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""));
        await bridge.RunAsync(input, CancellationToken.None);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToArray();
        Assert.Equal(2, lines.Length); // a notification gets no line
        Assert.Contains(lines, l => (int)l["id"]! == 2 && l["result"]!["tools"] is JsonArray);

        // The second tools/list met a 404 (the server forgot the session), the bridge re-initialized, then asked again.
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "initialize", "notifications/initialized", "tools/list"], server.Methods);
        Assert.All(server.Authorizations, a => Assert.Equal("Bearer secret", a));
        Assert.Equal("2025-06-18", server.LastProtocolHeader);
        Assert.True(server.Deleted);
    }

    [Fact]
    public async Task ARequestTheServerCannotBeReachedForIsAnsweredWithItsId()
    {
        var output = new StringWriter();
        var bridge = new McpStdioBridge(new HttpClient(new Unreachable()), new Uri("http://127.0.0.1:9/mcp"), null, output, TextWriter.Null);

        await bridge.RunAsync(new StringReader("""{"jsonrpc":"2.0","id":"a","method":"ping"}"""), CancellationToken.None);

        var line = JsonNode.Parse(output.ToString())!;
        Assert.Equal("a", (string?)line["id"]);
        Assert.Equal(-32000, (int)line["error"]!["code"]!);
    }

    [Fact]
    public async Task ACallThatAsksForProgressIsToldAndOneThatDoesNotIsNot()
    {
        var sent = new List<JsonObject>();
        var host = new FakeHost
        {
            Tool = async (_, progress, _) =>
            {
                if (progress is not null)
                {
                    await progress(1, 3, "step 1 of 3");
                    await progress(1, 3, "again"); // does not grow: not sent
                    await progress(3, 3, "step 3 of 3");
                }

                return McpJson.Ok(progress is null ? "quiet" : "told", null);
            }
        };
        var exchange = new McpExchange("me", new McpCalls(), node => { sent.Add(node); return Task.CompletedTask; });

        var asked = JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"t","_meta":{"progressToken":"tok"}}}""");
        Assert.NotNull(McpProtocol.ProgressTokenOf(asked));
        var answer = await McpProtocol.HandleAsync(asked, host, CancellationToken.None, exchange);
        Assert.Equal("told", (string?)answer!["result"]!["content"]![0]!["text"]);
        Assert.Equal([1d, 3d], sent.Select(n => (double)n["params"]!["progress"]!).ToArray());
        Assert.All(sent, n => Assert.Equal("tok", (string?)n["params"]!["progressToken"]));
        Assert.Equal("notifications/progress", (string?)sent[0]["method"]);

        // No token, or a transport that cannot carry a notification: the tool is not asked to report.
        sent.Clear();
        var plain = JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"t"}}""");
        Assert.Null(McpProtocol.ProgressTokenOf(plain));
        Assert.Equal("quiet", (string?)(await McpProtocol.HandleAsync(plain, host, CancellationToken.None, exchange))!["result"]!["content"]![0]!["text"]);
        Assert.Equal("quiet", (string?)(await McpProtocol.HandleAsync(asked, host, CancellationToken.None))!["result"]!["content"]![0]!["text"]);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task AToolThatMeasuresNothingGetsAHeartbeatOfElapsedSeconds()
    {
        var sent = new List<JsonObject>();
        var host = new FakeHost
        {
            Tool = async (_, _, ct) =>
            {
                await Task.Delay(400, ct);
                return McpJson.Ok("done", null);
            }
        };
        var exchange = new McpExchange("me", null, node => { lock (sent) { sent.Add(node); } return Task.CompletedTask; }, TimeSpan.FromMilliseconds(50));

        await McpProtocol.HandleAsync(
            JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"t","_meta":{"progressToken":9}}}"""),
            host, CancellationToken.None, exchange);

        // Whole seconds, so several beats inside one second are one notification: the value must grow to be sent.
        var beat = Assert.Single(sent);
        Assert.Equal(9, (int)beat["params"]!["progressToken"]!);
        Assert.Null(beat["params"]!["total"]);
    }

    [Fact]
    public async Task ACancelStopsTheCallItNamesAndOnlyForTheCallerWhoMadeIt()
    {
        var calls = new McpCalls();
        var started = new TaskCompletionSource();
        var host = new FakeHost
        {
            Tool = async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            }
        };

        var running = McpProtocol.HandleAsync(
            JsonNode.Parse("""{"jsonrpc":"2.0","id":"c1","method":"tools/call","params":{"name":"t"}}"""),
            host, CancellationToken.None, new McpExchange("alice", calls));
        await started.Task;
        Assert.Equal(1, calls.Count);

        var cancel = JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"c1"}}""");
        Assert.Null(await McpProtocol.HandleAsync(cancel, host, CancellationToken.None, new McpExchange("bob", calls)));
        Assert.False(running.IsCompleted); // an id is not a credential

        Assert.Null(await McpProtocol.HandleAsync(cancel, host, CancellationToken.None, new McpExchange("alice", calls)));
        var answer = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(McpProtocol.RequestCancelled, (int)answer!["error"]!["code"]!);
        Assert.Equal("c1", (string?)answer["id"]);
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task APictureAskedWithProgressFollowsItsJobAndDeletesItWhenTheCallerLeaves()
    {
        var tool = McpServiceTools.Services.Single(t => t.Name == "generate_image");
        var seen = new List<string>();
        var reads = 0;
        Task<McpSubResponse> Send(McpSubRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            seen.Add($"{request.Method} {request.Pattern}");
            string Job(string state, int? step) => $$"""{"id":"j1","state":"{{state}}"{{(step is null ? "" : $",\"step\":{step},\"totalSteps\":4")}}{{(state == "succeeded" ? ",\"images\":[{\"index\":0}]" : "")}}}""";
            return Task.FromResult(request switch
            {
                { Method: "POST" } => new McpSubResponse(202, "application/json", Encoding.UTF8.GetBytes(Job("queued", null))),
                { Method: "GET", Pattern: "/api/images/jobs/{id}" } => new McpSubResponse(200, "application/json",
                    Encoding.UTF8.GetBytes(++reads switch { 1 => Job("running", 2), 2 => Job("running", 4), _ => Job("succeeded", 4) })),
                { Method: "GET", Pattern: "/api/images/jobs/{id}/content" } => new McpSubResponse(200, "application/json",
                    """{"data":[{"index":0,"media_type":"image/png","b64_json":"iVBORw=="}]}"""u8.ToArray()),
                _ => new McpSubResponse(202, "application/json", "{}"u8.ToArray())
            });
        }

        var progress = new List<(double Value, double? Total, string? Message)>();
        var settings = new McpToolSettings(Progress: (v, t, m) => { progress.Add((v, t, m)); return Task.CompletedTask; }) { PollInterval = TimeSpan.FromMilliseconds(1) };
        var arguments = new JsonObject { ["model"] = "sdxl", ["prompt"] = "a lighthouse" };

        var result = await tool.InvokeAsync(arguments, Send, settings, CancellationToken.None);
        Assert.Equal("image/png", (string?)result["content"]![1]!["mimeType"]);
        Assert.Equal(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]), (string?)result["content"]![1]!["data"]);
        Assert.Equal([(0d, null, "queued"), (2d, 4d, "step 2 of 4"), (4d, 4d, "step 4 of 4")], progress);
        Assert.Equal("POST /api/images/jobs", seen[0]);
        Assert.Equal("GET /api/images/jobs/{id}/content", seen[^1]); // every picture in one read: a job hands them over once
        Assert.DoesNotContain(seen, s => s.StartsWith("DELETE"));

        // Without the callback it is the one request to the synchronous route, as before.
        seen.Clear();
        await tool.InvokeAsync(arguments, Send, new McpToolSettings(), CancellationToken.None);
        Assert.Equal(["POST /v1/images/generations"], seen);

        // The caller leaves while the job renders: the job is deleted, on a token that is not the caller's.
        seen.Clear();
        reads = -1000;
        using var leaving = new CancellationTokenSource();
        var slow = settings with { Progress = (v, _, _) => { if (v > 0) { leaving.Cancel(); } return Task.CompletedTask; } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(arguments, Send, slow, leaving.Token));
        Assert.Equal("DELETE /api/images/jobs/{id}", seen[^1]);
    }

    [Fact]
    public async Task TheBridgeWritesAStreamedEventWhenItArrivesAndACancelEndsTheRequestItNames()
    {
        var server = new StreamingServer();
        var output = new SignallingWriter();
        var bridge = new McpStdioBridge(new HttpClient(server), new Uri("http://hub.test/mcp"), null, output, TextWriter.Null);
        var input = new System.IO.Pipelines.Pipe();
        var writer = new StreamWriter(input.Writer.AsStream()) { AutoFlush = true };
        var run = bridge.RunAsync(new StreamReader(input.Reader.AsStream()), CancellationToken.None);

        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"t","_meta":{"progressToken":"p"}}}""");

        // The progress line is out while the server still holds the stream open: nothing waited for the end.
        var first = JsonNode.Parse(await output.NextAsync())!;
        Assert.Equal("notifications/progress", (string?)first["method"]);
        Assert.False(server.Aborted.Task.IsCompleted);

        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":5}}""");
        await server.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        writer.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, output.Lines); // the cancelled call gets no answer from the bridge
        Assert.Contains("notifications/cancelled", server.Methods);
    }

    /// <summary>Answers a tools/call with one SSE event and then holds the stream open until the request is aborted.</summary>
    private sealed class StreamingServer : HttpMessageHandler
    {
        public TaskCompletionSource Aborted { get; } = new();
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var method = (string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["method"]!;
            lock (Methods)
            {
                Methods.Add(method);
            }

            if (method != "tools/call")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var pipe = new System.IO.Pipelines.Pipe();
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(
                "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"progressToken\":\"p\",\"progress\":1}}\n\n"), cancellationToken);
            // With ResponseHeadersRead the request's token is done once the headers are back; what an abort looks like from
            // here on is the response's stream being closed under the read.
            var content = new StreamContent(new ClosingStream(pipe.Reader.AsStream(), () => Aborted.TrySetResult()));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class ClosingStream(Stream inner, Action closed) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            closed();
            inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SignallingWriter : StringWriter
    {
        private readonly System.Threading.Channels.Channel<string> lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        private int count;

        public int Lines => count;

        public override Task WriteLineAsync(string? value)
        {
            Interlocked.Increment(ref count);
            lines.Writer.TryWrite(value ?? "");
            return Task.CompletedTask;
        }

        public async Task<string> NextAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await lines.Reader.ReadAsync(limit.Token);
        }
    }

    private static Task<JsonNode?> Handle(IMcpHost host, string json) => McpProtocol.HandleAsync(JsonNode.Parse(json), host, CancellationToken.None);

    private sealed class FakeHost : IMcpHost
    {
        public string? Session { get; private set; }

        public McpServerInfo Info { get; } = new("test", "Test", "1.0.0", "");

        public JsonArray ListTools() => [];

        public Func<JsonObject, McpProgress?, CancellationToken, Task<JsonObject?>>? Tool { get; set; }

        public Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, McpProgress? progress, CancellationToken cancellationToken)
            => Tool is null ? Task.FromResult<JsonObject?>(null) : Tool(arguments, progress, cancellationToken);

        public string StartSession(string protocolVersion) => Session = protocolVersion;
    }

    /// <summary>A /mcp that issues a session, forgets it once, and answers every request.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private int sessions;
        private bool forgot;

        public List<string> Methods { get; } = [];
        public List<string> Authorizations { get; } = [];
        public string? LastProtocolHeader { get; private set; }
        public bool Deleted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            if (request.Method == HttpMethod.Delete)
            {
                Deleted = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var method = (string)message["method"]!;
            Methods.Add(method);
            LastProtocolHeader = request.Headers.TryGetValues("MCP-Protocol-Version", out var v) ? v.Single() : LastProtocolHeader;

            if (method == "initialize")
            {
                var response = Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = new JsonObject { ["protocolVersion"] = "2025-06-18" } });
                response.Headers.Add("Mcp-Session-Id", "s" + ++sessions);
                return response;
            }

            if (message["id"] is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (!forgot && method == "tools/list")
            {
                forgot = true;
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"session not found"}}""") };
            }

            return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = new JsonObject { ["tools"] = new JsonArray() } });
        }

        private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("connection refused");
    }
}
