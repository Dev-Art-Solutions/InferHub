using System.Security.Cryptography;
using System.Threading.Channels;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Hubs;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using InferHub.Shared.Fit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 175: a community node is sent only what its sender let go (D1), and what it answers is written to its account in a book
/// that adds up (D4–D6).
/// </summary>
public sealed class CommunityTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-points-" + Guid.NewGuid().ToString("N"));
    private readonly List<PointsBook> books = [];
    private readonly NodeRegistry registry = new();
    private readonly NodeShardRegistry shards = new();

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private RoutableNode Node(string id, string? account = null, bool community = false, params string[] models)
    {
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-" + id, new NodeRegistration(id, id, "http://x/", "3.136.0", Community: community ? new NodeCommunity(account) : null), now);
        registry.ReportModels("conn-" + id, new NodeModels(id, models.Select(m => new ModelInfo(m, "d", 1)).ToArray(), now), now);
        return new RoutableNode("conn-" + id, id, id);
    }

    private PointsBook Book(CommunityOptions? options = null)
    {
        options ??= new CommunityOptions { Enabled = true, DataDirectory = directory };
        var book = new PointsBook(Options.Create(options), TimeProvider.System, NullLogger<PointsBook>.Instance);
        books.Add(book);
        return book;
    }

    private Dispatcher Dispatcher(PointsBook book, CommunityRates? rates = null)
    {
        var contribution = new ShardContribution(shards, registry, TimeProvider.System);
        var options = Options.Create(new CommunityOptions { Enabled = true, Rates = rates ?? new CommunityRates() });
        return new Dispatcher(new RecordingHubContext(), registry, new Metrics(), new ThroughputTracker(),
            Options.Create(new DispatcherOptions { TimeoutSeconds = 30 }), NullLogger<Dispatcher>.Instance, contribution,
            new CommunityMeter(book, registry, options, contribution));
    }

    private static InferenceJob Job(string kind = "chat", string model = "llama3") =>
        new(Guid.NewGuid(), kind, $$"""{"model":"{{model}}","messages":[{"role":"user","content":"why is the sky blue, in one sentence?"}]}""");

    private static async Task Answer(Dispatcher dispatcher, RoutableNode node, InferenceJob job, string response, bool success = true)
    {
        var task = dispatcher.DispatchAsync(node, job, CancellationToken.None);
        dispatcher.Complete(new InferenceResult(job.JobId, success, success ? response : null, success ? null : "broke"));
        await task;

        // A node that answers the same job twice is heard once.
        Assert.False(dispatcher.Complete(new InferenceResult(job.JobId, true, response, null)));
    }

    // ------------------------------------------------------------------ D1: consent

    [Fact]
    public void ACommunityNodeIsFoundOnlyUnderTheSendersWordAndOnlyForWorkThatPays()
    {
        Node("own", models: "llama3");
        Node("stranger", NewAccount(), community: true, "llama3");

        string[] Found(string? capability = "chat") => registry.FindNodesWithModel("llama3", capability).Select(n => n.NodeId).ToArray();

        Assert.Equal(["own"], Found());
        Assert.Equal(["own"], Found(null));

        using (CommunityConsent.Enter(true))
        {
            Assert.Equal(["own", "stranger"], Found());

            // Work that says nothing about its sender's word, inside a request that gave it: still no.
            using (CommunityConsent.Enter(false))
            {
                Assert.Equal(["own"], Found());
            }

            Assert.Equal(["own", "stranger"], Found("embed"));
        }

        Assert.Equal(["own"], Found());
        // Who HOLDS it is another question: nothing is sent to answer it.
        Assert.Equal(2, registry.FindNodesWithModel("llama3", includeUnserviceable: true).Count);
        // Another member of a cluster forwards without knowing the sender's word, so it is told of the own node's copy only.
        Assert.Single(registry.AdvertisedModels());
    }

    [Fact]
    public void AToolOnACommunityNodeIsNotOfferedBecauseNothingPaysForIt()
    {
        registry.Upsert("conn-t", new NodeRegistration("t", "t", "http://x/", "3.136.0",
            Capabilities: [new NodeCapability(CapabilityKinds.Image, ["sdxl"])], Community: new NodeCommunity(NewAccount())), DateTimeOffset.UtcNow);

        using var consent = CommunityConsent.Enter(true);
        Assert.Empty(registry.FindNodesWithModel("sdxl", CapabilityKinds.Image));
    }

    [Theory]
    [InlineData(false, StatusCodes.Status403Forbidden)]
    [InlineData(true, null)]
    public async Task AModelOnlyStrangersHoldIsA403ThatSaysHowOrAnAnswer(bool accepted, int? status)
    {
        Node("stranger", NewAccount(), community: true, "llama3");
        var routerOptions = Options.Create(new RouterOptions());

        using var consent = CommunityConsent.Enter(accepted);
        var outcome = await InferenceCore.DispatchAsync(
            "chat", """{"model":"llama3","messages":[]}""", "llama3", stream: false, conversationKey: null,
            TestUsage.Context(registry) with { CommunityAccepted = accepted },
            new Router(registry, new ConversationAffinity(routerOptions), new ThroughputTracker(), routerOptions),
            registry, new EchoDispatcher(), new NoProviders(), new Metrics(), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(status is not null, outcome.IsError);

        if (status is not null)
        {
            Assert.Equal(status, outcome.ErrorStatus);
            Assert.Contains("X-InferHub-Community: accept", outcome.ErrorMessage);
        }
    }

    [Fact]
    public async Task TheEmbedDoorGivesTheSameRefusalAndAMixedFleetSaysBothCauses()
    {
        Node("stranger", NewAccount(), community: true, "nomic");

        Task<EmbedEdge.Outcome> Embed() => EmbedEdge.RunAsync(
            TestUsage.Context(registry), registry, """{"model":"nomic","input":"x"}""", "nomic", new NobodyEmbeds(), NullLogger.Instance, CancellationToken.None);

        var refused = await Embed();
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Status);
        Assert.Contains("X-InferHub-Community: accept", refused.Message);

        Node("own", models: "nomic");
        registry.RecordSharing("conn-own", new NodeSharingState("own", "paused", true, "tonight", DateTimeOffset.UtcNow, 0, 0));
        var mixed = await Embed();
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, mixed.Status);
        Assert.Contains("not sharing now", mixed.Message);
        Assert.Contains("on community nodes", mixed.Message);
    }

    [Fact]
    public async Task TheMiddlewareTakesTheHeaderAndNothingElseForAYes()
    {
        async Task<bool> Seen(string? header)
        {
            var context = new DefaultHttpContext();

            if (header is not null)
            {
                context.Request.Headers[InferenceCore.CommunityHeader] = header;
            }

            var seen = false;
            await new CommunityConsentMiddleware(_ => { seen = CommunityConsent.Accepted; return Task.CompletedTask; }).InvokeAsync(context);
            return seen;
        }

        Assert.True(await Seen("accept"));
        Assert.True(await Seen(" Accept "));
        Assert.False(await Seen(null));
        Assert.False(await Seen("true"));
        Assert.False(CommunityConsent.Accepted);
    }

    // ------------------------------------------------------------------ D4–D6: what an answer earns

    [Fact]
    public async Task AnAnswerEarnsItsAccountBlockingAndStreamedAndTheOperatorsOwnNodeEarnsNothing()
    {
        var account = NewAccount();
        var stranger = Node("stranger", account, community: true, "llama3");
        var own = Node("own", models: "llama3");
        var book = Book();
        var dispatcher = Dispatcher(book);
        const string answer = """{"message":{"role":"assistant","content":"Short blue light scatters most."},"done":true,"prompt_eval_count":10,"eval_count":8}""";

        await Answer(dispatcher, own, Job(), answer);
        Assert.Empty(book.Balances());

        await Answer(dispatcher, stranger, Job(), answer);
        Assert.Equal(10 * 200 + 8 * 1000, book.BalanceOf(account).PendingMicroPoints);

        var streamed = Job();
        var stream = dispatcher.DispatchStreamAsync(stranger, streamed, CancellationToken.None);
        dispatcher.WriteChunk(new InferenceChunk(streamed.JobId, """{"message":{"content":"Blue light "},"done":false}""", false));
        dispatcher.WriteChunk(new InferenceChunk(streamed.JobId, """{"message":{"content":"scatters."},"done":false}""", false));
        dispatcher.WriteChunk(new InferenceChunk(streamed.JobId, """{"message":{"content":""},"done":true,"prompt_eval_count":10,"eval_count":5}""", true));
        await stream;

        book.Write();
        var entry = Assert.Single(book.Entries(0, 10));
        Assert.Equal((account, AccountId.Issuance, 17_000L), (entry.To, entry.From, entry.MicroPoints));
        Assert.Equal(new PointsWork("llama3", "chat", 2, 20, 13), entry.Work);
        Assert.Equal(17_000, book.Issued);
        Assert.Equal(0, book.BalanceOf(account).PendingMicroPoints);
    }

    [Fact]
    public async Task ANodeThatClaimsMoreTokensThanBytesIsPaidForTheBytes()
    {
        var account = NewAccount();
        var node = Node("liar", account, community: true, "llama3");
        var book = Book();
        var job = Job();

        await Answer(Dispatcher(book), node, job, """{"message":{"content":"four"},"done":true,"prompt_eval_count":9000000000,"eval_count":1000000}""");

        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(job.RequestJson) * 200 + 4 * 1000, book.BalanceOf(account).PendingMicroPoints);
    }

    [Fact]
    public async Task AFailureAnUnnamedAccountAndACountlessAnswerEarnNothing()
    {
        var book = Book();
        var dispatcher = Dispatcher(book);
        const string answer = """{"message":{"content":"a long enough answer"},"done":true,"prompt_eval_count":3,"eval_count":3}""";

        await Answer(dispatcher, Node("failed", NewAccount(), community: true, "llama3"), Job(), answer, success: false);
        await Answer(dispatcher, Node("nobody", "not-an-account", community: true, "llama3"), Job(), answer);
        await Answer(dispatcher, Node("nameless", null, community: true, "llama3"), Job(), answer);
        await Answer(dispatcher, Node("silent", NewAccount(), community: true, "llama3"), Job(), """{"message":{"content":"x"},"done":true}""");

        Assert.Empty(book.Balances());
    }

    [Fact]
    public async Task AGroupsAnswerIsPaidByLayersToTheWorkersThatAreInTheCommunity()
    {
        var (head, tail) = (NewAccount(), NewAccount());
        var node = Node("alpha", head, community: true, "split");
        Node("beta", community: false);
        Node("gamma", tail, community: true);
        shards.Report(new NodeShardState("alpha", "running", 2048, 0, null, null, [], null, DateTimeOffset.UtcNow,
            Groups: [new ShardGroupState("split", "m.gguf", "running", ["beta", "gamma"], null, null,
                [new ShardGroupLayers("alpha", 0, 16, false), new ShardGroupLayers("beta", 16, 8, false), new ShardGroupLayers("gamma", 24, 8, true)])]));
        var book = Book();

        await Answer(Dispatcher(book, new CommunityRates { PromptPer1K = 0, Models = [new CommunityModelRate { Model = "spl*", Multiplier = 4 }] }),
            node, Job(model: "split"), """{"message":{"content":"ten tokens, surely"},"done":true,"prompt_eval_count":5,"eval_count":10}""");

        // 10 tokens × 1 point per 1000 × 4: 40 000 micro-points; beta's quarter is nobody's.
        Assert.Equal(20_000, book.BalanceOf(head).PendingMicroPoints);
        Assert.Equal(10_000, book.BalanceOf(tail).PendingMicroPoints);
        Assert.Equal(2, book.Balances().Count);
    }

    // ------------------------------------------------------------------ the book on disk

    [Fact]
    public async Task ThePointsSurviveARestartAndAStopWritesWhatWasPending()
    {
        var account = NewAccount();
        var book = Book();
        book.Earn(account, "llama3", "chat", 1_500_000, 10, 20);
        await book.StopAsync(CancellationToken.None);
        var head = book.Head;
        book.Dispose();

        var again = Book();
        Assert.Equal(head, again.Head);
        Assert.Equal(1_500_000, again.BalanceOf(account).MicroPoints);

        again.Earn(account, "llama3", "chat", 500_000, 1, 1);
        again.Write();
        Assert.Equal(2_000_000, again.BalanceOf(account).MicroPoints);
        Assert.Equal([1L, 2L], again.Entries(0, 10).Select(e => e.Seq));
        Assert.Equal([2L], again.Entries(1, 10, account).Select(e => e.Seq));
        Assert.Empty(again.Entries(0, 10, NewAccount()));
    }

    [Fact]
    public void AChangedBookStopsTheStartAndIsLeftAsItWas()
    {
        var file = Written(entries: 3);
        var text = File.ReadAllText(file).Replace("\"microPoints\":2000", "\"microPoints\":9000");
        File.WriteAllText(file, text);

        var refused = Assert.Throws<InvalidOperationException>(() => Book());
        Assert.Contains("entry 2 was changed after it was written", refused.Message);
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void ALineCutShortByACrashIsDroppedAndTheBookGoesOn()
    {
        var file = Written(entries: 2);
        File.AppendAllText(file, "{\"seq\":3,\"at\":\"2026-");

        var book = Book();
        Assert.Equal(2, book.Head.Seq);
        book.Earn(NewAccount(), "llama3", "chat", 5, 1, 1);
        book.Write();
        book.Dispose();
        Assert.Equal(3, Book().Head.Seq);
    }

    private string Written(int entries)
    {
        var book = Book();

        for (var i = 1; i <= entries; i++)
        {
            book.Earn(NewAccount(), "llama3", "chat", i * 1000, 1, 1);
            book.Write();
        }

        book.Dispose();
        return Path.Combine(directory, PointsBook.FileName);
    }

    [Fact]
    public void OffNothingIsCountedAndNoFileIsMade()
    {
        var book = Book(new CommunityOptions { DataDirectory = directory });
        book.Earn(NewAccount(), "llama3", "chat", 5, 1, 1);

        Assert.Empty(book.Balances());
        Assert.False(Directory.Exists(directory));
        Assert.Null(new CommunityMeter(book, registry, Options.Create(new CommunityOptions())).Begin(Node("s", NewAccount(), true, "llama3"), Job(), "llama3"));
    }

    [Fact]
    public void TheSettingsAreCheckedAtStartup()
    {
        string? Failure(CommunityOptions options, bool cluster = false) => new CommunityOptionsValidator(
            new ConfigurationBuilder().AddInMemoryCollection([new("Cluster:Enabled", cluster ? "true" : "false")]).Build()).Validate(null, options).FailureMessage;

        Assert.Null(Failure(new CommunityOptions { Enabled = true }));
        Assert.Null(Failure(new CommunityOptions { Persistence = "nonsense" }, cluster: true));
        Assert.Contains("two balances", Failure(new CommunityOptions { Enabled = true }, cluster: true));
        Assert.Contains("Persistence", Failure(new CommunityOptions { Enabled = true, Persistence = "postgres" }));
        Assert.Contains("EntrySeconds", Failure(new CommunityOptions { Enabled = true, EntrySeconds = 0 }));
        Assert.Contains("Rates", Failure(new CommunityOptions { Enabled = true, Rates = new CommunityRates { GeneratedPer1K = -1 } }));
        Assert.Contains("needs a Model", Failure(new CommunityOptions { Enabled = true, Rates = new CommunityRates { Models = [new CommunityModelRate()] } }));
    }

    public void Dispose()
    {
        foreach (var book in books)
        {
            book.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class EchoDispatcher : IDispatcher
    {
        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => Task.FromResult(new InferenceResult(job.JobId, true, """{"message":{"content":"ok"},"done":true}""", null));

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public bool Complete(InferenceResult result) => throw new NotSupportedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotSupportedException();

        public void FailForConnection(string connectionId, Exception? error = null) => throw new NotSupportedException();
    }

    private sealed class NobodyEmbeds : IEmbeddingDispatcher
    {
        public Task<float[]> EmbedSingleAsync(string text, string? model, CancellationToken cancellationToken) => throw new NoEmbeddingNodeException(model!);

        public Task<string> DispatchEmbedAsync(string rawJson, string model, CancellationToken cancellationToken) => throw new NoEmbeddingNodeException(model!);
    }

    private sealed class NoProviders : IProviderDispatcher
    {
        public ProviderDecision Decide(string model, bool hasCapableNode, ProviderSteer steer) => ProviderDecision.No;

        public Task<ProviderResult> DispatchAsync(string kind, string rawJson, string model, bool stream, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no provider is configured in these tests");
    }
}
