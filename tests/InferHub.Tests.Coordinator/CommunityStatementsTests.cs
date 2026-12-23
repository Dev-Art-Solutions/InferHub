using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 182: a statement per period that is over, signed and kept beside the book (D1); a line per account that reaches its root (D2);
/// points paid out by the operator (D3); and the routes that serve them to anybody, to the holder of a key, and to an admin (D4).
/// </summary>
public sealed class CommunityStatementsTests : IDisposable
{
    private const string AdminKey = "statements-admin";
    private const string ClientKey = "statements-client";

    private static readonly DateTimeOffset Ten = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-statements-" + Guid.NewGuid().ToString("N"));
    private readonly List<PointsBook> books = [];

    private CommunityOptions Options(bool statements = true) => new()
    {
        Enabled = true,
        DataDirectory = directory,
        Statements = new CommunityStatementsOptions { Enabled = statements, PeriodHours = 1 }
    };

    private PointsBook Book(TimeProvider time, CommunityOptions? options = null)
    {
        var book = new PointsBook(Microsoft.Extensions.Options.Options.Create(options ?? Options()), time, NullLogger<PointsBook>.Instance);
        books.Add(book);
        return book;
    }

    private static CommunityOptions Tweak(CommunityOptions options, Action<CommunityOptions> change)
    {
        change(options);
        return options;
    }

