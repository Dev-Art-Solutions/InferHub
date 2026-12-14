using System.Net;
using System.Text;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ingestion;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 174: a model the hub runs beside a request — the embedding model of a vector upsert, an ingestion or a search, the
/// model a search reranks with — answers to the key's <c>AllowedModels</c>, and outside it reads as a model nobody holds.
/// </summary>
public class RetrievalAllowlistTests
{
    private const string Vectors = """{"model":"bge","embeddings":[[0.1,0.2,0.3]],"prompt_eval_count":4}""";

    public static TheoryData<string, string> Routes => new()
    {
        { "/api/vector/docs/upsert", """{"id":"a","text":"hello","model":"bge"}""" },
        { "/api/vector/docs/query", """{"text":"hello","model":"bge","k":3}""" },
        { "/api/vector/docs/retrieve", """{"text":"hello","model":"bge","k":3}""" },
        { "/api/collections/docs/search", """{"query":"hello","embeddingModel":"bge"}""" },
        { "/api/collections/docs/documents", """{"id":"doc-1","text":"hello there, a short document","model":"bge"}""" }
    };

    // ---- the routes: outside the list is the bytes of a model nobody holds -----------------------

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task ANamedEmbeddingModelOutsideTheAllowlistIsAnsweredAsOneNobodyHolds(string route, string body)
    {
        // The fleet holds bge; the key may use only llama3.
        await using var limited = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true);
        var refused = await limited.Client.PostAsync(route, Json(body));

        // Nobody holds bge; the key may use anything.
        await using var open = await Hub(null, holdsBge: false);
        var missing = await open.Client.PostAsync(route, Json(body));

        Assert.Null(limited.Dispatcher.LastJobKind);
        Assert.Equal(missing.StatusCode, refused.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync());
        Assert.Contains("no node is advertising embedding model 'bge'", ErrorOf(await refused.Content.ReadAsStringAsync()));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task AModelOnTheListIsEmbedded(string route, string body)
    {
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3", " BGE "] }, holdsBge: true);

        var response = await hub.Client.PostAsync(route, Json(body));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("embed", hub.Dispatcher.LastJobKind);
    }

    [Fact]
    public async Task TheOperatorsDefaultEmbeddingModelAnswersEveryKey()
    {
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true);

        // Named nothing: the default. Named it: the same model, the operator's choice for everyone (D2).
        var unnamed = await hub.Client.PostAsync("/api/vector/docs/upsert", Json("""{"id":"a","text":"hello"}"""));
        var named = await hub.Client.PostAsync("/api/vector/docs/upsert", Json("""{"id":"b","text":"hello","model":"test-embed"}"""));

        Assert.Equal(HttpStatusCode.OK, unnamed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
    }

    [Fact]
    public async Task ARerankModelOutsideTheAllowlistIsDroppedAsOneNobodyHolds()
    {
        var reranker = new RecordingReranker();
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true, reranker: reranker);
        // Two candidates: a pool of one is never reranked.
        await hub.UpsertAsync("docs", new VectorUpsert("x", [0.1f, 0.2f, 0.3f], Payload: System.Text.Json.JsonSerializer.SerializeToElement("hello")));
        await hub.UpsertAsync("docs", new VectorUpsert("y", [0.3f, 0.2f, 0.1f], Payload: System.Text.Json.JsonSerializer.SerializeToElement("there")));

