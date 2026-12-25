using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InferHub.Node;
using InferHub.Shared.Contracts;
using InferHub.Shared.Vector;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 184 on a solo node, which runs the same pipeline: a corpus filled by one embedding model and asked with another of
/// a different length is a 400 on the search and in every chat dialect — and on the owner of a node-owned collection, the
/// corpus search the hub sends comes back refused with that 400, so the hub can pass it on.
/// </summary>
public class SoloRetrievalDimensionTests
{
    [Fact]
    public async Task ASearchAndAChatAreA400AfterTheEmbeddingModelChangesLength()
    {
        await using var host = await FilledThenNarrowedAsync();

        var search = await host.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello"}"""));
        var searchBody = await search.Content.ReadFromJsonAsync<JsonElement>();
        var chat = await host.Client.SendAsync(SoloRetrievalTests.Chat("docs", "hello"));
        var openAi = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = Json("""{"model":"llama3","messages":[{"role":"user","content":"hello"}]}""")
        };
        openAi.Headers.Add("X-InferHub-Retrieve", "docs");
        var openAiResponse = await host.Client.SendAsync(openAi);
        var openAiBody = await openAiResponse.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, search.StatusCode);
        Assert.Equal(RetrievalRefusedException.DimensionMismatchCode, searchBody.GetProperty("code").GetString());
        Assert.Contains($"holds vectors of {TestEmbeddings.Dimension}", searchBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, chat.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, openAiResponse.StatusCode);
        Assert.Equal(RetrievalRefusedException.DimensionMismatchCode, openAiBody.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheOwnersCorpusSearchIsRefusedWithA400ForTheHubToPassOn()
    {
        await using var host = await FilledThenNarrowedAsync();
        var executor = host.Services.GetRequiredService<InferenceExecutor>();

        var result = await executor.RunAsync(
            new InferenceJob(Guid.NewGuid(), CorpusJobKinds.Search, JsonSerializer.Serialize(
                new CorpusSearchJob("docs", "hello", 3, null, null, null, null), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(400, result.Status);
        Assert.Contains("holds vectors of", result.Error);
    }

    [Fact]
    public async Task TheSameLengthIsAsBefore()
    {
        await using var host = await SoloRetrievalTests.StartWithRetrievalAsync();
        await SoloRetrievalTests.IngestAsync(host, "docs", "d1", "hello there, a short document");

        var search = await host.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello"}"""));

        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
    }

    /// <summary>Ingested with the deterministic 32-value embeddings, then asked with the canned three-value answer.</summary>
    private static async Task<SoloHost> FilledThenNarrowedAsync()
    {
        var host = await SoloRetrievalTests.StartWithRetrievalAsync();
        await SoloRetrievalTests.IngestAsync(host, "docs", "d1", "hello there, a short document");
        host.Backend.DeterministicEmbeddings = false;
        return host;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
