using System.Net;
using System.Text;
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
/// Phase 183: the routes that make the fleet embed for a caller — ingestion, the vector routes' text, a search, a federated
/// retrieval — take the caller's limits as a chat does. Until v3.143 they were metered and admitted by nothing.
/// </summary>
public class RetrievalAdmissionTests
{
    private const string Vectors = """{"model":"bge","embeddings":[[0.1,0.2,0.3]],"prompt_eval_count":4}""";

    public static TheoryData<string, string> Routes => new()
    {
        { "/api/vector/docs/upsert", """{"id":"a","text":"hello","model":"bge"}""" },
        { "/api/vector/docs/query", """{"text":"hello","model":"bge","k":3}""" },
        { "/api/vector/docs/retrieve", """{"text":"hello","model":"bge","k":3}""" },
        { "/api/collections/docs/search", """{"query":"hello","embeddingModel":"bge"}""" },
        { "/api/collections/docs/documents", """{"id":"doc-1","text":"hello there, a short document","model":"bge"}""" },
        { "/api/retrieve/federated", """{"query":"hello","collections":["docs"],"embeddingModel":"bge"}""" }
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task ARateLimitIsA429WithRetryAfterAndNothingIsSent(string route, string body)
    {
        await using var hub = await Hub(new ClientLimits { RequestsPerMinute = 1 });

        var first = await hub.Client.PostAsync(route, Json(body));
        var sent = hub.Dispatcher.Dispatches;
        var second = await hub.Client.PostAsync(route, Json(body));

        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.True(sent > 0);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.NotNull(second.Headers.RetryAfter);
        Assert.Contains("exceeded 1 requests per minute", await second.Content.ReadAsStringAsync());
        Assert.Equal(sent, hub.Dispatcher.Dispatches);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task ASpentDailyTokenBudgetIsA402(string route, string body)
    {
        // The first embed is metered at the funnel (4 tokens) and the budget is 1: the next request hears 402.
        await using var hub = await Hub(new ClientLimits { TokensPerDay = 1 });

        var first = await hub.Client.PostAsync(route, Json(body));
        var second = await hub.Client.PostAsync(route, Json(body));

        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.PaymentRequired, second.StatusCode);
        Assert.Contains("daily token budget", await second.Content.ReadAsStringAsync());
        Assert.NotNull(second.Headers.RetryAfter);
    }

    [Fact]
    public async Task TheConcurrencySlotIsGivenBackWhenTheRouteAnswers()
    {
        await using var hub = await Hub(new ClientLimits { MaxConcurrent = 1 });

        for (var i = 0; i < 3; i++)
        {
            var response = await hub.Client.PostAsync("/api/vector/docs/query", Json("""{"text":"hello","model":"bge","k":3}"""));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task AVectorTheCallerComputedIsNotAdmitted()
    {
        // D2: the fleet does nothing for it, so it spends nothing of the caller's rate.
        await using var hub = await Hub(new ClientLimits { RequestsPerMinute = 1 });

        var a = await hub.Client.PostAsync("/api/vector/docs/upsert", Json("""{"id":"a","vector":[0.1,0.2,0.3]}"""));
        var b = await hub.Client.PostAsync("/api/vector/docs/query", Json("""{"vector":[0.1,0.2,0.3],"k":3}"""));
        var text = await hub.Client.PostAsync("/api/vector/docs/query", Json("""{"text":"hello","model":"bge","k":3}"""));
        var again = await hub.Client.PostAsync("/api/vector/docs/query", Json("""{"text":"hello","model":"bge","k":3}"""));

        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        Assert.Equal(HttpStatusCode.OK, text.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
    }

    [Fact]
    public async Task AKeyLimitedToItsChatModelsStillSearchesWithTheOperatorsDefault()
    {
        // D1: the admission here asks no allowlist; the dispatcher does, with the operator's defaults exempt (174 D2).
        await using var hub = await Hub(new ClientLimits { AllowedModels = ["llama3"], RequestsPerMinute = 10 });

        var response = await hub.Client.PostAsync("/api/vector/docs/query", Json("""{"text":"hello","k":3}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ANodeOwnedIngestIsAdmittedAtTheHubBeforeTheOwnerIsAsked()
    {
        await using var hub = await Hub(new ClientLimits { RequestsPerMinute = 1 });
        hub.Ownership.Assign("node-9", ["owned"]);
        var body = """{"id":"doc-1","text":"hello","model":"bge"}""";

        // node-9 is not connected: the first goes looking for it (503), the second never does.
        var first = await hub.Client.PostAsync("/api/collections/owned/documents", Json(body));
        var second = await hub.Client.PostAsync("/api/collections/owned/documents", Json(body));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public async Task AClientWithNoLimitsIsAsBefore()
    {
        await using var hub = await Hub(null);

        for (var i = 0; i < 5; i++)
        {
            var response = await hub.Client.PostAsync("/api/collections/docs/search", Json("""{"query":"hello","embeddingModel":"bge"}"""));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task ReadingTheCorpusIsNotAdmitted()
    {
        await using var hub = await Hub(new ClientLimits { RequestsPerMinute = 1 });

        for (var i = 0; i < 3; i++)
        {
            var response = await hub.Client.GetAsync("/api/collections/docs/documents");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task EveryRouteThatWritesOrSearchesACollectionTakesTheDoor()
    {
        // D1: the door is opted into where a route is mapped, so the route somebody adds next is the hole — unless this fails.
        await using var hub = await Hub(null);
        var posts = hub.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Where(e => e.RoutePattern.RawText is { } p
                && (p.StartsWith("/api/vector/{collection}/", StringComparison.Ordinal)
                    || p.StartsWith("/api/collections/{collection}/", StringComparison.Ordinal)
                    || p.StartsWith("/api/retrieve", StringComparison.Ordinal)))
            .ToArray();

        Assert.Equal(6, posts.Length);
        Assert.All(posts, e => Assert.NotNull(e.Metadata.GetMetadata<InferHub.Coordinator.Endpoints.RetrievalAdmission.Marker>()));
    }

    // ---- harness --------------------------------------------------------------------------------------

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>The real dispatcher over the hub's own meter, so what an embed costs reaches the admission that refuses the next one.</summary>
    private static async Task<HubHost> Hub(ClientLimits? limits)
    {
        var client = new ResolvedClient("team-a", limits);

        var hub = await HubHost.StartAsync(
            Vectors,
            models: [new ModelInfo("llama3", null, null), new ModelInfo("bge", null, null), new ModelInfo("test-embed", null, null)],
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
                    sp.GetRequiredService<UsageMeter>(),
                    sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                    NullLogger<EmbeddingDispatcher>.Instance,
                    ingestion: sp.GetRequiredService<IOptions<IngestionOptions>>()));
            },
            map: app => app.Use(async (context, next) =>
            {
                context.Items[BearerApiKeyMiddleware.ClientItemKey] = client;
                await next();
            }));

        await hub.CreateCollectionAsync("docs", 3);
        return hub;
    }
}