        var outside = await hub.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello","rerank":true,"model":"qwen-big"}"""));
        var inside = await hub.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello","rerank":true,"model":"llama3"}"""));

        Assert.Equal(HttpStatusCode.OK, outside.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Equal([null, "llama3"], reranker.Models);
    }

    // ---- a node-owned collection: the owner embeds, so the hub asks first (D4) --------------------

    [Fact]
    public async Task ANodeOwnedIngestOutsideTheAllowlistIsRefusedBeforeTheOwnerIsAsked()
    {
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true);
        hub.Ownership.Assign("node-9", ["owned"]);

        var response = await hub.Client.PostAsync(
            "/api/collections/owned/documents",
            Json("""{"id":"doc-1","text":"hello","model":"bge"}"""));

        // A 503 would mean the hub went looking for the owner (node-9 is not connected).
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("no node is advertising embedding model 'bge'", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ANodeOwnedSearchOutsideTheAllowlistIsRefusedAsTheHubsPipelineRefuses()
    {
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true);
        hub.Ownership.Assign("node-9", ["owned"]);

        var nodeOwned = await hub.Client.PostAsync("/api/collections/owned/search", Json("""{"query":"hello","embeddingModel":"bge"}"""));
        var hubOwned = await hub.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello","embeddingModel":"bge"}"""));

        Assert.Equal(HttpStatusCode.FailedDependency, nodeOwned.StatusCode);
        Assert.Equal(await hubOwned.Content.ReadAsStringAsync(), await nodeOwned.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AFederatedSearchMarksANodeOwnedCorpusOutsideTheAllowlistUnavailable()
    {
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, holdsBge: true);
        hub.Ownership.Assign("node-9", ["owned"]);

        var response = await hub.Client.PostAsync(
            "/api/retrieve/federated",
            Json("""{"query":"hello","collections":["owned","docs"],"embeddingModel":"bge"}"""));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(hub.Dispatcher.LastJobKind);
        Assert.Equal(2, CountOf(text, "\"status\":\"unavailable\""));
    }

    // ---- the dispatcher, where every hub embed passes (D1) ------------------------------------------

    [Fact]
    public async Task TheDispatcherRefusesAModelOutsideTheCallersListWithTheExceptionOfOneNobodyHolds()
    {
        var nodes = new CountingNodes();
        var subject = Subject(nodes);

        using (EmbeddingAttribution.Enter(new ResolvedClient("team-a", new ClientLimits { AllowedModels = ["llama3"] })))
        {
            var refused = await Assert.ThrowsAsync<NoEmbeddingNodeException>(() =>
                subject.DispatchEmbedAsync("""{"model":"bge","input":"x"}""", null, CancellationToken.None));
            Assert.Equal(new NoEmbeddingNodeException("bge").Message, refused.Message);

            // Both of the operator's choices answer the same key.
            await subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None);
            await subject.DispatchEmbedAsync("""{"model":"chunks-model","input":"x"}""", null, CancellationToken.None);
        }

        Assert.Equal(2, nodes.Dispatches);
    }

    [Fact]
    public async Task ACallerWithNoListEmbedsWithAnyModelAsBefore()
    {
        var nodes = new CountingNodes();
        var subject = Subject(nodes);

        using (EmbeddingAttribution.Enter(new ResolvedClient("team-a", new ClientLimits { RequestsPerMinute = 5 })))
        {
            await subject.DispatchEmbedAsync("""{"model":"bge","input":"x"}""", null, CancellationToken.None);
        }

        await subject.DispatchEmbedAsync("""{"model":"bge","input":"x"}""", null, CancellationToken.None);

        Assert.Equal(2, nodes.Dispatches);
    }

    // ---- harness --------------------------------------------------------------------------------------

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>The <c>error</c> a route answered, or its <c>Error</c> field for ingestion's partial result.</summary>
    private static string ErrorOf(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("error").GetString() ?? "";

    private static int CountOf(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>The fixture's retrieval stack over the real dispatcher and the real router, so "nobody holds it" is the fleet's answer.</summary>
    private static async Task<HubHost> Hub(ClientLimits? limits, bool holdsBge, IReranker? reranker = null)
    {
        var client = new ResolvedClient("team-a", limits);
        IReadOnlyList<ModelInfo> models = holdsBge
            ? [new ModelInfo("llama3", null, null), new ModelInfo("bge", null, null), new ModelInfo("test-embed", null, null)]
            : [new ModelInfo("llama3", null, null), new ModelInfo("test-embed", null, null)];

        var hub = await HubHost.StartAsync(
            Vectors,
            models: models,
            retrieval: true,
            configure: builder =>
            {
                builder.Services.Configure<VectorStoreOptions>(o => o.DefaultEmbeddingModel = "test-embed");
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddSingleton<IRouter>(sp =>
                {
                    var routing = Options.Create(new RouterOptions());
                    return new Router(sp.GetRequiredService<INodeRegistry>(), new ConversationAffinity(routing), new ThroughputTracker(), routing);
                });
                builder.Services.AddSingleton<IEmbeddingDispatcher>(sp => new EmbeddingDispatcher(
                    sp.GetRequiredService<IRouter>(),
                    sp.GetRequiredService<IDispatcher>(),
                    sp.GetRequiredService<IOptions<VectorStoreOptions>>(),
                    TestUsage.Meter(),
                    sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                    NullLogger<EmbeddingDispatcher>.Instance,
                    ingestion: sp.GetRequiredService<IOptions<IngestionOptions>>()));

                if (reranker is not null)
                {
                    builder.Services.AddSingleton(reranker);
                }
            },
            map: app => app.Use(async (context, next) =>
            {
                context.Items[BearerApiKeyMiddleware.ClientItemKey] = client;
                await next();
            }));

        await hub.CreateCollectionAsync("docs", 3);
        return hub;
    }

    private static EmbeddingDispatcher Subject(CountingNodes nodes)
    {
        var registry = new NodeRegistry();
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-a", new NodeRegistration("node-a", "node-a", "http://localhost:11434/", "3.135.0"), now);
        registry.ReportModels(
            "conn-a",
            new NodeModels("node-a", [new ModelInfo("nomic", null, null), new ModelInfo("bge", null, null), new ModelInfo("chunks-model", null, null)], now),
            now);

        var routing = Options.Create(new RouterOptions());
        return new EmbeddingDispatcher(
            new Router(registry, new ConversationAffinity(routing), new ThroughputTracker(), routing),
            nodes,
            Options.Create(new VectorStoreOptions { Enabled = true, DefaultEmbeddingModel = "nomic" }),
            TestUsage.Meter(),
            TestUsage.NoHttpContext(),
            NullLogger<EmbeddingDispatcher>.Instance,
            ingestion: Options.Create(new IngestionOptions { EmbeddingModel = "chunks-model" }));
    }

    private sealed class RecordingReranker : IReranker
    {
        public List<string?> Models { get; } = [];

        public Task<IReadOnlyList<VectorMatch>> RerankAsync(string query, IReadOnlyList<VectorMatch> candidates, string? model, CancellationToken cancellationToken)
        {
            Models.Add(model);
            return Task.FromResult(candidates);
        }
    }

    private sealed class CountingNodes : IDispatcher
    {
        public int Dispatches { get; private set; }

        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            Dispatches++;
            return Task.FromResult(InferenceResult.Succeeded(job.JobId, Vectors));
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new NotImplementedException();

        public bool Complete(InferenceResult result) => throw new NotImplementedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotImplementedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotImplementedException();
    }
}
