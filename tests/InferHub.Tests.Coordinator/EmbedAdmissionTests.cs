using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 167: an embedding somebody asks for takes the door a chat takes — the client's limits at the edge, the wait
/// for a full fleet and a second node when the first leaves in the dispatcher.
/// </summary>
public class EmbedAdmissionTests
{
    private const string Vectors = """{"model":"nomic","embeddings":[[0.1,0.2,0.3]],"prompt_eval_count":4}""";

    public static TheoryData<string, string> Routes => new()
    {
        { "/api/embed", """{"model":"nomic","input":"hello"}""" },
        { "/api/embeddings", """{"model":"nomic","prompt":"hello"}""" },
        { "/v1/embeddings", """{"model":"nomic","input":"hello"}""" }
    };

    // ---- the edge: the client's own limits ------------------------------------------------

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task AModelOutsideTheAllowlistIsTheSame404AsOneNobodyHolds(string route, string body)
    {
        var counting = new CountingEmbeddings();
        await using var limited = await Hub(new ClientLimits { AllowedModels = ["llama3"] }, counting);
        var refused = await limited.Client.PostAsync(route, Json(body));

        var missing = new CountingEmbeddings { Throw = new NoEmbeddingNodeException("nomic") };
        await using var open = await Hub(null, missing);
        var notFound = await open.Client.PostAsync(route, Json(body));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(0, counting.Calls);
        Assert.Equal(await notFound.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync());
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task ARateLimitRefusesTheSecondEmbedWithRetryAfter(string route, string body)
    {
        var counting = new CountingEmbeddings();
        await using var hub = await Hub(new ClientLimits { RequestsPerMinute = 1 }, counting);

        var first = await hub.Client.PostAsync(route, Json(body));
        var second = await hub.Client.PostAsync(route, Json(body));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.NotNull(second.Headers.RetryAfter);
        Assert.Equal(1, counting.Calls);
    }

    [Fact]
    public async Task ASpentTokenBudgetRefusesAnEmbedWith402()
    {
        var counting = new CountingEmbeddings();
        await using var hub = await Hub(new ClientLimits { TokensPerDay = 3 }, counting);

        // The first embed is admitted and spends four tokens of three: the budget lags by one request (25 D4).
        Assert.Equal(HttpStatusCode.OK, (await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""))).StatusCode);
        hub.Services.GetRequiredService<AdmissionControl>().RecordTokens("team-a", 4, DateTimeOffset.UtcNow);

