using System.Security.Cryptography;
using System.Threading.Channels;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 177: a request pays for community work from the account of the key that signed its token (D1); it holds first and pays
/// after (D2); points appear only by a grant (D3); and the book pairs no payer with a node (D4).
/// </summary>
public sealed class CommunitySpendingTests : IDisposable
{
    private const string Answer = """{"message":{"role":"assistant","content":"Short blue light scatters most."},"done":true,"prompt_eval_count":10,"eval_count":8}""";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-spending-" + Guid.NewGuid().ToString("N"));
    private readonly List<PointsBook> books = [];
    private readonly NodeRegistry registry = new();

    private static (ECDsa Key, string Account) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo()));
    }

    private CommunityOptions Options(bool spending = true, int generatedHeld = 2048) => new()
    {
        Enabled = true,
        DataDirectory = directory,
        Spending = new CommunitySpendingOptions { Enabled = spending, GeneratedTokensHeld = generatedHeld }
    };

    private PointsBook Book(CommunityOptions? options = null, TimeProvider? time = null)
    {
        var book = new PointsBook(Microsoft.Extensions.Options.Options.Create(options ?? Options()), time ?? TimeProvider.System, NullLogger<PointsBook>.Instance);
        books.Add(book);
        return book;
    }

    private RoutableNode Stranger(string account)
    {
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-s", new NodeRegistration("s", "s", "http://x/", "3.138.0", Community: new NodeCommunity(account)), now);
        registry.ReportModels("conn-s", new NodeModels("s", [new ModelInfo("llama3", "d", 1)], now), now);
        return new RoutableNode("conn-s", "s", "s");
    }

    private Dispatcher Dispatcher(PointsBook book, CommunityOptions options) =>
        new(new RecordingHubContext(), registry, new Metrics(), new ThroughputTracker(),
            Microsoft.Extensions.Options.Options.Create(new DispatcherOptions { TimeoutSeconds = 30 }), NullLogger<Dispatcher>.Instance, null,
            new CommunityMeter(book, registry, Microsoft.Extensions.Options.Options.Create(options)));

    private static InferenceJob Job(string extra = "") =>
        new(Guid.NewGuid(), "chat", $$"""{"model":"llama3",{{extra}}"messages":[{"role":"user","content":"why is the sky blue?"}]}""");

    // ------------------------------------------------------------------ D1: the token

    [Fact]
    public void ATokenProvesItsKeyNamesOneCoordinatorAndExpires()
    {
        var (key, account) = NewKey();
        using var held = key;
        var now = DateTimeOffset.UtcNow;
        var text = PointsToken.Create(key, "hub-a", now.AddHours(1));

        var token = PointsToken.Read(text, out var problem);
        Assert.NotNull(token);
        Assert.Equal("", problem);
        Assert.Equal(account, token.Account);
        Assert.Null(token.Problem("hub-a", now, TimeSpan.FromDays(30)));
        Assert.Contains("another coordinator", token.Problem("hub-b", now, TimeSpan.FromDays(30)));
        Assert.Contains("expired", token.Problem("hub-a", now.AddHours(2), TimeSpan.FromDays(30)));
        Assert.Contains("longer than", token.Problem("hub-a", now, TimeSpan.FromMinutes(30)));

        // A later expiry written in by hand is not what the key signed.
        var parts = text.Split('.');
        parts[3] = (long.Parse(parts[3]) + 86_400).ToString();
        Assert.Null(PointsToken.Read(string.Join('.', parts), out problem));
        Assert.Contains("signature", problem);

        // Somebody else's key under the same account cannot sign for it.
        var (other, _) = NewKey();
        using var otherHeld = other;
        parts = text.Split('.');
        parts[4] = PointsToken.Create(other, "hub-a", now.AddHours(1)).Split('.')[4];
        Assert.Null(PointsToken.Read(string.Join('.', parts), out _));

        Assert.Null(PointsToken.Read("Bearer abc", out problem));
        Assert.Contains("not a points token", problem);
        Assert.Null(PointsToken.Read(null, out _));
    }

    [Fact]
    public async Task TheMiddlewareProvesThePayerRefusesABadTokenAndSaysWhenAYesIsUnpaid()
    {
        var book = Book();
        var services = new ServiceCollection().AddSingleton(book).BuildServiceProvider();
        var (key, account) = NewKey();
        using var held = key;

        async Task<(int Status, CommunityConsent.Word? Word, int Refusal)> Send(string? token, bool accept = true)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Response.Body = new MemoryStream();

            if (accept)
            {
                context.Request.Headers[InferenceCore.CommunityHeader] = "accept";
            }

            if (token is not null)
            {
                context.Request.Headers[CommunityConsent.PointsHeader] = token;
            }

            CommunityConsent.Word? seen = null;
            var refusal = 0;
            await new CommunityConsentMiddleware(_ =>
            {
                seen = new CommunityConsent.Word(CommunityConsent.Accepted, CommunityConsent.Payer);
                refusal = CommunityConsent.RefusalStatus;
                return Task.CompletedTask;
            }).InvokeAsync(context);
            return (context.Response.StatusCode, seen, refusal);
        }

        var paid = await Send(PointsToken.Create(key, book.Fingerprint!, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal((true, account), (paid.Word!.Accepted, paid.Word.Payer));

        var unpaid = await Send(null);
        Assert.False(unpaid.Word!.Accepted);
        Assert.Equal(StatusCodes.Status402PaymentRequired, unpaid.Refusal);

        Assert.Equal(StatusCodes.Status403Forbidden, (await Send(null, accept: false)).Refusal);

        var elsewhere = await Send(PointsToken.Create(key, "another-hub", DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(StatusCodes.Status401Unauthorized, elsewhere.Status);
        Assert.Null(elsewhere.Word);

        Assert.Equal(StatusCodes.Status401Unauthorized, (await Send(PointsToken.Create(key, book.Fingerprint!, DateTimeOffset.UtcNow.AddDays(90)))).Status);

        // The account alone, with no yes, is still no.
        var noYes = await Send(PointsToken.Create(key, book.Fingerprint!, DateTimeOffset.UtcNow.AddHours(1)), accept: false);
        Assert.Equal((false, account), (noYes.Word!.Accepted, noYes.Word.Payer));
    }

    [Fact]
    public async Task WhereNothingIsChargedATokenIsNotReadAndTheYesIsEnough()
    {
        var book = Book(Options(spending: false));
        var services = new ServiceCollection().AddSingleton(book).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers[InferenceCore.CommunityHeader] = "accept";
        context.Request.Headers[CommunityConsent.PointsHeader] = "not a token at all";
        var seen = false;

        await new CommunityConsentMiddleware(_ => { seen = CommunityConsent.Accepted && CommunityConsent.Payer is null; return Task.CompletedTask; }).InvokeAsync(context);

        Assert.True(seen);
        Assert.Equal(200, context.Response.StatusCode);
    }

    // ------------------------------------------------------------------ D2–D4: hold, pay, the book

    [Fact]
    public async Task ARequestHoldsFirstPaysAfterAndTheBookPairsNoPayerWithANode()
    {
        var options = Options();
        var book = Book(options);
        var (payerKey, payer) = NewKey();
        var (earnerKey, earner) = NewKey();
        using var payerHeld = payerKey;
        using var earnerHeld = earnerKey;
        var node = Stranger(earner);
        var dispatcher = Dispatcher(book, options);

        book.Grant(payer, 5 * PointsChain.MicroPerPoint);

        using (CommunityConsent.Enter(true, payer))
        {
            var job = Job("""
                "options":{"num_predict":100},
                """);
            var task = dispatcher.DispatchAsync(node, job, CancellationToken.None);

            // Held: the request's bytes as prompt and the 100 tokens it asked for, at 0.2 and 1 point per thousand.
            var held = (job.RequestJson.Length * 200L) + (100 * 1000L);
            Assert.Equal(held, book.BalanceOf(payer).HeldMicroPoints);
            Assert.Equal(5 * PointsChain.MicroPerPoint - held, book.BalanceOf(payer).AvailableMicroPoints);

            dispatcher.Complete(new InferenceResult(job.JobId, true, Answer, null));
            await task;
        }

        Assert.Equal(0, book.HeldMicroPoints);
        Assert.Equal(10 * 200 + 8 * 1000, book.BalanceOf(earner).PendingMicroPoints);
        Assert.Equal(-(10 * 200 + 8 * 1000), book.BalanceOf(payer).PendingMicroPoints);

        book.Write();
        var entries = book.Entries(0, 10);
        Assert.Equal([PointsEntry.Grant, PointsEntry.Spend, PointsEntry.Earn], entries.Select(e => e.Type));
        Assert.Equal((payer, AccountId.Clearing, 10_000L), (entries[1].From, entries[1].To, entries[1].MicroPoints));
        Assert.Null(entries[1].Work);
        Assert.Equal((AccountId.Clearing, earner, 10_000L), (entries[2].From, entries[2].To, entries[2].MicroPoints));

        Assert.Equal(5 * PointsChain.MicroPerPoint - 10_000, book.BalanceOf(payer).MicroPoints);
        Assert.Equal(10_000, book.BalanceOf(earner).MicroPoints);
        Assert.Equal(5 * PointsChain.MicroPerPoint, book.Issued);
        Assert.DoesNotContain(book.Balances(), b => b.Account is AccountId.Clearing or AccountId.Issuance);

        // It reopens: grants, spends and earnings are one chain that adds up.
        book.Dispose();
        books.Remove(book);
        var reopened = Book(options);
        Assert.Equal(10_000, reopened.BalanceOf(earner).MicroPoints);
        Assert.Equal(3, reopened.Head.Seq);
    }

    [Fact]
    public async Task AFailedAnswerReleasesTheHoldAndPaysNothing()
    {
        var options = Options();
        var book = Book(options);
        var (key, payer) = NewKey();
        using var held = key;
        var node = Stranger(NewKey().Account);
        var dispatcher = Dispatcher(book, options);
        book.Grant(payer, PointsChain.MicroPerPoint * 3);

        using (CommunityConsent.Enter(true, payer))
        {
            var job = Job();
            var task = dispatcher.DispatchAsync(node, job, CancellationToken.None);
            Assert.True(book.HeldMicroPoints > 0);
            dispatcher.Complete(new InferenceResult(job.JobId, false, null, "broke"));
            await task;

            // A stream whose node left before it ended.
            var stream = dispatcher.DispatchStreamAsync(node, Job(), CancellationToken.None);
            Assert.True(book.HeldMicroPoints > 0);
            dispatcher.FailForConnection("conn-s", null);
            await Assert.ThrowsAsync<NodeDisconnectedException>(() => stream);
        }

        Assert.Equal(0, book.HeldMicroPoints);
        book.Write();
        Assert.Equal(PointsEntry.Grant, Assert.Single(book.Entries(0, 10)).Type);
    }

    [Fact]
    public async Task ARequestThatCannotHoldIsRefusedBeforeItIsSentAndOneWithoutAPayerIsNeverSentFree()
    {
        var options = Options(generatedHeld: 4096);
        var book = Book(options);
        var (key, payer) = NewKey();
        using var held = key;
        var node = Stranger(NewKey().Account);
        var dispatcher = Dispatcher(book, options);

        // 4096 generated tokens hold more than 4 points: one point is not enough, and asking for fewer is.
        book.Grant(payer, PointsChain.MicroPerPoint);

        using (CommunityConsent.Enter(true, payer))
        {
            var refused = await Assert.ThrowsAsync<PointsShortException>(() => dispatcher.DispatchAsync(node, Job(), CancellationToken.None));
            Assert.Contains("1 points to spend", refused.Message.Replace("1.000000", "1"));
            Assert.Contains("max_tokens", refused.Message);
            await Assert.ThrowsAsync<PointsShortException>(() => dispatcher.DispatchStreamAsync(node, Job(), CancellationToken.None));
            Assert.Equal(0, registry.Snapshot(DateTimeOffset.UtcNow).Single().InFlight);

            var small = Job(""" "max_tokens":50, """);
            var task = dispatcher.DispatchAsync(node, small, CancellationToken.None);
            dispatcher.Complete(new InferenceResult(small.JobId, true, Answer, null));
            Assert.True((await task).Success);
        }

        using (CommunityConsent.Enter(true))
        {
            await Assert.ThrowsAsync<PointsShortException>(() => dispatcher.DispatchAsync(node, Job(), CancellationToken.None));
        }
    }

    [Fact]
    public void AnAnswerThatCostMoreThanWasHeldPaysWhatWasHeldAndALapsedHoldGivesItsPointsBack()
    {
        var time = new ManualTime();
        var book = Book(time: time);
        var payer = NewKey().Account;
        var (a, b) = (NewKey().Account, NewKey().Account);
        book.Grant(payer, 1000);

        var hold = book.Hold(payer, 600, out var available);
        Assert.Equal(1000, available);
        Assert.Null(book.Hold(payer, 500, out available));
        Assert.Equal(400, available);

        // Two workers who earned 600 and 300 share the 600 that was held, in the same proportion.
        Assert.Equal(600, book.Settle(hold!.Value, 600, payer, "llama3", "chat", [(a, 600), (b, 300)], 10, 10));
        Assert.Equal((400, 200), (book.BalanceOf(a).PendingMicroPoints, book.BalanceOf(b).PendingMicroPoints));

        var lost = book.Hold(payer, 300, out _);
        Assert.Equal(300, book.BalanceOf(payer).HeldMicroPoints);
        time.Advance(TimeSpan.FromMinutes(61));
        Assert.NotNull(book.Hold(payer, 1, out available));
        Assert.Equal(400, available);
        Assert.Equal(1, book.BalanceOf(payer).HeldMicroPoints);

        // The lost one's answer turns up after all: it pays from what is still there, up to what it held.
        Assert.Equal(300, book.Settle(lost!.Value, 300, payer, "llama3", "chat", [(a, 900)], 1, 1));
    }

    [Fact]
    public void WhatARequestAsksForIsWhatItHolds()
    {
        Assert.Equal(64, CommunityMeter.GeneratedAskedFor("""{"options":{"num_predict":64}}"""));
        Assert.Equal(32, CommunityMeter.GeneratedAskedFor("""{"max_tokens":32}"""));
        Assert.Equal(16, CommunityMeter.GeneratedAskedFor("""{"max_completion_tokens":16,"max_tokens":32}"""));
        Assert.Null(CommunityMeter.GeneratedAskedFor("""{"options":{"num_predict":-1}}"""));
        Assert.Null(CommunityMeter.GeneratedAskedFor("not json"));
    }

    [Fact]
    public void TheSettingsAreCheckedAtStartup()
    {
        string? Failure(CommunityOptions options) =>
            new CommunityOptionsValidator(new ConfigurationBuilder().Build()).Validate(null, options).FailureMessage;

        Assert.Null(Failure(Options()));
        Assert.Contains("needs Community:Enabled", Failure(new CommunityOptions { Spending = new CommunitySpendingOptions { Enabled = true } }));
        Assert.Contains("Persistence=file", Failure(new CommunityOptions { Enabled = true, Persistence = "none", Spending = new CommunitySpendingOptions { Enabled = true } }));
        Assert.Contains("HoldMinutes", Failure(new CommunityOptions { Enabled = true, Spending = new CommunitySpendingOptions { HoldMinutes = 0 } }));
        Assert.Contains("TokenMaxDays", Failure(new CommunityOptions { Enabled = true, Spending = new CommunitySpendingOptions { TokenMaxDays = 1000 } }));
        Assert.Contains("GeneratedTokensHeld", Failure(new CommunityOptions { Enabled = true, Spending = new CommunitySpendingOptions { GeneratedTokensHeld = 0 } }));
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

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
