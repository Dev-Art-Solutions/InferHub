using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InferHub.Shared.Vector;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 184: a query embedded by a model whose vectors are not the collection's length. The vector routes have answered 400
/// since phase 14; a search, a federated retrieval and a chat's retrieval answered 500 (found in 174). Now every one of them
/// is a 400 that names the model, both lengths and the collection — whatever <c>Retrieval:OnMissing</c> says.
/// </summary>
public class RetrievalDimensionTests
{
    // HubHost's retrieval embeds deterministically into TestEmbeddings.Dimension (32) values; "narrow" holds 8.
    private const string Chat = """{"model":"llama3","message":{"role":"assistant","content":"hi"},"done":true}""";

    [Fact]
    public async Task ASearchIsA400NamingTheModelBothLengthsAndTheCollection()
    {
        await using var hub = await Hub();

        var response = await hub.Client.PostAsync("/api/collections/narrow/search", Json("""{"query":"hello"}"""));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = body.GetProperty("error").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(RetrievalRefusedException.DimensionMismatchCode, body.GetProperty("code").GetString());
        Assert.Contains("'test-embed'", error);
        Assert.Contains($"{TestEmbeddings.Dimension} dimensions", error);
        Assert.Contains("collection 'narrow' holds vectors of 8", error);
    }