        var refused = await hub.Client.PostAsync("/v1/embeddings", Json("""{"model":"nomic","input":"hello"}"""));

        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal("insufficient_quota", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, counting.Calls);
    }

    [Fact]
    public async Task AClientWithNoLimitsEmbedsAsItAlwaysDid()
    {
        var counting = new CountingEmbeddings();
        await using var hub = await Hub(null, counting);

        var response = await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Vectors, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HoldersThatCannotAnswerNowAreA503NamingWhyNotA404()
    {
        var missing = new CountingEmbeddings { Throw = new NoEmbeddingNodeException("nomic") };
        await using var hub = await Hub(null, missing, [new ModelInfo("nomic", "sha256:abc", 100)]);
        var now = DateTimeOffset.UtcNow;
        ((NodeRegistry)hub.Services.GetRequiredService<INodeRegistry>())
            .Touch("conn-1", new Heartbeat("node-1", now, InFlight: 0, Backend: BackendHealth.Unreachable), now);

        var response = await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Contains("unhealthy inference backend", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AFleetThatStayedFullIsA503WithRetryAfterOnBothDialects()
    {
        var busy = new CountingEmbeddings { Throw = new EmbeddingUnavailableException("every node serving 'nomic' stayed at capacity for 30s", 30) };
        await using var hub = await Hub(null, busy);

        var ollama = await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""));
        var openAi = await hub.Client.PostAsync("/v1/embeddings", Json("""{"model":"nomic","input":"hello"}"""));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ollama.StatusCode);
        Assert.Equal(30, ollama.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, openAi.StatusCode);
        Assert.Equal(30, openAi.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
    }

    [Fact]
    public async Task TheLeaseIsGivenBackSoTheNextEmbedIsAdmitted()
    {
        var counting = new CountingEmbeddings();
        await using var hub = await Hub(new ClientLimits { MaxConcurrent = 1 }, counting);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""))).StatusCode);
        }

        // A failure gives it back too.
        counting.Throw = new InvalidOperationException("embed job failed");
        Assert.Equal(HttpStatusCode.BadRequest, (await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""))).StatusCode);
        counting.Throw = null;
        Assert.Equal(HttpStatusCode.OK, (await hub.Client.PostAsync("/api/embed", Json("""{"model":"nomic","input":"hello"}"""))).StatusCode);
    }

    // ---- the dispatcher: the fleet ---------------------------------------------------------

    [Fact]
    public async Task AnEmbedWaitsForAFullFleetAndGoesWhenAPlaceFrees()
    {
        var registry = Fleet(maxConcurrency: 1, "a");
        registry.IncrementInFlight("conn-a");
        var nodes = new ScriptedNodes();
        var subject = Subject(registry, nodes, new QueueOptions { MaxWaitSeconds = 10 });

        var embed = subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(embed.IsCompleted);
        Assert.Equal(0, nodes.Dispatches);

        registry.DecrementInFlight("conn-a");

        Assert.Equal(Vectors, await embed.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, nodes.Dispatches);
    }

    [Fact]
    public async Task AnEmbedThatWaitedTheWholeBoundIsRefusedAndNeverSent()
    {
        var registry = Fleet(maxConcurrency: 1, "a");
        registry.IncrementInFlight("conn-a");
        var nodes = new ScriptedNodes();
        var subject = Subject(registry, nodes, new QueueOptions { MaxWaitSeconds = 1 });

        var refused = await Assert.ThrowsAsync<EmbeddingUnavailableException>(() =>
            subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None));

        Assert.Equal(1, refused.RetryAfterSeconds);
        Assert.Contains("stayed at capacity", refused.Message);
        Assert.Equal(0, nodes.Dispatches);
    }

    [Fact]
    public async Task AnEmbedWhoseNodeLeftIsSentAgainToAnotherOne()
    {
        var registry = Fleet(maxConcurrency: null, "a", "b");
        var nodes = new ScriptedNodes { LeavesFirst = true };
        var metrics = new Metrics();
        var subject = Subject(registry, nodes, metrics: metrics);

        var answer = await subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None);

        Assert.Equal(Vectors, answer);
        Assert.Equal(2, nodes.Dispatches);
        Assert.Equal(2, nodes.Connections.Distinct().Count());
        Assert.Equal(2, nodes.JobIds.Distinct().Count());
        var snapshot = metrics.Snapshot(DateTimeOffset.UtcNow);
        Assert.Equal(1, snapshot.FailoversAttempted);
        Assert.Equal(1, snapshot.FailoversSucceeded);
    }

    [Fact]
    public async Task WithNoOtherNodeTheLossIsReportedAsItWas()
    {
        var registry = Fleet(maxConcurrency: null, "a");
        var nodes = new ScriptedNodes { LeavesFirst = true };
        var subject = Subject(registry, nodes);

        await Assert.ThrowsAsync<NodeDisconnectedException>(() =>
            subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None));

        Assert.Equal(1, nodes.Dispatches);
    }

    [Fact]
    public async Task ABackgroundEmbedDoesNotTakeTheLastFreePlace()
    {
        var registry = Fleet(maxConcurrency: 1, "a");
        var gate = new PriorityGate(
            registry,
            Options.Create(new PriorityOptions { Enabled = true, ReserveSlots = 1, BackgroundMaxWaitSeconds = 1 }),
            NullLogger<PriorityGate>.Instance);
        var nodes = new ScriptedNodes();
        var subject = Subject(registry, nodes, priority: gate);
        var client = new ResolvedClient("team-a", null);

        using (EmbeddingAttribution.Enter(client, PriorityClasses.Background))
        {
            var refused = await Assert.ThrowsAsync<EmbeddingUnavailableException>(() =>
                subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None));
            Assert.Contains("Priority:ReserveSlots", refused.Message);
        }

        Assert.Equal(0, nodes.Dispatches);

        // The same request at the class every other embed runs at is sent.
        using (EmbeddingAttribution.Enter(client, PriorityClasses.Normal))
        {
            await subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None);
        }

        Assert.Equal(1, nodes.Dispatches);
    }

    [Fact]
    public async Task AnEmbedCountsAsItsModelBeingServed()
    {
        var registry = Fleet(maxConcurrency: null, "a");
        var metrics = new Metrics();
        var subject = Subject(registry, new ScriptedNodes(), metrics: metrics);

        await subject.DispatchEmbedAsync("""{"model":"nomic","input":"x"}""", null, CancellationToken.None);

        Assert.NotNull(metrics.LastServedUtc("node-a", "nomic"));
    }

    // ---- harness ---------------------------------------------------------------------------

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static ResolvedClient Limited(ClientLimits? limits) => new("team-a", limits);

    private static Task<HubHost> Hub(ClientLimits? limits, CountingEmbeddings embeddings, IReadOnlyList<ModelInfo>? models = null)
    {
        var client = Limited(limits);
        return HubHost.StartAsync(
            "{}",
            models: models,
            configure: builder => builder.Services.AddSingleton<IEmbeddingDispatcher>(embeddings),
            map: app => app.Use(async (context, next) =>
            {
                context.Items[BearerApiKeyMiddleware.ClientItemKey] = client;
                await next();
            }));
    }

    private static NodeRegistry Fleet(int? maxConcurrency, params string[] ids)
    {
        var registry = new NodeRegistry();
        var now = DateTimeOffset.UtcNow;

        foreach (var id in ids)
        {
            registry.Upsert($"conn-{id}", new NodeRegistration($"node-{id}", $"node-{id}", "http://localhost:11434/", "3.128.0", null, maxConcurrency), now);
            registry.ReportModels($"conn-{id}", new NodeModels($"node-{id}", [new ModelInfo("nomic", null, null)], now), now);
        }

        return registry;
    }

    private static EmbeddingDispatcher Subject(
        NodeRegistry registry, ScriptedNodes nodes, QueueOptions? queue = null, PriorityGate? priority = null, Metrics? metrics = null)
    {
        var routing = Options.Create(new RouterOptions());
        return new EmbeddingDispatcher(
            new Router(registry, new ConversationAffinity(routing), new ThroughputTracker(), routing),
            nodes,
            Options.Create(new VectorStoreOptions { Enabled = true, DefaultEmbeddingModel = "nomic" }),
            TestUsage.Meter(),
            TestUsage.NoHttpContext(),
            NullLogger<EmbeddingDispatcher>.Instance,
            new RequestQueue(registry, Options.Create(queue ?? new QueueOptions()), NullLogger<RequestQueue>.Instance, priority),
            priority,
            metrics);
    }

    private sealed class CountingEmbeddings : IEmbeddingDispatcher
    {
        public int Calls { get; private set; }

        public Exception? Throw { get; set; }

        public Task<string> DispatchEmbedAsync(string rawJson, string? modelOverride, CancellationToken cancellationToken)
        {
            if (Throw is not null)
            {
                return Task.FromException<string>(Throw);
            }

            Calls++;
            return Task.FromResult(Vectors);
        }

        public Task<float[]> EmbedSingleAsync(string text, string? model, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    private sealed class ScriptedNodes : IDispatcher
    {
        public bool LeavesFirst { get; set; }

        public int Dispatches { get; private set; }

        public List<string> Connections { get; } = [];

        public List<Guid> JobIds { get; } = [];

        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            Dispatches++;
            Connections.Add(node.ConnectionId);
            JobIds.Add(job.JobId);

            return LeavesFirst && Dispatches == 1
                ? Task.FromException<InferenceResult>(new NodeDisconnectedException(node.ConnectionId))
                : Task.FromResult(InferenceResult.Succeeded(job.JobId, Vectors));
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new NotImplementedException();

        public bool Complete(InferenceResult result) => throw new NotImplementedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotImplementedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotImplementedException();
    }
}
