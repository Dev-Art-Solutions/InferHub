using System.Security.Cryptography;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Community;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using InferHub.Shared.Fit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>Phase 176: what a guest is left with (D2, D3), and receipts against the book they are about (D5).</summary>
public sealed class CommunityDoorTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-door-" + Guid.NewGuid().ToString("N"));
    private readonly List<PointsBook> books = [];

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private static CommunityDoor Door(Action<CommunityDoorOptions>? change = null)
    {
        var options = new CommunityOptions();
        change?.Invoke(options.Door);
        return new CommunityDoor(new Monitor<CommunityOptions>(options));
    }

    private static NodeRegistration Says(string id, string? account, int? concurrency = null) =>
        new(id, "n-" + id, "http://192.168.1.7:11434/", "3.137.0", MaxConcurrency: concurrency, Community: new NodeCommunity(account));

    private static string? Admit(CommunityDoor door, string connection, NodeRegistration said, out NodeRegistration kept)
    {
        Assert.Null(door.Enter(connection));
        return door.Admit(connection, said, out kept, out _);
    }

    [Fact]
    public void AGuestKeepsItsNameItsAccountAndNothingThatWouldGiveItMore()
    {
        var account = NewAccount();
        var said = new NodeRegistration("the-operators-node", "box\r\n" + new string('x', 100), "http://192.168.1.7:11434/", "3.137.0",
            Labels: new Dictionary<string, string> { ["gpu"] = "yes" }, MaxConcurrency: 64, Replicas: [new NodeReplicaInventoryItem("contracts", 4)],
            SupportsModelManagement: true, Capabilities: [new NodeCapability(CapabilityKinds.Image, ["sdxl"])], SupportsStreamedAttachments: true,
            SupportsStreamedSpeech: true, VramBudgetMiB: 24_000, Management: new ManagementTerms(true, 0, 0), Sealed: true, Organisation: "home",
            Community: new NodeCommunity(account.ToUpperInvariant()));

        Assert.Null(Admit(Door(), "c1", said, out var kept));

        Assert.Equal(new NodeRegistration(kept.NodeId, "box" + new string('x', 61), "", "3.137.0", MaxConcurrency: 2, Community: new NodeCommunity(account, Guest: true)), kept);
        Assert.StartsWith("guest-", kept.NodeId);
    }

    [Fact]
    public void TheIdIsTheSameForTheSameMachineAndNobodyElseCanTakeIt()
    {
        var (mine, theirs) = (NewAccount(), NewAccount());
        var door = Door();
        Admit(door, "c1", Says("a", mine), out var first);
        Admit(door, "c2", Says("a", theirs), out var copy);
        Admit(door, "c3", Says("b", mine), out var second);

        Assert.Equal(3, new[] { first.NodeId, copy.NodeId, second.NodeId }.Distinct().Count());

        // Back before its old connection was noticed gone: the old one makes way, and it is not a second node.
        Assert.Null(door.Enter("c4"));
        Assert.Null(door.Admit("c4", Says("a", mine), out var back, out var replaced));
        Assert.Equal((first.NodeId, "c1"), (back.NodeId, replaced));
        Assert.Equal(3, door.Count);

        // The one that made way cannot come back on the connection it lost.
        Assert.NotNull(door.Admit("c1", Says("a", mine), out _, out _));
    }

    [Fact]
    public void TheLimitsHoldAndAPlaceIsFreeWhenItsConnectionIsGone()
    {
        var (mine, blocked) = (NewAccount(), NewAccount());
        var door = Door(o => { o.MaxNodes = 3; o.NodesPerAccount = 1; o.Blocked = [blocked]; });

        Assert.Null(Admit(door, "c1", Says("a", mine, concurrency: 1), out var kept));
        Assert.Equal(1, kept.MaxConcurrency);
        Assert.Contains("already has 1 node", Admit(door, "c2", Says("b", mine), out _));
        Assert.Contains("does not take", Admit(door, "c3", Says("c", blocked), out _));
        Assert.Contains("all the community nodes it takes (3)", door.Enter("c4"));
        Assert.True(door.IsWaitingToRegister("c2"));
        Assert.False(door.IsWaitingToRegister("c1"));

        door.Leave("c1");
        Assert.Null(Admit(door, "c4", Says("b", mine), out _));
    }

    [Fact]
    public void TheSecretIsNotTheOwnersYesAndAnAccountIsNeeded()
    {
        Assert.Contains("Node:Community:Enabled", Admit(Door(), "c1", Says("a", null) with { Community = null }, out _));
        Assert.Contains("names the account", Admit(Door(), "c1", Says("a", "ih1typo"), out _));
    }

    [Fact]
    public void ModelsAreNamesThatCanBeShownAndWorkACommunityNodeIsSent()
    {
        ModelInfo Model(string name) => new(name, "d", 1);
        var now = DateTimeOffset.UtcNow;
        var kept = Door(o => o.ModelsPerNode = 2).Trim(new NodeModels("a",
            [Model("llama3"), Model(new string('x', 300)), Model("a\nb"), null!, Model("nomic"), Model("third")], now,
            [new NodeCapability(CapabilityKinds.Chat, ["llama3"]), new NodeCapability(CapabilityKinds.Image, ["sdxl"]), new NodeCapability("embed", ["nomic", "a\nb"])],
            SupportsStreamedAttachments: true, SupportsStreamedSpeech: true));

        Assert.Equal(["llama3", "nomic"], kept.Models.Select(m => m.Name));
        Assert.Equal(["chat:llama3", "embed:nomic"], kept.Capabilities!.Select(c => c.Kind + ":" + string.Join(",", c.Models)));
        Assert.Null(kept.SupportsStreamedAttachments);
        Assert.Null(Door().Trim(new NodeModels("a", [], now)).Capabilities);
    }

    [Fact]
    public void TheSecondSecretOpensNoHttpDoorAndIsNotTheFirst()
    {
        var keys = new ApiKeyOptions { NodeEnrollmentSecret = "fleet", CommunityEnrollmentSecret = "strangers" };
        var filter = new NodeAuthFilter(new Monitor<ApiKeyOptions>(keys), NullLogger<NodeAuthFilter>.Instance);

        bool Opens(string secret)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers[NodeAuthFilter.EnrollmentSecretHeader] = secret;
            return filter.IsAuthorized(http);
        }

        Assert.True(Opens("fleet"));
        Assert.False(Opens("strangers"));

        Assert.Null(new ApiKeyOptionsValidator().Validate(null, keys).FailureMessage);
        keys.CommunityEnrollmentSecret = " fleet ";
        Assert.Contains("two different secrets", new ApiKeyOptionsValidator().Validate(null, keys).FailureMessage);
        Assert.Null(new ApiKeyOptionsValidator().Validate(null, new ApiKeyOptions { NodeEnrollmentSecret = "", CommunityEnrollmentSecret = "" }).FailureMessage);
    }

    [Fact]
    public void TheDoorsSettingsAreCheckedWhetherOrNotPointsAreKept()
    {
        string? Failure(Action<CommunityDoorOptions> change)
        {
            var options = new CommunityOptions();
            change(options.Door);
            return new CommunityOptionsValidator(new ConfigurationBuilder().Build()).Validate(null, options).FailureMessage;
        }

        Assert.Null(Failure(_ => { }));
        Assert.Contains("MaxNodes", Failure(o => o.MaxNodes = 0));
        Assert.Contains("RequestsPerNode", Failure(o => o.RequestsPerNode = -1));
        Assert.Contains("is not a community account", Failure(o => o.Blocked = ["ih1typo"]));
        Assert.Null(Failure(o => o.Blocked = [NewAccount()]));
    }

    // ------------------------------------------------------------------ D5: receipts

    private PointsBook Book(string persistence = "file")
    {
        var options = new CommunityOptions { Enabled = true, Persistence = persistence, DataDirectory = directory };
        var book = new PointsBook(Options.Create(options), TimeProvider.System, NullLogger<PointsBook>.Instance);
        books.Add(book);
        return book;
    }

    private static void Earn(PointsBook book, string account, int entries, long each = 1_000)
    {
        for (var i = 0; i < entries; i++)
        {
            book.Earn(account, "llama3", "chat", each, 1, 1);
            book.Write();
        }
    }

    [Fact]
    public void AReceiptAgreesWithItsBookAcrossARestartAndFarBack()
    {
        var account = NewAccount();
        var book = Book();
        Assert.Null(book.Receipt(account, 0)); // nothing earned, nothing to sign

        Earn(book, account, 3);
        var early = book.Receipt(account, 0)!;
        Assert.Equal((3_000L, 3L), (early.MicroPoints, early.Seq));
        Assert.True(early.IsSigned());

        // Past the marks every 256 entries, and through a file that is opened again.
        Earn(book, account, 600);
        book.Dispose();
        var again = Book();
        Earn(again, NewAccount(), 2);

        foreach (var known in new long[] { 1, 3, 256, 257, 258, 512, 513, 603, 604, 605 })
        {
            Assert.Equal(again.Entries(known - 1, 1).Single().Hash, again.Receipt(account, known)!.KnownHash);
        }

        Assert.Null(again.Receipt(account, 606)!.KnownHash);
        Assert.Equal(PointsChain.Genesis, again.Receipt(account, 0)!.KnownHash);
        Assert.Null(again.Receipt(account, -1));
        Assert.Null(early.Contradiction(again.Receipt(account, early.Seq)!));
        Assert.Null(again.Problem(early));
    }

    [Fact]
    public void ABookSavedWithOtherLineEndsStillAnswersForEveryEntry()
    {
        var account = NewAccount();
        var book = Book();
        Earn(book, account, 300);
        book.Dispose();
        var file = Path.Combine(directory, PointsBook.FileName);
        File.WriteAllText(file, File.ReadAllText(file).Replace("\n", "\r\n"));

        var again = Book();
        Assert.Equal(again.Entries(279, 1).Single().Hash, again.Receipt(account, 280)!.KnownHash);
    }

    [Fact]
    public void ARewrittenBookThatAddsUpIsCaughtByTheReceipt()
    {
        var account = NewAccount();
        var book = Book();
        Earn(book, account, 5);
        var receipt = book.Receipt(account, 0)!;
        book.Dispose();

        // The whole file written again, less for this account, every hash right: the start finds nothing wrong.
        File.Delete(Path.Combine(directory, PointsBook.FileName));
        var rewritten = Book();
        Earn(rewritten, account, 6, each: 10);
        rewritten.Dispose();
        var opened = Book();

        Assert.Contains("changed at or before entry 5", receipt.Contradiction(opened.Receipt(account, receipt.Seq)!));
        Assert.Contains("changed at or before entry 5", opened.Problem(receipt));
    }

    [Fact]
    public void AnOlderCopyAnotherKeyAndAForgedReceiptAreEachNamed()
    {
        var account = NewAccount();
        var book = Book();
        Earn(book, account, 2);
        var file = Path.Combine(directory, PointsBook.FileName);
        book.Dispose();
        var older = File.ReadAllText(file);
        book = Book();
        Earn(book, account, 2);
        var receipt = book.Receipt(account, 0)!;
        book.Dispose();
        File.WriteAllText(file, older);

        var restored = Book();
        Assert.Contains("no longer has entry 4", receipt.Contradiction(restored.Receipt(account, receipt.Seq)!));
        Assert.Contains("has no entry 4", restored.Problem(receipt));
        Assert.Contains("signature", restored.Problem(receipt with { MicroPoints = 1_000_000 }));
        restored.Dispose();

        File.Delete(Path.Combine(directory, PointsBook.KeyFileName));
        Assert.Contains("another key", Book().Problem(receipt));
    }

    [Fact]
    public void WithoutAFileNothingIsSigned()
    {
        var book = Book("none");
        var account = NewAccount();
        Earn(book, account, 1);

        Assert.Null(book.PublicKey);
        Assert.Null(book.Receipt(account, 0));
        Assert.False(Directory.Exists(directory));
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
}
