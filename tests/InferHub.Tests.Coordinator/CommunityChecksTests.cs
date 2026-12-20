using System.Security.Cryptography;
using System.Threading.Channels;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InferHub.Tests;

/// <summary>
/// Phase 178: what an answer earned waits for its check (D1); known-answer questions (D2) and second opinions from the operator's own
/// nodes (D3) are the checks; a failed one drops what waits, gives its payers their points back, and costs the account its turn (D4).
/// </summary>
public sealed class CommunityChecksTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-checks-" + Guid.NewGuid().ToString("N"));
    private readonly List<PointsBook> books = [];
    private readonly NodeRegistry registry = new();

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private CommunityOptions Options(bool spending = false, double share = 1, params CommunityKnownAnswer[] known) => new()
    {
        Enabled = true,
        DataDirectory = directory,
        Spending = new CommunitySpendingOptions { Enabled = spending },
        Checking = new CommunityCheckingOptions { Enabled = true, SecondOpinionShare = share, KnownAnswers = [.. known] }
    };

    private PointsBook Book(CommunityOptions options, TimeProvider? time = null)
    {
        var book = new PointsBook(Microsoft.Extensions.Options.Options.Create(options), time ?? TimeProvider.System, NullLogger<PointsBook>.Instance);
        books.Add(book);
        return book;
    }

    private RoutableNode Node(string connection, string? account, string model = "llama3")
    {
        var now = DateTimeOffset.UtcNow;
        registry.Upsert(connection, new NodeRegistration(connection, connection, "http://x/", "3.139.0",
            Community: account is null ? null : new NodeCommunity(account)), now);
        registry.ReportModels(connection, new NodeModels(connection, [new ModelInfo(model, "d", 1)], now), now);
        return new RoutableNode(connection, connection, connection);
    }

    private CommunityChecks Checks(PointsBook book, CommunityOptions options, IDispatcher referee, TimeProvider? time = null) =>
        new(book, registry, new ServiceCollection().AddSingleton(referee).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(options), time ?? TimeProvider.System, NullLogger<CommunityChecks>.Instance);

    // ------------------------------------------------------------------ D1: an earning waits

    [Fact]
    public void AnEarningWaitsForItsCheckBeforeItReachesTheBook()
    {
        var time = new ManualTime();
        var book = Book(Options(), time);
        var account = NewAccount();

        book.Earn(account, "llama3", "chat", 5_000, 10, 3);
        Assert.Equal((0L, 5_000L), (book.BalanceOf(account).PendingMicroPoints, book.BalanceOf(account).UncheckedMicroPoints));
        book.Mature();
        book.Write();
        Assert.Empty(book.Entries(0, 10));

        time.Advance(TimeSpan.FromMinutes(11));
        book.Mature();
        Assert.Equal((5_000L, 0L), (book.BalanceOf(account).PendingMicroPoints, book.BalanceOf(account).UncheckedMicroPoints));
        book.Write();
        var entry = Assert.Single(book.Entries(0, 10));
        Assert.Equal((PointsEntry.Earn, account, 5_000L), (entry.Type, entry.To, entry.MicroPoints));
    }

    [Fact]
    public async Task AGracefulStopPaysWhatStillWaits()
    {
        var book = Book(Options());
        var account = NewAccount();
        book.Earn(account, "llama3", "chat", 7_000, 10, 3);

        await book.StopAsync(CancellationToken.None);
        Assert.Equal(7_000, Assert.Single(book.Entries(0, 10)).MicroPoints);
    }

    // ------------------------------------------------------------------ D4: a failed check

    [Fact]
    public void AFailedCheckDropsWhatWaitsGivesThePayerItsPointsBackAndBenchesTheAccount()
    {
        var time = new ManualTime();
        var book = Book(Options(spending: true), time);
        var (payer, cheat, honest) = (NewAccount(), NewAccount(), NewAccount());
        book.Grant(payer, 1_000);

        var hold = book.Hold(payer, 600, out _);
        Assert.Equal(500, book.Settle(hold!.Value, 600, payer, "llama3", "chat", [(cheat, 500)], 10, 10));

        // What the answer cost is held, not spent, while it waits.
        Assert.Equal((500L, 500L), (book.BalanceOf(payer).HeldMicroPoints, book.BalanceOf(payer).AvailableMicroPoints));
        Assert.Equal(500, book.BalanceOf(cheat).UncheckedMicroPoints);

        Assert.Equal(500, book.Forfeit(cheat, "a known-answer question for llama3 was answered without what it expects"));
        Assert.Equal((0L, 1_000L), (book.BalanceOf(payer).HeldMicroPoints, book.BalanceOf(payer).AvailableMicroPoints));
        Assert.Equal(0, book.BalanceOf(cheat).UncheckedMicroPoints);
        Assert.Contains("known-answer", book.BenchOf(cheat)!.Reason);

        // Benched: an answer it still finishes earns nothing, and costs its payer nothing.
        hold = book.Hold(payer, 300, out _);
        Assert.Equal(0, book.Settle(hold!.Value, 300, payer, "llama3", "chat", [(cheat, 300)], 10, 10));
        Assert.Equal(1_000, book.BalanceOf(payer).AvailableMicroPoints);

        // Another account's answer is untouched; after the wait it is spent and earned, and the book still adds up.
        hold = book.Hold(payer, 300, out _);
        Assert.Equal(200, book.Settle(hold!.Value, 300, payer, "llama3", "chat", [(honest, 200)], 10, 10));
        time.Advance(TimeSpan.FromMinutes(11));
        book.Mature();
        book.Write();
        Assert.Equal(800, book.BalanceOf(payer).MicroPoints);
        Assert.Equal(200, book.BalanceOf(honest).MicroPoints);
        Assert.Equal(0, book.BalanceOf(AccountId.Clearing).MicroPoints);
        Assert.Equal(0, book.BalanceOf(cheat).MicroPoints);

        Assert.Single(book.Benches());
        time.Advance(TimeSpan.FromMinutes(60));
        Assert.Null(book.BenchOf(cheat));
        Assert.Empty(book.Benches());
    }

    [Fact]
    public void ABenchedAccountsNodeIsNotSentCommunityWork()
    {
        var account = NewAccount();
        Node("conn-s", account);
        registry.Benched = a => a == account;

        using (CommunityConsent.Enter(true))
        {
            Assert.Empty(registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
            registry.Benched = _ => false;
            Assert.Single(registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
        }
    }

    // ------------------------------------------------------------------ D2: known answers

    [Fact]
    public async Task AKnownAnswerMissedCostsTheAccountAndOneAnsweredDoesNot()
    {
        var (honest, cheat) = (NewAccount(), NewAccount());
        var options = Options(share: 0, known: new CommunityKnownAnswer { Model = "llama3", Prompt = "What is 6 times 7?", Expect = ["42", "forty-two"] });
        var book = Book(options);
        Node("conn-h", honest);
        Node("conn-c", cheat);
        Node("conn-o", null); // the operator's own: never asked a known-answer question
        var node = new ScriptedDispatcher(job => job.Node == "conn-h" ? "6 times 7 is **42**." : "It is 142, I think.");
        var checks = Checks(book, options, node);
        book.Earn(cheat, "llama3", "chat", 9_000, 10, 3);

        await checks.ProbeAsync(force: true, CancellationToken.None);

        Assert.Equal(new[] { "conn-c", "conn-h" }, node.Asked.Select(a => a.Node).Order());
        Assert.All(node.Asked, a => Assert.Contains("\"temperature\":0", a.Body));
        Assert.Equal((2L, 1L, 1L), (checks.Counts.Probes, checks.Counts.ProbesPassed, checks.Counts.ProbesFailed));
        Assert.Null(book.BenchOf(honest));
        Assert.NotNull(book.BenchOf(cheat));
        Assert.Equal(0, book.BalanceOf(cheat).UncheckedMicroPoints);

        // Not due again for a while, and never with the bench: a node that lost its turn is not asked either.
        registry.Benched = a => book.BenchOf(a) is not null;
        await checks.ProbeAsync(force: true, CancellationToken.None);
        Assert.Equal(3, node.Asked.Count);
        Assert.Equal("conn-h", node.Asked[^1].Node);
    }

    // ------------------------------------------------------------------ D3: second opinions

    [Fact]
    public async Task ASecondOpinionThatDisagreesCostsTheAccountAndOneThatAgreesDoesNot()
    {
        var account = NewAccount();
        var options = Options();
        var book = Book(options);
        var stranger = Node("conn-s", account);
        Node("conn-o", null);
        var referee = new ScriptedDispatcher(_ => "Short blue light is scattered most by the air.");
        var checks = Checks(book, options, referee);
        var dispatcher = new Dispatcher(new RecordingHubContext(), registry, new Metrics(), new ThroughputTracker(),
            Microsoft.Extensions.Options.Options.Create(new DispatcherOptions { TimeoutSeconds = 30 }), NullLogger<Dispatcher>.Instance, null,
            new CommunityMeter(book, registry, Microsoft.Extensions.Options.Options.Create(options), null, checks));

        async Task Answer(string content)
        {
            var job = new InferenceJob(Guid.NewGuid(), "chat",
                """{"model":"llama3","messages":[{"role":"user","content":"why is the sky blue?"}],"options":{"temperature":0}}""");

            using (CommunityConsent.Enter(true))
            {
                var task = dispatcher.DispatchAsync(stranger, job, CancellationToken.None);
                dispatcher.Complete(new InferenceResult(job.JobId, true,
                    $$"""{"message":{"role":"assistant","content":"{{content}}"},"done":true,"prompt_eval_count":10,"eval_count":9}""", null));
                await task;
            }
        }

        await Answer("Short blue light is scattered most by air.");
        await WaitFor(() => checks.Counts.Agreed == 1);
        Assert.Equal("conn-o", Assert.Single(referee.Asked).Node);
        Assert.Contains("\"stream\":false", referee.Asked[0].Body);
        Assert.True(book.BalanceOf(account).UncheckedMicroPoints > 0);
        Assert.Null(book.BenchOf(account));

        await Answer("lorem ipsum dolor sit amet");
        // The count moves a moment before the book does; the bench is what the rest of this reads.
        await WaitFor(() => checks.Counts.Disagreed == 1 && book.BenchOf(account) is not null);
        Assert.Equal(0, book.BalanceOf(account).UncheckedMicroPoints);
        Assert.Contains("second opinion on llama3 (chat)", book.BenchOf(account)!.Reason);
    }

    [Fact]
    public async Task ASecondOpinionIsAskedOnlyOfTheOperatorsNodesAndOnlyWhereTwoHonestAnswersAgree()
    {
        var options = Options();
        var book = Book(options);
        Node("conn-s", NewAccount());
        var referee = new ScriptedDispatcher(_ => "x");
        var checks = Checks(book, options, referee);

        // Nobody but a stranger holds the model: no opinion, and nothing is held against the stranger.
        await checks.AskAgainAsync(new SecondOpinion("chat", "llama3", """{"model":"llama3"}""", "x", "conn-s", ["a"]), CancellationToken.None);
        Assert.Empty(referee.Asked);
        Assert.Equal(1, checks.Counts.NoOpinion);

        Assert.True(checks.Chooses("embed", """{"model":"m","input":"x"}"""));
        Assert.True(checks.Chooses("chat", """{"model":"m","options":{"temperature":0}}"""));
        Assert.True(checks.Chooses("chat", """{"model":"m","temperature":0.0}"""));
        Assert.False(checks.Chooses("chat", """{"model":"m"}"""));
        Assert.False(checks.Chooses("chat", """{"model":"m","options":{"temperature":0.7}}"""));
    }

    [Fact]
    public void AnswersAreComparedByWhatTheySaid()
    {
        Assert.Equal(1, CommunityChecks.Overlap("The sky is blue.", "the SKY is blue"));
        Assert.True(CommunityChecks.Overlap("The sky is blue because of scattering", "The sky is blue since light scatters") > 0.5);
        Assert.True(CommunityChecks.Overlap("The sky is blue because of scattering", "lorem ipsum dolor sit amet") < 0.1);
        Assert.Equal(0, CommunityChecks.Overlap("something", ""));

        var same = """{"embeddings":[[0.1,0.2,0.3],[1,0,0]]}""";
        Assert.Equal(1, CommunityChecks.Agreement("embed", same, same)!.Value, 6);
        Assert.True(CommunityChecks.Agreement("embed", """{"embeddings":[[0.1,0.2,0.3],[0,1,0]]}""", same) < 0.1);
        Assert.Equal(0, CommunityChecks.Agreement("embed", """{"embeddings":[[0.1,0.2,0.3]]}""", same));
        Assert.Equal(0, CommunityChecks.Agreement("embed", "garbage", same));
        Assert.Equal(1, CommunityChecks.Agreement("embed", """{"embedding":[3,4]}""", """{"embedding":[6,8]}""")!.Value, 6);
        Assert.Null(CommunityChecks.Agreement("embed", same, "not json"));

        Assert.Equal("ok ", CommunityChecks.AnswerText("""{"message":{"content":"ok","thinking":"hmm"}}""", withThinking: false));
        Assert.Contains("hmm", CommunityChecks.AnswerText("""{"message":{"content":"ok","thinking":"hmm"}}""", withThinking: true));
        Assert.Equal("""{"model":"m","stream":false}""", CommunityChecks.Blocking("chat", """{"model":"m","stream":true}"""));
    }

    [Fact]
    public void TheSettingsAreCheckedAtStartup()
    {
        string? Failure(CommunityOptions options) =>
            new CommunityOptionsValidator(new ConfigurationBuilder().Build()).Validate(null, options).FailureMessage;

        Assert.Null(Failure(Options()));
        Assert.Contains("needs Community:Enabled", Failure(new CommunityOptions { Checking = new CommunityCheckingOptions { Enabled = true } }));
        Assert.Contains("checks nothing", Failure(Options(share: 0)));
        Assert.Contains("SecondOpinionShare", Failure(Options(share: 1.5)));
        Assert.Contains("KnownAnswers", Failure(Options(share: 0, known: new CommunityKnownAnswer { Model = "llama3", Prompt = "2+2?" })));

        var options = Options();
        options.Checking.UncheckedMinutes = 0;
        Assert.Contains("UncheckedMinutes", Failure(options));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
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

    /// <summary>A node that answers what the test says, and remembers who was asked what.</summary>
    private sealed class ScriptedDispatcher(Func<(string Node, string Body), string> answer) : IDispatcher
    {
        public List<(string Node, string Body)> Asked { get; } = [];

        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            var asked = (node.ConnectionId, job.RequestJson);

            lock (Asked)
            {
                Asked.Add(asked);
            }

            var content = System.Text.Json.JsonSerializer.Serialize(answer(asked));
            return Task.FromResult(new InferenceResult(job.JobId, true, $$"""{"message":{"role":"assistant","content":{{content}}},"done":true}""", null));
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public bool Complete(InferenceResult result) => throw new NotSupportedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotSupportedException();

        public void FailForConnection(string connectionId, Exception? error = null) => throw new NotSupportedException();
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
