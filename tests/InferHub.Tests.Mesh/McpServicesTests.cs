using System.Net;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace InferHub.Tests;

/// <summary>
/// Phase 165: a service tool through <c>/mcp</c> answers what the route it runs on answers (165 D1), on a real Kestrel hub with a
/// real node and on a real solo node, both driving the same worker binary as a child process. The comparison is with the HTTP
/// route on the same host, so it holds whatever the worker's output is.
/// </summary>
public class McpServicesTests
{
    [Fact]
    public async Task SpeechThroughMcpIsTheRoutesAudioOnBothHosts()
    {
        await using var mesh = await AudioMesh.StartAsync();
        var (solo, cleanup) = await AudioFixture.SoloAsync();

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var route = await client.PostAsync("/v1/audio/speech", JsonContent.Create(new
                {
                    model = AudioFixture.SpeakModel,
                    input = "InferHub can talk now.",
                    response_format = "wav"
                }));
                Assert.Equal(HttpStatusCode.OK, route.StatusCode);

                var result = await CallAsync(client, "speak", new JsonObject
                {
                    ["model"] = AudioFixture.SpeakModel,
                    ["input"] = "InferHub can talk now.",
                    ["response_format"] = "wav"
                });
                var audio = Block(result, "audio");
                Assert.Equal(route.Content.Headers.ContentType!.MediaType, (string?)audio["mimeType"]);
                Assert.Equal(await route.Content.ReadAsByteArrayAsync(), Convert.FromBase64String((string)audio["data"]!));
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task TranscriptionThroughMcpIsTheRoutesTextOnBothHosts()
    {
        await using var mesh = await AudioMesh.StartAsync();
        var (solo, cleanup) = await AudioFixture.SoloAsync();
        var recording = "not really audio"u8.ToArray();

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var form = new MultipartFormDataContent
                {
                    { new StringContent(AudioFixture.TranscribeModel), "model" },
                    { new ByteArrayContent(recording), "file", "meeting.m4a" }
                };
                var route = await client.PostAsync("/v1/audio/transcriptions", form);
                Assert.Equal(HttpStatusCode.OK, route.StatusCode);
                var expected = (string)JsonNode.Parse(await route.Content.ReadAsStringAsync())!["text"]!;

                var result = await CallAsync(client, "transcribe", new JsonObject
                {
                    ["model"] = AudioFixture.TranscribeModel,
                    ["audio"] = Convert.ToBase64String(recording),
                    ["filename"] = "meeting.m4a"
                });
                Assert.Null(result["isError"]);
                Assert.Equal(expected, (string?)result["structuredContent"]!["text"]);
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task AnImageThroughMcpIsTheRoutesPictureOnBothHosts()
    {
        await using var mesh = await ImageMesh.StartAsync();
        var (solo, cleanup) = await ImageFixture.SoloAsync(null, []);

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var route = await client.PostAsync("/v1/images/generations", JsonContent.Create(new
                {
                    model = ImageFixture.Model,
                    prompt = "a lighthouse",
                    size = ImageFixture.Size,
                    seed = 7,
                    response_format = "b64_json"
                }));
                Assert.Equal(HttpStatusCode.OK, route.StatusCode);
                var expected = (string)JsonNode.Parse(await route.Content.ReadAsStringAsync())!["data"]![0]!["b64_json"]!;

                var result = await CallAsync(client, "generate_image", new JsonObject
                {
                    ["model"] = ImageFixture.Model,
                    ["prompt"] = "a lighthouse",
                    ["size"] = ImageFixture.Size,
                    ["seed"] = 7
                });
                var image = Block(result, "image");
                Assert.Equal(expected, (string?)image["data"]);
                Assert.Equal(1, (int)result["structuredContent"]!["images"]!);
                Assert.DoesNotContain(expected, result["structuredContent"]!.ToJsonString());
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task ARoutesRefusalIsTheToolsErrorOnBothHosts()
    {
        await using var mesh = await AudioMesh.StartAsync();
        var (solo, cleanup) = await AudioFixture.SoloAsync();

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var result = await CallAsync(client, "speak", new JsonObject { ["model"] = "no-such-voice", ["input"] = "hello" });
                Assert.True((bool)result["isError"]!);
                Assert.Matches("^(404|503): ", (string)result["content"]![0]!["text"]!);
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task ASoloNodeServesMcpWithItsOwnModelsAndRefusesAForeignOrigin()
    {
        var (solo, cleanup) = await AudioFixture.SoloAsync();

        try
        {
            var initialize = await RpcAsync(solo.Client, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
            Assert.Equal(HttpStatusCode.OK, initialize.StatusCode);
            Assert.True(initialize.Headers.Contains("Mcp-Session-Id"));
            var info = JsonNode.Parse(await initialize.Content.ReadAsStringAsync())!["result"]!;
            Assert.Equal("2025-06-18", (string?)info["protocolVersion"]);
            Assert.Equal("inferhub-node", (string?)info["serverInfo"]!["name"]);

            var tools = JsonNode.Parse(await (await RpcAsync(solo.Client, "tools/list", null)).Content.ReadAsStringAsync())!
                ["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToArray();
            Assert.Equal(
                ["list_models", "chat", "embed", "generate_image", "speak", "transcribe", "create_video", "get_video",
                 "list_collections", "search_collection", "rerank", "run_tool"],
                tools);

            var models = await CallAsync(solo.Client, "list_models", new JsonObject());
            Assert.Null(models["isError"]);

            // A corpus that is not configured says so through the route's own 501, as a tool error.
            var collections = await CallAsync(solo.Client, "list_collections", new JsonObject());
            Assert.True((bool)collections["isError"]!);
            Assert.StartsWith("501: ", (string)collections["content"]![0]!["text"]!);

            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await solo.Client.SendAsync(request)).StatusCode);
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task APictureThatAsksForProgressReportsTheWorkersStepsAndIsTheRoutesPictureOnBothHosts()
    {
        await using var mesh = await ImageMesh.StartAsync(workerArguments: ["--image-step-ms", "60"]);
        var (solo, cleanup) = await ImageFixture.SoloAsync(null, ["--image-step-ms", "60"]);

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var route = await client.PostAsync("/v1/images/generations", JsonContent.Create(new
                {
                    model = ImageFixture.Model,
                    prompt = "a lighthouse",
                    size = ImageFixture.Size,
                    seed = 7,
                    response_format = "b64_json"
                }));
                Assert.Equal(HttpStatusCode.OK, route.StatusCode);
                var expected = (string)JsonNode.Parse(await route.Content.ReadAsStringAsync())!["data"]![0]!["b64_json"]!;

                using var response = await StreamAsync(client, 1, "generate_image", ImageArguments(), "p1");
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
                var events = await EventsAsync(response).ToListAsync();

                var progress = events.Where(e => (string?)e["method"] == "notifications/progress").Select(e => e["params"]!).ToArray();
                Assert.All(progress, p => Assert.Equal("p1", (string?)p["progressToken"]));
                var values = progress.Select(p => (double)p["progress"]!).ToArray();
                Assert.Equal(values.Distinct().Order().ToArray(), values); // only ever grows
                var steps = progress.Where(p => p["total"] is not null).ToArray();
                Assert.NotEmpty(steps);
                Assert.All(steps, p => Assert.True((double)p["progress"]! <= (double)p["total"]!));

                // The result is the stream's last event, and it is the picture the route draws.
                var result = events[^1]["result"] as JsonObject ?? throw new Xunit.Sdk.XunitException(events[^1].ToJsonString());
                Assert.Equal(expected, (string?)Block(result, "image")["data"]);
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    /// <summary>
    /// A job hands its pictures over once (phase 56): reading one drops the rest. So a call that
    /// asks for progress and for two pictures must get both, as the call without a token does.
    /// </summary>
    [Fact]
    public async Task TwoPicturesThatAskForProgressBothArriveOnBothHosts()
    {
        await using var mesh = await ImageMesh.StartAsync(workerArguments: ["--image-step-ms", "20"]);
        var (solo, cleanup) = await ImageFixture.SoloAsync(null, ["--image-step-ms", "20"]);

        try
        {
            foreach (var client in new[] { mesh.Client, solo.Client })
            {
                var route = await client.PostAsync("/v1/images/generations", JsonContent.Create(new
                {
                    model = ImageFixture.Model,
                    prompt = "a lighthouse",
                    size = ImageFixture.Size,
                    seed = 7,
                    n = 2,
                    response_format = "b64_json"
                }));
                Assert.Equal(HttpStatusCode.OK, route.StatusCode);
                var expected = JsonNode.Parse(await route.Content.ReadAsStringAsync())!["data"]!.AsArray()
                    .Select(d => (string)d!["b64_json"]!).ToArray();
                Assert.Equal(2, expected.Length);

                var arguments = ImageArguments();
                arguments["n"] = 2;
                using var response = await StreamAsync(client, 3, "generate_image", arguments, "p3");
                var events = await EventsAsync(response).ToListAsync();

                var result = events[^1]["result"] as JsonObject ?? throw new Xunit.Sdk.XunitException(events[^1].ToJsonString());
                Assert.NotEqual(true, (bool?)result["isError"]);
                var pictures = result["content"]!.AsArray().Where(b => (string?)b!["type"] == "image").Select(b => (string?)b!["data"]).ToArray();
                Assert.Equal(expected, pictures);
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    [Fact]
    public async Task ACancelEndsTheCallAndStopsThePictureOnBothHosts()
    {
        await using var mesh = await ImageMesh.StartAsync(workerArguments: ["--image-step-ms", "300"]);
        var (solo, cleanup) = await ImageFixture.SoloAsync(null, ["--image-step-ms", "300"]);

        try
        {
            var hosts = new (HttpClient Client, InferHub.Shared.Images.ImageJobStore Store)[]
            {
                (mesh.Client, mesh.Jobs.Store),
                (solo.Client, solo.Services.GetRequiredService<InferHub.Node.LocalApi.LocalImageJobRunner>().Store)
            };

            foreach (var (client, store) in hosts)
            {
                var jobs = new System.Collections.Concurrent.ConcurrentDictionary<Guid, bool>();
                store.Changed += record => jobs[record.Id] = true;

                using var response = await StreamAsync(client, 41, "generate_image", ImageArguments(), "p2");
                var events = new List<JsonNode>();
                await foreach (var message in EventsAsync(response))
                {
                    events.Add(message);

                    // The first step the worker reports: the card is busy with this picture now.
                    if (events.Count(e => e["params"]?["total"] is not null) == 1 && message["params"]?["total"] is not null)
                    {
                        var cancel = await client.PostAsync("/mcp", new StringContent(
                            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":41,"reason":"the person stopped"}}""",
                            Encoding.UTF8, "application/json"));
                        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
                    }
                }

                Assert.Equal(-32800, (int)events[^1]["error"]!["code"]!);
                Assert.Equal(41, (int)events[^1]["id"]!);

                // The job under the call was asked to stop (47 D3), not left rendering for nobody.
                var job = store.Peek(Assert.Single(jobs.Keys))!;
                for (var i = 0; i < 100 && !job.IsTerminal; i++)
                {
                    await Task.Delay(100);
                }

                Assert.Equal("cancelled", job.State);
            }
        }
        finally
        {
            await solo.DisposeAsync();
            cleanup.Dispose();
        }
    }

    private static JsonObject ImageArguments() => new()
    {
        ["model"] = ImageFixture.Model,
        ["prompt"] = "a lighthouse",
        ["size"] = ImageFixture.Size,
        ["seed"] = 7
    };

    /// <summary>A <c>tools/call</c> that asks for progress, with the response left unread so its events can be followed.</summary>
    private static async Task<HttpResponseMessage> StreamAsync(HttpClient client, int id, string tool, JsonObject arguments, string token)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments, ["_meta"] = new JsonObject { ["progressToken"] = token } }
        };
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private static async IAsyncEnumerable<JsonNode> EventsAsync(HttpResponseMessage response)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                yield return JsonNode.Parse(line[5..])!;
            }
        }
    }

    private static async Task<HttpResponseMessage> RpcAsync(HttpClient client, string method, JsonObject? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return await client.SendAsync(request);
    }

    private static async Task<JsonObject> CallAsync(HttpClient client, string tool, JsonObject arguments)
    {
        var response = await RpcAsync(client, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK && body.Length > 0, $"{(int)response.StatusCode} {response.Content.Headers.ContentType} [{body}] {response.Headers}");
        return JsonNode.Parse(body)!["result"] as JsonObject ?? throw new Xunit.Sdk.XunitException(body);
    }

    private static JsonObject Block(JsonObject result, string type)
        => result["content"]!.AsArray().OfType<JsonObject>().SingleOrDefault(b => (string?)b["type"] == type)
           ?? throw new Xunit.Sdk.XunitException(result.ToJsonString());
}