    private static (ECDsa Key, string Account) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo()));
    }

    public void Dispose()
    {
        foreach (var book in books)
        {
            book.Dispose();
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    // ------------------------------------------------------------------ D1: one per period that is over

    [Fact]
    public void APeriodIsSignedOnceItIsOverWithWhatWasWrittenBeforeItsEndAndAGapIsOneStatement()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten.AddMinutes(5));
        var (ka, a) = NewKey();
        var (kb, b) = NewKey();
        using var keyA = ka;
        using var keyB = kb;
        var book = Book(clock);

        Assert.Null(book.CloseStatements()); // an empty book has nothing to state
        book.Grant(a, 3_000_000);
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(book.CloseStatements()); // the period is still running

        clock.Advance(TimeSpan.FromMinutes(30)); // 11:05
        book.Grant(b, 1_000_000); // after the end: the next statement's
        var first = book.CloseStatements()!;
        Assert.Equal(1, first.Number);
        Assert.Equal(Ten, first.Start);
        Assert.Equal(Ten.AddHours(1), first.End);
        Assert.Equal(1, first.Seq);
        Assert.Equal(3_000_000, first.Issued);
        Assert.Equal(2, first.Accounts); // issuance and a
        Assert.True(first.IsSigned());
        Assert.Equal(PointsReceipt.Fingerprint(first.Key), book.Fingerprint);
        Assert.Null(book.CloseStatements()); // signed once

        clock.Advance(TimeSpan.FromHours(3)); // 14:05: the hub was quiet, or down
        var second = book.CloseStatements()!;
        Assert.Null(first.Gap(second));
        Assert.Equal(Ten.AddHours(4), second.End); // one statement over the gap, not three
        Assert.Equal(2, second.Seq);
        Assert.Equal(book.Head.Hash, second.BookHash);

        var proof = book.StatementProof(2, a, out _)!;
        Assert.Equal(new PointsLeaf(a, 3_000_000, 0), proof.Leaf);
        Assert.True(StatementTree.Verify(second.Root, proof.Leaf, proof.Proof));
        Assert.True(StatementTree.Verify(first.Root, book.StatementProof(1, a, out _)!.Leaf, book.StatementProof(1, a, out _)!.Proof));

        Assert.Null(book.StatementProof(1, b, out var unknown));
        Assert.True(unknown); // b was named only after statement 1
        Assert.Null(book.StatementProof(3, a, out unknown));
        Assert.False(unknown);
    }

    [Fact]
    public async Task StatementsSurviveARestartAndAreCheckedAgainstTheBook()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten);
        var (key, a) = NewKey();
        using var held = key;
        var book = Book(clock);
        book.Grant(a, 2_000_000);
        clock.Advance(TimeSpan.FromHours(1));
        var signed = book.CloseStatements()!;
        await book.StopAsync(CancellationToken.None);
        book.Dispose();

        var again = Book(clock);
        Assert.Equal(signed, again.Statements!.Latest);
        var proof = again.StatementProof(1, a, out _)!; // read from the file: nothing cached
        Assert.True(StatementTree.Verify(signed.Root, proof.Leaf, proof.Proof));
    }

    [Fact]
    public void AnOlderCopyOfTheBookStopsTheStartAndAnotherKeyToo()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten);
        var (key, a) = NewKey();
        using var held = key;
        var book = Book(clock);
        book.Grant(a, 2_000_000);
        book.Grant(a, 1_000_000);
        clock.Advance(TimeSpan.FromHours(1));
        book.CloseStatements();
        book.Dispose();

        var file = Path.Combine(directory, PointsBook.FileName);
        var whole = File.ReadAllLines(file);
        File.WriteAllLines(file, whole[..1]); // a backup from before the second grant

        var refused = Assert.Throws<InvalidOperationException>(() => Book(clock));
        Assert.Contains("statement 1 covers entry 2, and the book ends at entry 1", refused.Message);
        File.WriteAllLines(file, whole);

        File.Delete(Path.Combine(directory, PointsBook.KeyFileName));
        refused = Assert.Throws<InvalidOperationException>(() => Book(clock));
        Assert.Contains("signed with another key", refused.Message);
    }

    [Fact]
    public void OffNothingIsWrittenAndTheSettingsAreChecked()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten);
        var book = Book(clock, Options(statements: false));
        book.Grant(NewKey().Account, 1_000_000);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Null(book.CloseStatements());
        Assert.Null(book.Statements);
        Assert.False(File.Exists(Path.Combine(directory, PointsStatements.FileName)));

        var validator = new CommunityOptionsValidator(new ConfigurationBuilder().Build());
        Assert.Contains("needs Community:Enabled", validator.Validate(null, new CommunityOptions { Statements = new() { Enabled = true } }).FailureMessage);
        Assert.Contains("Persistence=file", validator.Validate(null, Tweak(Options(), o => o.Persistence = CommunityOptions.PersistenceNone)).FailureMessage);
        Assert.Contains("PeriodHours", validator.Validate(null, new CommunityOptions { Enabled = true, Statements = new() { PeriodHours = 0 } }).FailureMessage);
    }

    // ------------------------------------------------------------------ D3: paid out

    [Fact]
    public void AWithdrawalTakesNoMoreThanIsAvailableAndShowsInTheNextStatement()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten);
        var (key, a) = NewKey();
        using var held = key;
        var book = Book(clock, Tweak(Options(), o => o.Spending.Enabled = true));
        book.Grant(a, 5_000_000);
        Assert.NotNull(book.Hold(a, 2_000_000, out _)); // on its way to a node: not the account's to take

        Assert.Null(book.Withdraw(a, 4_000_000, out var available));
        Assert.Equal(3_000_000, available);

        var entry = book.Withdraw(a, 3_000_000, out available)!;
        Assert.Equal((PointsEntry.Withdraw, a, AccountId.Settled), (entry.Type, entry.From, entry.To));
        Assert.Equal(0, available);
        Assert.Equal(5_000_000, book.Issued);
        Assert.DoesNotContain(book.Balances(), b => b.Account == AccountId.Settled);

        clock.Advance(TimeSpan.FromHours(1));
        var statement = book.CloseStatements()!;
        Assert.Equal(3_000_000, statement.Withdrawn);
        Assert.Equal(new PointsLeaf(a, 2_000_000, 3_000_000), book.StatementProof(1, a, out _)!.Leaf);
        Assert.Equal(new PointsLeaf(AccountId.Settled, 3_000_000, 0), book.StatementProof(1, AccountId.Settled, out _)!.Leaf);
    }

    // ------------------------------------------------------------------ D4: the routes

    [Fact]
    public async Task AnybodyReadsTheStatementsTheKeysHolderItsLineAndAnAdminAnyLine()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(Ten);
        var (key, a) = NewKey();
        using var held = key;
        var (strangerKey, stranger) = NewKey();
        using var heldStranger = strangerKey;
        await using var app = await HostAsync(clock);
        var book = app.Services.GetRequiredService<PointsBook>();
        book.Grant(a, 4_000_000);
        clock.Advance(TimeSpan.FromHours(1));
        var signed = book.CloseStatements()!;

        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        using var client = Request(HttpMethod.Get, "/api/community/statements", ClientKey);
        using var list = await http.SendAsync(client);
        var listed = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(book.Fingerprint, listed.GetProperty("coordinator").GetString());
        Assert.Equal(signed.Root, listed.GetProperty("statements")[0].GetProperty("root").GetString());

        // Spending is off here, and the token is still read: it is how the key's holder proves the account is theirs.
        using var noToken = Request(HttpMethod.Get, "/api/community/statements/1/proof", ClientKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(noToken)).StatusCode);

        using var own = Request(HttpMethod.Get, "/api/community/statements/1/proof", ClientKey);
        own.Headers.Add(CommunityConsent.PointsHeader, PointsToken.Create(key, book.Fingerprint!, clock.GetUtcNow().AddHours(1)));
        using var answered = await http.SendAsync(own);
        var body = await answered.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        var leaf = body.GetProperty("leaf").Deserialize<PointsLeaf>(JsonSerializerOptions.Web)!;
        var steps = body.GetProperty("proof").Deserialize<ProofStep[]>(JsonSerializerOptions.Web)!;
        var statement = body.GetProperty("statement").Deserialize<PointsStatement>(JsonSerializerOptions.Web)!;
        Assert.Equal(new PointsLeaf(a, 4_000_000, 0), leaf);
        Assert.True(statement.IsSigned());
        Assert.True(StatementTree.Verify(statement.Root, leaf, steps));

        using var unnamed = Request(HttpMethod.Get, "/api/community/statements/1/proof", ClientKey);
        unnamed.Headers.Add(CommunityConsent.PointsHeader, PointsToken.Create(strangerKey, book.Fingerprint!, clock.GetUtcNow().AddHours(1)));
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(unnamed)).StatusCode);

        using var admin = Request(HttpMethod.Get, $"/api/admin/community/statements/1/proof?account={AccountId.Issuance}", AdminKey);
        var issuance = (await (await http.SendAsync(admin)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("leaf");
        Assert.Equal(-4_000_000, issuance.GetProperty("microPoints").GetInt64());

        using var tooMuch = Request(HttpMethod.Post, "/api/admin/community/withdraw", AdminKey, new { account = a, points = 5 });
        Assert.Equal(HttpStatusCode.Conflict, (await http.SendAsync(tooMuch)).StatusCode);
        using var paid = Request(HttpMethod.Post, "/api/admin/community/withdraw", AdminKey, new { account = a, points = 1.5 });
        var withdrawn = await (await http.SendAsync(paid)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2.5m, withdrawn.GetProperty("available").GetDecimal());
        Assert.Equal(PointsEntry.Withdraw, withdrawn.GetProperty("entry").GetProperty("type").GetString());

        // A client key does not open the admin's half.
        using var notAdmin = Request(HttpMethod.Post, "/api/admin/community/withdraw", ClientKey, new { account = a, points = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(notAdmin)).StatusCode);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private async Task<WebApplication> HostAsync(TimeProvider clock)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.Configure<ApiKeyOptions>(options =>
        {
            options.RequireAuthForLoopback = true;
            options.AdminApiKeys = [AdminKey];
            options.Clients = [new ClientConfig { Id = "statements-client", Key = ClientKey }];
        });
        builder.Services.Configure<MetricsOptions>(_ => { });
        builder.Services.AddSingleton<IClientRegistry, ClientRegistry>();
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options()));
        builder.Services.AddSingleton<PointsBook>();
        builder.Services.AddSingleton<NodeRegistry>();
        builder.Services.AddSingleton<INodeRegistry>(s => s.GetRequiredService<NodeRegistry>());
        builder.Services.AddSingleton<NameKeeper>();
        builder.Services.AddSingleton<IDispatcher>(s => new Dispatcher(new RecordingHubContext(), s.GetRequiredService<NodeRegistry>(), new Metrics(),
            new ThroughputTracker(), Microsoft.Extensions.Options.Options.Create(new DispatcherOptions()), NullLogger<Dispatcher>.Instance));

        var app = builder.Build();
        app.UseMiddleware<AdminApiKeyMiddleware>();
        app.UseMiddleware<BearerApiKeyMiddleware>();
        app.UseMiddleware<CommunityConsentMiddleware>();
        app.MapGroup("/api/admin").MapCommunity();
        CommunityEndpoints.MapCommunityClient(app);
        await app.StartAsync();
        return app;
    }
}
