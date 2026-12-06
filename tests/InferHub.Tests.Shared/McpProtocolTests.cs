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

    private static Task<JsonNode?> Handle(IMcpHost host, string json) => McpProtocol.HandleAsync(JsonNode.Parse(json), host, CancellationToken.None);

    private sealed class FakeHost : IMcpHost
    {
        public string? Session { get; private set; }

        public McpServerInfo Info { get; } = new("test", "Test", "1.0.0", "");

        public JsonArray ListTools() => [];

        public Task<JsonObject?> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken) => Task.FromResult<JsonObject?>(null);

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
