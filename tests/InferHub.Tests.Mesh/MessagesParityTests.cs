using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 168: <c>POST /v1/messages</c> on the hub and on a solo node, over real Kestrel, compared on what a
/// client receives. <see cref="SoloParityTests"/>' argument for a third dialect: each host is self-consistent,
/// so only the comparison finds a divergent <c>stop_reason</c>.
/// </summary>
public class MessagesParityTests
{
    private const string Answer = """
    {"model":"llama3","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hello there."},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}
    """;

    private const string Request = """{"model":"llama3","max_tokens":64,"system":"Be terse.","messages":[{"role":"user","content":"Hi!"}]}""";

    private static readonly string[] Stream =
    [
        """{"model":"llama3","message":{"role":"assistant","content":"He"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":"llo"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
    ];

    [Fact]
    public async Task AMessageIsTheSameOnBothAndIsAnthropicsShape()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/messages", Request);

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal(Normalise(hub.Body), Normalise(node.Body));

        var message = JsonDocument.Parse(hub.Body).RootElement;
        Assert.StartsWith("msg_", message.GetProperty("id").GetString());
        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.Equal("Hello there.", message.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("end_turn", message.GetProperty("stop_reason").GetString());
        Assert.Equal(11, message.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(4, message.GetProperty("usage").GetProperty("output_tokens").GetInt32());
    }

    [Fact]
    public async Task WhatReachesTheBackendIsAnOllamaChatOnBoth()
    {
        // Rule 6: the dialect is a translation at the edge. Neither a node nor a backend learns it exists.
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1/messages", Request);

        foreach (var job in new[] { pair.Hub.LastJobJson, pair.Node.Backend.LastRequestJson })
        {
            var root = JsonDocument.Parse(job!).RootElement;

            Assert.Equal("llama3", root.GetProperty("model").GetString());
            Assert.Equal(64, root.GetProperty("options").GetProperty("num_predict").GetInt32());
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("Hi!", root.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.False(root.TryGetProperty("max_tokens", out _));
        }
    }

    [Fact]
    public async Task TheBetaQueryClaudeCodeAddsChangesNothing()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/messages?beta=true", Request);

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal(Normalise(hub.Body), Normalise(node.Body));
    }

    [Fact]
    public async Task AStreamIsTheSameNamedEventsOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, Stream);

        var (hub, node) = await pair.PostAsync(
            "/v1/messages", """{"model":"llama3","max_tokens":64,"stream":true,"messages":[{"role":"user","content":"Hi!"}]}""");

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal("text/event-stream", hub.ContentType);
        Assert.Equal(hub.ContentType, node.ContentType);
        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        Assert.Equal(
            ["message_start", "content_block_start", "content_block_delta", "content_block_delta", "content_block_stop", "message_delta", "message_stop"],
            Events(hub.Body).Select(e => e.Name));
        Assert.DoesNotContain("[DONE]", hub.Body);
        Assert.Equal("Hello", string.Concat(Events(hub.Body)
            .Where(e => e.Name == "content_block_delta")
            .Select(e => e.Data.GetProperty("delta").GetProperty("text").GetString())));
    }

    [Fact]
    public async Task AStreamedToolCallEndsInToolUseOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer,
        [
            """{"model":"llama3","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"name":"get_weather","arguments":{"city":"Sofia"}}}]},"done":false}""",
            """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
        ]);

        var (hub, node) = await pair.PostAsync("/v1/messages", """
            {"model":"llama3","max_tokens":64,"stream":true,"tools":[{"name":"get_weather","input_schema":{"type":"object","properties":{"city":{"type":"string"}}}}],
             "messages":[{"role":"user","content":"Weather in Sofia?"}]}
            """);

        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        var events = Events(node.Body);
        Assert.Equal("tool_use", events.Single(e => e.Name == "content_block_start").Data.GetProperty("content_block").GetProperty("type").GetString());
        Assert.Equal("tool_use", events.Single(e => e.Name == "message_delta").Data.GetProperty("delta").GetProperty("stop_reason").GetString());
    }

    [Fact]
    public async Task ARequestTheApiWouldRefuseIsA400InItsEnvelopeOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/messages", """{"model":"llama3","messages":[{"role":"user","content":"Hi!"}]}""");

        Assert.Equal(HttpStatusCode.BadRequest, hub.Status);
        Assert.Equal(hub.Status, node.Status);
        Assert.Equal(hub.Body, node.Body);

        var error = JsonDocument.Parse(hub.Body).RootElement;
        Assert.Equal("error", error.GetProperty("type").GetString());
        Assert.Equal("invalid_request_error", error.GetProperty("error").GetProperty("type").GetString());
        Assert.Contains("max_tokens", error.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task ABackendThatFailsIsAnApiErrorOnBothAndNeverAnOpenAiEnvelope()
    {
        await using var pair = await Pair.StartAsync(Answer, failure: "the engine fell over");

        var (hub, node) = await pair.PostAsync("/v1/messages", Request);

        Assert.Equal(HttpStatusCode.BadGateway, hub.Status);
        Assert.Equal(hub.Status, node.Status);

        foreach (var body in new[] { hub.Body, node.Body })
        {
            var error = JsonDocument.Parse(body).RootElement;

            Assert.Equal("error", error.GetProperty("type").GetString());
            Assert.Equal("api_error", error.GetProperty("error").GetProperty("type").GetString());
            Assert.Contains("the engine fell over", error.GetProperty("error").GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task CountingTokensIsRefusedOnBothBecauseNothingHereCanCount()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1/messages/count_tokens", """{"model":"llama3","messages":[{"role":"user","content":"Hi!"}]}""");

        Assert.Equal(HttpStatusCode.NotImplemented, hub.Status);
        Assert.Equal(hub.Status, node.Status);
        Assert.Equal(hub.Body, node.Body);
        Assert.Equal("api_error", JsonDocument.Parse(hub.Body).RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task TheModelListIsAnthropicsForACallerWhoSendsItsVersionAndOpenAisOtherwise()
    {
        await using var pair = await Pair.StartAsync(Answer);

        foreach (var client in new[] { pair.Hub.Client, pair.Node.Client })
        {
            using var asked = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
            asked.Headers.Add("anthropic-version", "2023-06-01");

            var anthropic = JsonDocument.Parse(await (await client.SendAsync(asked)).Content.ReadAsStringAsync()).RootElement;

            Assert.Equal("model", anthropic.GetProperty("data")[0].GetProperty("type").GetString());
            Assert.Equal("llama3", anthropic.GetProperty("data")[0].GetProperty("id").GetString());
            Assert.False(anthropic.GetProperty("has_more").GetBoolean());

            var openAi = JsonDocument.Parse(await client.GetStringAsync("/v1/models")).RootElement;

            Assert.Equal("list", openAi.GetProperty("object").GetString());
            Assert.Equal("model", openAi.GetProperty("data")[0].GetProperty("object").GetString());
        }
    }

    [Fact]
    public async Task TheHubCountsTheRequestsThatArrivedInThisDialect()
    {
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1/messages", Request);
        await pair.PostAsync("/v1/messages", Request);

        Assert.Equal(2, pair.Hub.Services.GetRequiredService<Metrics>().Snapshot(DateTimeOffset.UtcNow).AnthropicRequestsTotal);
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
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("anthropic-version", "2023-06-01");

            using var response = await client.SendAsync(request);

            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(), response.Content.Headers.ContentType?.MediaType);
        }

        public async ValueTask DisposeAsync()
        {
            await Hub.DisposeAsync();
            await Node.DisposeAsync();
        }
    }

    private sealed record Reply(HttpStatusCode Status, string Body, string? ContentType);

    private static List<(string Name, JsonElement Data)> Events(string body)
        => body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => frame.Split('\n'))
            .Select(lines => (lines[0]["event: ".Length..], JsonDocument.Parse(lines[1]["data: ".Length..]).RootElement.Clone()))
            .ToList();

    private static string NormaliseSse(string body)
        => string.Join("\n", Events(body).Select(e => e.Name + " " + Normalise(e.Data.GetRawText())));

    /// <summary>Only the ids differ: a message's, and a tool call's when the backend minted none.</summary>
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
                    if (obj["id"]?.GetValueKind() == JsonValueKind.String && obj["id"]!.GetValue<string>().StartsWith("msg_", StringComparison.Ordinal))
                    {
                        obj.Remove("id");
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
