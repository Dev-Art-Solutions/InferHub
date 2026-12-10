using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 170: Google's Gemini API on the hub and on a solo node, over real Kestrel, compared on what a client receives.
/// <see cref="MessagesParityTests"/>' argument for a fourth dialect: each host is self-consistent, so only the comparison
/// finds a divergent <c>finishReason</c>.
/// </summary>
public class GeminiParityTests
{
    private const string Answer = """
    {"model":"llama3","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hello there."},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}
    """;

    private const string Request = """{"systemInstruction":{"parts":[{"text":"Be terse."}]},"contents":[{"role":"user","parts":[{"text":"Hi!"}]}],"generationConfig":{"maxOutputTokens":64}}""";

    private static readonly string[] Stream =
    [
        """{"model":"llama3","message":{"role":"assistant","content":"He"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":"llo"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
    ];

    [Theory]
    [InlineData("/v1beta/models/llama3:generateContent")]
    // D1: google-genai 3.x calls v1.
    [InlineData("/v1/models/llama3:generateContent")]
    public async Task AnAnswerIsTheSameOnBothAndIsGooglesShape(string path)
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync(path, Request);

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal(Normalise(hub.Body), Normalise(node.Body));

        var response = JsonDocument.Parse(hub.Body).RootElement;
        var candidate = response.GetProperty("candidates")[0];
        Assert.Equal("model", candidate.GetProperty("content").GetProperty("role").GetString());
        Assert.Equal("Hello there.", candidate.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("STOP", candidate.GetProperty("finishReason").GetString());
        Assert.Equal(11, response.GetProperty("usageMetadata").GetProperty("promptTokenCount").GetInt32());
        Assert.Equal(4, response.GetProperty("usageMetadata").GetProperty("candidatesTokenCount").GetInt32());
        Assert.Equal(15, response.GetProperty("usageMetadata").GetProperty("totalTokenCount").GetInt32());
        Assert.Equal("llama3", response.GetProperty("modelVersion").GetString());
    }

    [Fact]
    public async Task WhatReachesTheBackendIsAnOllamaChatOnBoth()
    {
        // Rule 6: the dialect is a translation at the edge. Neither a node nor a backend learns it exists.
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1beta/models/llama3:generateContent", Request);

        foreach (var job in new[] { pair.Hub.LastJobJson, pair.Node.Backend.LastRequestJson })
        {
            var root = JsonDocument.Parse(job!).RootElement;

            Assert.Equal("llama3", root.GetProperty("model").GetString());
            Assert.Equal(64, root.GetProperty("options").GetProperty("num_predict").GetInt32());
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("Hi!", root.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.False(root.TryGetProperty("contents", out _));
        }
    }

    [Fact]
    public async Task AnSseStreamIsTheSamePiecesOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, Stream);

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:streamGenerateContent?alt=sse", Request);

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal("text/event-stream", hub.ContentType);
        Assert.Equal(hub.ContentType, node.ContentType);
        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        var pieces = Pieces(hub.Body);
        Assert.Equal(3, pieces.Count);
        Assert.Equal("Hello", string.Concat(pieces.Select(p => p.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString())));

        // Only the last piece ends the answer and carries the counts.
        Assert.False(pieces[0].GetProperty("candidates")[0].TryGetProperty("finishReason", out _));
        Assert.Equal("STOP", pieces[^1].GetProperty("candidates")[0].GetProperty("finishReason").GetString());
        Assert.Equal(15, pieces[^1].GetProperty("usageMetadata").GetProperty("totalTokenCount").GetInt32());
    }

    [Fact]
    public async Task AStreamWithoutAltSseIsOneJsonArrayOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, Stream);

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:streamGenerateContent", Request);

        Assert.Equal("application/json", hub.ContentType);
        Assert.Equal(Normalise(hub.Body), Normalise(node.Body));

        var pieces = JsonDocument.Parse(hub.Body).RootElement;
        Assert.Equal(JsonValueKind.Array, pieces.ValueKind);
        Assert.Equal(3, pieces.GetArrayLength());
    }

    [Fact]
    public async Task AStreamedCallIsAFunctionCallPartOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer,
        [
            """{"model":"llama3","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"name":"get_weather","arguments":{"city":"Sofia"}}}]},"done":false}""",
            """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}"""
        ]);

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:streamGenerateContent?alt=sse", """
            {"tools":[{"functionDeclarations":[{"name":"get_weather","parameters":{"type":"OBJECT","properties":{"city":{"type":"STRING"}}}}]}],
             "contents":[{"role":"user","parts":[{"text":"Weather in Sofia?"}]}]}
            """);

        Assert.Equal(NormaliseSse(hub.Body), NormaliseSse(node.Body));

        var call = Pieces(node.Body)[0].GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("functionCall");
        Assert.Equal("get_weather", call.GetProperty("name").GetString());
        Assert.Equal("Sofia", call.GetProperty("args").GetProperty("city").GetString());
        Assert.Equal("call_7", call.GetProperty("id").GetString());

        // D5: the OpenAPI schema reached the backend as JSON Schema.
        var parameters = JsonDocument.Parse(pair.Node.Backend.LastRequestJson!).RootElement
            .GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
        Assert.Equal("object", parameters.GetProperty("type").GetString());
        Assert.Equal("string", parameters.GetProperty("properties").GetProperty("city").GetProperty("type").GetString());
    }

    [Fact]
    public async Task AHostedToolIsWithheldAndNamedOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:generateContent",
            """{"tools":[{"googleSearch":{}},{"code_execution":{}}],"contents":[{"parts":[{"text":"Hi!"}]}]}""");

        Assert.Equal(HttpStatusCode.OK, hub.Status);
        Assert.Equal("googleSearch,codeExecution", hub.Withheld);
        Assert.Equal(hub.Withheld, node.Withheld);
        Assert.False(JsonDocument.Parse(pair.Node.Backend.LastRequestJson!).RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task ARequestTheApiWouldRefuseIsA400InGooglesEnvelopeOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:generateContent", """{"contents":[]}""");

        Assert.Equal(HttpStatusCode.BadRequest, hub.Status);
        Assert.Equal(hub.Status, node.Status);
        Assert.Equal(hub.Body, node.Body);

        var error = JsonDocument.Parse(hub.Body).RootElement.GetProperty("error");
        Assert.Equal(400, error.GetProperty("code").GetInt32());
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("status").GetString());
        Assert.Contains("contents", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ABackendThatFailsIsAGoogleErrorOnBoth()
    {
        await using var pair = await Pair.StartAsync(Answer, failure: "the engine fell over");

        var (hub, node) = await pair.PostAsync("/v1beta/models/llama3:generateContent", Request);

        Assert.Equal(HttpStatusCode.BadGateway, hub.Status);
        Assert.Equal(hub.Status, node.Status);

        foreach (var body in new[] { hub.Body, node.Body })
        {
            var error = JsonDocument.Parse(body).RootElement.GetProperty("error");

            Assert.Equal(502, error.GetProperty("code").GetInt32());
            Assert.Contains("the engine fell over", error.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData("/v1beta/models/llama3:countTokens")]
    [InlineData("/v1/models/llama3:countTokens")]
    public async Task CountingTokensIsRefusedOnBothBecauseNothingHereCanCount(string path)
    {
        await using var pair = await Pair.StartAsync(Answer);

        var (hub, node) = await pair.PostAsync(path, Request);

        Assert.Equal(HttpStatusCode.NotImplemented, hub.Status);
        Assert.Equal(hub.Status, node.Status);
        Assert.Equal(hub.Body, node.Body);
        Assert.Equal("UNIMPLEMENTED", JsonDocument.Parse(hub.Body).RootElement.GetProperty("error").GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheModelListIsGooglesAtV1betaAndForAGoogleKeyAtV1()
    {
        await using var pair = await Pair.StartAsync(Answer);

        foreach (var client in new[] { pair.Hub.Client, pair.Node.Client })
        {
            var beta = JsonDocument.Parse(await client.GetStringAsync("/v1beta/models")).RootElement;
            var model = beta.GetProperty("models")[0];

            Assert.Equal("models/llama3", model.GetProperty("name").GetString());
            Assert.Contains("generateContent", model.GetProperty("supportedGenerationMethods").EnumerateArray().Select(m => m.GetString()));

            using var asked = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
            asked.Headers.Add("x-goog-api-key", "any");
            var google = JsonDocument.Parse(await (await client.SendAsync(asked)).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("models/llama3", google.GetProperty("models")[0].GetProperty("name").GetString());

            using var one = new HttpRequestMessage(HttpMethod.Get, "/v1/models/llama3");
            one.Headers.Add("x-goog-api-key", "any");
            var single = JsonDocument.Parse(await (await client.SendAsync(one)).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("models/llama3", single.GetProperty("name").GetString());

            var openAi = JsonDocument.Parse(await client.GetStringAsync("/v1/models")).RootElement;
            Assert.Equal("list", openAi.GetProperty("object").GetString());
        }
    }

    [Fact]
    public async Task TheHubCountsTheRequestsThatArrivedInThisDialect()
    {
        await using var pair = await Pair.StartAsync(Answer);

        await pair.PostAsync("/v1beta/models/llama3:generateContent", Request);
        await pair.PostAsync("/v1/models/llama3:generateContent", Request);

        Assert.Equal(2, pair.Hub.Services.GetRequiredService<Metrics>().Snapshot(DateTimeOffset.UtcNow).GeminiRequestsTotal);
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
            request.Headers.Add("x-goog-api-client", "google-genai-sdk/3.9.0");

            using var response = await client.SendAsync(request);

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

    private static List<JsonElement> Pieces(string body)
        => body.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => JsonDocument.Parse(frame["data: ".Length..]).RootElement.Clone())
            .ToList();

    private static string NormaliseSse(string body)
        => string.Join("\n", Pieces(body).Select(p => Normalise(p.GetRawText())));

    /// <summary>Only the response id differs between two answers.</summary>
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
                    obj.Remove("responseId");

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
