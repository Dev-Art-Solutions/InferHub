using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 169: <c>POST /v1/responses</c> on the hub and on a solo node, over real Kestrel, compared on what a client
/// receives — <see cref="MessagesParityTests"/>' argument for a fourth dialect surface.
/// </summary>
public class ResponsesParityTests
{
    private const string Answer = """
    {"model":"llama3","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hello there."},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}
    """;

    private const string Request = """{"model":"llama3","instructions":"Be terse.","input":"Hi!","max_output_tokens":64}""";

    private static readonly string[] Stream =
    [
        """{"model":"llama3","message":{"role":"assistant","content":"He"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":"llo"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
    ];

    [Fact]
    public async Task AResponseIsTheSameOnBothAndIsTheApisShape()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/responses", Request);

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal(Normalise(hub.Body), Normalise(node.Body));

        var response = JsonDocument.Parse(hub.Body).RootElement;
        Assert.StartsWith("resp_", response.GetProperty("id").GetString());
        Assert.Equal("response", response.GetProperty("object").GetString());
        Assert.Equal("completed", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("store").GetBoolean());
        Assert.Equal("Hello there.", response.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(11, response.GetProperty("usage").GetProperty("input_tokens").GetInt32());
    }

    [Fact]
    public async Task WhatReachesTheBackendIsAnOllamaChatOnBoth()
    {
        // Rule 6: the dialect is a translation at the edge. Neither a node nor a backend learns it exists.
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1/responses", Request);

        foreach (var job in new[] { pair.Hub.LastJobJson, pair.Node.Backend.LastRequestJson })
        {
            var root = JsonDocument.Parse(job!).RootElement;

            Assert.Equal("llama3", root.GetProperty("model").GetString());
            Assert.Equal(64, root.GetProperty("options").GetProperty("num_predict").GetInt32());
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("Hi!", root.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.False(root.TryGetProperty("input", out _));
            Assert.False(root.TryGetProperty("instructions", out _));
        }
    }

    [Fact]
    public async Task AStreamIsTheSameTypedEventsOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, Stream);

        var (hub, node) = await pair.PostAsync("/v1/responses", """{"model":"llama3","input":"Hi!","stream":true}""");

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal("text/event-stream", hub.ContentType);
        Assert.Equal(hub.ContentType, node.ContentType);
        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        Assert.Equal("response.completed", Events(hub.Body)[^1].Name);
        Assert.DoesNotContain("[DONE]", hub.Body);
        Assert.Equal("Hello", string.Concat(Events(hub.Body)
            .Where(e => e.Name == "response.output_text.delta")
            .Select(e => e.Data.GetProperty("delta").GetString())));
    }

    [Fact]
    public async Task AStreamedCallIsOneFunctionCallItemOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer,
        [
            """{"model":"llama3","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"name":"get_weather","arguments":{"city":"Sofia"}}}]},"done":false}""",
            """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
        ]);

        var (hub, node) = await pair.PostAsync("/v1/responses", """
            {"model":"llama3","stream":true,"input":"Weather in Sofia?",
             "tools":[{"type":"function","name":"get_weather","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}]}
            """);

        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        var output = Events(node.Body)[^1].Data.GetProperty("response").GetProperty("output");
        var call = Assert.Single(output.EnumerateArray());
        Assert.Equal("function_call", call.GetProperty("type").GetString());
        Assert.Equal("call_7", call.GetProperty("call_id").GetString());
        Assert.Equal("""{"city":"Sofia"}""", call.GetProperty("arguments").GetString());
    }

    [Fact]
    public async Task AHostedToolOfferedIsNamedInAHeaderOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/responses", """{"model":"llama3","input":"Hi!","tools":[{"type":"web_search"}]}""");

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal("web_search", hub.Withheld);
        Assert.Equal(hub.Withheld, node.Withheld);
        Assert.False(JsonDocument.Parse(pair.Hub.LastJobJson!).RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task ARefusedRequestIsTheSameOpenAiEnvelopeOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/responses", """{"model":"llama3","input":"Hi!","previous_response_id":"resp_1"}""");

        Assert.Equal(HttpStatusCode.BadRequest, hub.Status);
        Assert.Equal(hub.Status, node.Status);
        Assert.Equal(hub.Body, node.Body);

        var error = JsonDocument.Parse(hub.Body).RootElement.GetProperty("error");
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.Equal("previous_response_id", error.GetProperty("param").GetString());
    }

    [Fact]
    public async Task ABackendThatFailsIsAnApiErrorOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, failure: "the engine fell over");

        var (hub, node) = await pair.PostAsync("/v1/responses", Request);

        Assert.Equal(HttpStatusCode.BadGateway, hub.Status);
        Assert.Equal(hub.Status, node.Status);

        foreach (var body in new[] { hub.Body, node.Body })
        {
            var error = JsonDocument.Parse(body).RootElement.GetProperty("error");

            Assert.Equal("api_error", error.GetProperty("type").GetString());
            Assert.Contains("the engine fell over", error.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task FetchingAResponseByIdIsA404SayingNothingIsKeptOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        foreach (var client in new[] { pair.Hub.Client, pair.Node.Client })
        {
            using var fetched = await client.GetAsync("/v1/responses/resp_abc");
            using var deleted = await client.DeleteAsync("/v1/responses/resp_abc");

            Assert.Equal(HttpStatusCode.NotFound, fetched.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
            Assert.Contains("keeps no responses", await fetched.Content.ReadAsStringAsync());
        }

        var (hub, node) = await pair.PostAsync("/v1/responses/input_tokens", Request);

        Assert.Equal(HttpStatusCode.NotImplemented, hub.Status);
        Assert.Equal(hub.Body, node.Body);
    }

    [Fact]
    public async Task TheHubCountsItAsAnOpenAiRequest()
    {
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1/responses", Request);

        Assert.Equal(1, pair.Hub.Services.GetRequiredService<Metrics>().Snapshot(DateTimeOffset.UtcNow).OpenAiRequestsTotal);
    }

    [Fact]
    public async Task TheComparisonActuallyDetectsADifference()
    {
        // Guard the guard: what the normaliser strips is only the minted ids and the clock.
        Assert.NotEqual(
            Normalise("""{"id":"resp_1","created_at":1,"output":[{"id":"msg_1","content":[{"text":"a"}]}]}"""),
            Normalise("""{"id":"resp_2","created_at":2,"output":[{"id":"msg_2","content":[{"text":"b"}]}]}"""));
        Assert.Equal(
            Normalise("""{"id":"resp_1","created_at":1,"output":[{"id":"msg_1","content":[{"text":"a"}]}]}"""),
            Normalise("""{"id":"resp_2","created_at":2,"output":[{"id":"msg_2","content":[{"text":"a"}]}]}"""));
    }

    private sealed class Pair : IAsyncDisposable
    {
        public HubHost Hub { get; private set; } = null!;

        public SoloHost Node { get; private set; } = null!;

        public static async Task<Pair> StartAsync(string blocking, string[]? chunks = null, string? failure = null)
        {
            var backend = new ScriptedBackend
            {
                BlockingResponse = blocking,
                Failure = failure is null ? null : new InvalidOperationException(failure)
            };

            if (chunks is not null)
            {
                backend.Streaming(chunks);
            }

            return new Pair
            {
                Hub = await HubHost.StartAsync(blocking, chunks, failure),
                Node = await SoloHost.StartAsync(backend)
            };
        }

        public async Task<(Reply Hub, Reply Node)> PostAsync(string path, string body)
            => (await SendAsync(Hub.Client, path, body), await SendAsync(Node.Client, path, body));

        private static async Task<Reply> SendAsync(HttpClient client, string path, string body)
        {
            using var response = await client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));

            return new Reply(
                response.StatusCode,
                await response.Content.ReadAsStringAsync(),
                response.Content.Headers.ContentType?.MediaType,
                response.Headers.TryGetValues("X-InferHub-Tools-Withheld", out var withheld) ? string.Join(",", withheld) : null);
        }

        public async ValueTask DisposeAsync()
        {
            await Hub.DisposeAsync();
            await Node.DisposeAsync();
        }
    }

    private sealed record Reply(HttpStatusCode Status, string Body, string? ContentType, string? Withheld);

    private static List<(string Name, JsonElement Data)> Events(string body)
        => body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => frame.Split('\n'))
            .Select(lines => (lines[0]["event: ".Length..], JsonDocument.Parse(lines[1]["data: ".Length..]).RootElement.Clone()))
            .ToList();

    private static string NormaliseSse(string body)
        => string.Join("\n", Events(body).Select(e => e.Name + " " + Normalise(e.Data.GetRawText())));

    private static readonly string[] MintedPrefixes = ["resp_", "msg_", "rs_", "fc_"];

    /// <summary>Only what each host mints differs: the response's and the items' ids, and the clock.</summary>
    private static string Normalise(string json)
    {
        var node = JsonNode.Parse(json);
        Strip(node);
        return node?.ToJsonString() ?? "null";

        static void Strip(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    obj.Remove("created_at");

                    foreach (var key in new[] { "id", "item_id" })
                    {
                        if (obj[key]?.GetValueKind() == JsonValueKind.String
                            && MintedPrefixes.Any(prefix => obj[key]!.GetValue<string>().StartsWith(prefix, StringComparison.Ordinal)))
                        {
                            obj.Remove(key);
                        }
                    }

                    foreach (var child in obj.ToList())
                    {
                        Strip(child.Value);
                    }

                    break;

                case JsonArray array:
                    foreach (var item in array)
                    {
                        Strip(item);
                    }

                    break;
            }
        }
    }
}