    [Fact]
    public async Task ASearchNamesTheModelTheCallerAskedFor()
    {
        await using var hub = await Hub();

        var response = await hub.Client.PostAsync("/api/collections/narrow/search", Json("""{"query":"hello","embeddingModel":"bge"}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("'bge'", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task AKeywordSearchEmbedsNothingAndStillAnswers()
    {
        await using var hub = await Hub();

        var response = await hub.Client.PostAsync("/api/collections/narrow/search", Json("""{"query":"hello","mode":"keyword"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AFederatedRetrievalMarksTheOneCollectionRefusedAndTheOthersAnswer()
    {
        await using var hub = await Hub();
        await hub.CreateCollectionAsync("wide", TestEmbeddings.Dimension);
        await hub.UpsertAsync("wide", new VectorUpsert("w1", TestEmbeddings.Of("hello there"), Payload("hello there")));

        var response = await hub.Client.PostAsync(
            "/api/retrieve/federated", Json("""{"query":"hello","collections":["narrow","wide"]}"""));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var sources = body.GetProperty("sources").EnumerateArray().ToDictionary(s => s.GetProperty("collection").GetString()!);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("refused", sources["narrow"].GetProperty("status").GetString());
        Assert.Contains("holds vectors of 8", sources["narrow"].GetProperty("error").GetString());
        Assert.Equal("ok", sources["wide"].GetProperty("status").GetString());
        Assert.False(sources["wide"].TryGetProperty("error", out _));
        Assert.Equal("w1", body.GetProperty("matches")[0].GetProperty("id").GetString());
    }

    public static TheoryData<string, string, string> ChatDialects => new()
    {
        { "/api/chat", """{"model":"llama3","messages":[{"role":"user","content":"hello"}],"stream":false}""", "error" },
        { "/api/generate", """{"model":"llama3","prompt":"hello","stream":false}""", "error" },
        { "/v1/chat/completions", """{"model":"llama3","messages":[{"role":"user","content":"hello"}]}""", "invalid_request_error" },
        { "/v1/responses", """{"model":"llama3","input":"hello"}""", "invalid_request_error" },
        { "/v1/messages", """{"model":"llama3","max_tokens":16,"messages":[{"role":"user","content":"hello"}]}""", "invalid_request_error" },
        { "/v1beta/models/llama3:generateContent", """{"contents":[{"role":"user","parts":[{"text":"hello"}]}]}""", "INVALID_ARGUMENT" }
    };

    [Theory]
    [MemberData(nameof(ChatDialects))]
    public async Task AChatsRetrievalIsA400InItsOwnDialectAndTheChatIsNeverSent(string route, string body, string marker)
    {
        await using var hub = await Hub();

        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = Json(body) };
        request.Headers.Add("X-InferHub-Retrieve", "narrow");
        var response = await hub.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("holds vectors of 8", text);
        Assert.Contains(marker, text);
        Assert.Equal(0, hub.Dispatcher.Dispatches);
    }

    [Fact]
    public async Task AnOpenAiCallerReadsTheCode()
    {
        await using var hub = await Hub();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = Json("""{"model":"llama3","messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Add("X-InferHub-Retrieve", "narrow");
        var body = await (await hub.Client.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(RetrievalRefusedException.DimensionMismatchCode, body.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task OnMissingPassthroughDoesNotTurnItIntoAnUngroundedAnswer()
    {
        // D2: the chat named a collection it can never get with this model; answering it without the context, on every
        // request, is the failure passthrough exists to allow for an outage — not for this.
        await using var hub = await Hub(passthrough: true);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = Json("""{"model":"llama3","messages":[{"role":"user","content":"hello"}],"stream":false}""")
        };
        request.Headers.Add("X-InferHub-Retrieve", "narrow");
        var response = await hub.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, hub.Dispatcher.Dispatches);
    }

    [Fact]
    public async Task ARightLengthChatIsAsBefore()
    {
        await using var hub = await Hub();
        await hub.CreateCollectionAsync("wide", TestEmbeddings.Dimension);
        await hub.UpsertAsync("wide", new VectorUpsert("w1", TestEmbeddings.Of("hello there"), Payload("hello there")));

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = Json("""{"model":"llama3","messages":[{"role":"user","content":"hello"}],"stream":false}""")
        };
        request.Headers.Add("X-InferHub-Retrieve", "wide");
        var response = await hub.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("w1", response.Headers.GetValues("X-InferHub-Sources").Single());
    }

    [Fact]
    public async Task AMissingCollectionIsStillWhatItWas()
    {
        // The length is asked of the store after the embed; a collection that is not there keeps its own answer.
        await using var hub = await Hub();

        var search = await hub.Client.PostAsync("/api/collections/nowhere/search", Json("""{"query":"hello"}"""));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = Json("""{"model":"llama3","messages":[{"role":"user","content":"hello"}],"stream":false}""")
        };
        request.Headers.Add("X-InferHub-Retrieve", "nowhere");
        var chat = await hub.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, search.StatusCode);
        Assert.Equal(HttpStatusCode.FailedDependency, chat.StatusCode);
    }

    [Fact]
    public async Task ANodeOwnersRefusalIsPassedOnAsA400()
    {
        await using var hub = await Hub();
        hub.Ownership.Assign("node-1", ["site-docs"]);
        hub.Dispatcher.Failure = "embedding model 'x' gives vectors of 3 dimensions; collection 'site-docs' holds vectors of 768";
        hub.Dispatcher.FailureStatus = 400;

        var response = await hub.Client.PostAsync("/api/collections/site-docs/search", Json("""{"query":"hello"}"""));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("holds vectors of 768", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ANodeOwnerThatFailsWithoutAStatusIsStillA503()
    {
        // An owner older than this release says nothing about whose fault it was.
        await using var hub = await Hub();
        hub.Ownership.Assign("node-1", ["site-docs"]);
        hub.Dispatcher.Failure = "boom";

        var response = await hub.Client.PostAsync("/api/collections/site-docs/search", Json("""{"query":"hello"}"""));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // ---- harness --------------------------------------------------------------------------------------

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static JsonElement Payload(string text) => JsonSerializer.SerializeToElement(new { text });

    private static async Task<HubHost> Hub(bool passthrough = false)
    {
        var hub = await HubHost.StartAsync(
            Chat,
            models: [new InferHub.Shared.Contracts.ModelInfo("llama3", null, null)],
            retrieval: true,
            configure: passthrough
                // The fixture hands the pipeline its own options object; the last registration is the one resolved.
                ? builder => builder.Services.AddSingleton(sp => new RetrievalPipeline(
                    new VectorStoreOptions { Enabled = true, DefaultEmbeddingModel = "test-embed", Retrieval = { OnMissing = "passthrough" } },
                    sp.GetRequiredService<IVectorStore>(),
                    sp.GetRequiredService<IEmbeddingDispatcher>(),
                    sp.GetRequiredService<IVectorQueryRouter>(),
                    sp.GetRequiredService<IReranker>(),
                    sp.GetRequiredService<IRetrievalMetrics>(),
                    NullVectorLog.Instance))
                : null);
        await hub.CreateCollectionAsync("narrow", 8);
        await hub.UpsertAsync("narrow", new VectorUpsert("n1", new float[8], Payload("hello")));
        return hub;
    }
}
