using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 180: names, addresses and numbers become placeholders where a job leaves for a machine of another owner (D1), found by the sender's
/// words, the patterns (D2) and the operator's finder at home (D3), and come back in the answer, a stream included (D4).
/// </summary>
public sealed class CommunityNamesTests
{
    private readonly NodeRegistry registry = new();

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private RoutableNode Node(string id, bool community, string model = "llama3")
    {
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-" + id, new NodeRegistration(id, id, "http://x/", "3.141.0", Community: community ? new NodeCommunity(NewAccount()) : null), now);
        registry.ReportModels("conn-" + id, new NodeModels(id, [new ModelInfo(model, "d", 1)], now), now);
        return new RoutableNode("conn-" + id, id, id);
    }

    private static NameMap Map(string text, string[]? words = null, FoundName[]? found = null) =>
        new(words ?? [], found ?? [], NameMap.PatternKinds, text);

    // ------------------------------------------------------------------ D2: what is found

    [Fact]
    public void TheSendersWordsAndEveryPatternBecomePlaceholdersAndComeBack()
    {
        const string text = "Ivan Petrov (ivan.petrov@example.com, +359 888 123 456) owes €1,250 to Acme; IBAN DE89 3704 0044 0532 0130 00, "
            + "card 4111 1111 1111 1111, id 8001010000, server 10.0.0.12, see https://example.com/case/42. ivan petrov agreed.";
        var map = Map(text, ["Ivan Petrov", "Acme"]);
        var sent = map.Replace(text);

        Assert.Equal("NAME_1 (EMAIL_1, PHONE_1) owes AMOUNT_1 to NAME_2; IBAN IBAN_1, card CARD_1, id NUMBER_1, server IP_1, see LINK_1. NAME_1 agreed.", sent);
        Assert.Equal(10, map.Count);
        Assert.Equal(text.Replace("ivan petrov agreed", "Ivan Petrov agreed"), map.Restore(sent));
    }

    [Fact]
    public void WhatOnlyLooksLikeOneIsLeftAlone()
    {
        // A date, a year, a count, a card number whose check digit is wrong, an IBAN that is not one, a version that is not an address.
        const string text = "On 2026-12-21, in 2025, 42 people paid 4111 1111 1111 1112; GB00 1234 5678 9012 3456 78 is wrong; v3.140.0.1 shipped.";
        var map = Map(text);
        Assert.Equal(text, map.Replace(text));
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void APlaceholderTheTextAlreadyHadIsNeverIssuedAndAnUnknownOneStays()
    {
        const string text = "NAME_1 is a column; Maria signed.";
        var map = Map(text, ["Maria"]);
        var sent = map.Replace(text);
        Assert.Equal("NAME_1 is a column; NAME_2 signed.", sent);
        Assert.Equal("NAME_1 is a column; Maria signed. PERSON_7 and NAME_23", map.Restore(sent + " PERSON_7 and NAME_23"));
    }

    [Fact]
    public void WhatTheFinderFoundIsReplacedByItsKindLongestFirst()
    {
        const string text = "Георги Иванов works at Наш Дом ООД in ул. Шипка 5, Sofia; Георги called.";
        var map = Map(text, ["Георги"], [new FoundName("PERSON", "Георги Иванов"), new FoundName("ORG", "Наш Дом ООД"), new FoundName("PLACE", "ул. Шипка 5, Sofia")]);
        Assert.Equal("PERSON_1 works at ORG_1 in PLACE_1; NAME_1 called.", map.Replace(text));
    }

    [Fact]
    public void NoPatternsIsNone()
    {
        var options = new CommunityNamesOptions { Find = ["none"] };
        Assert.Empty(options.Patterns);
        Assert.Equal(NameMap.PatternKinds, new CommunityNamesOptions().Patterns);
        Assert.Equal(["email"], new CommunityNamesOptions { Find = ["EMAIL"] }.Patterns);

        var failures = new CommunityOptionsValidator(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build())
            .Validate(null, new CommunityOptions { Names = new CommunityNamesOptions { Find = ["emails"], FinderSeconds = 0 } });
        Assert.True(failures.Failed);
        Assert.Contains("'emails' is not a pattern", failures.FailureMessage);
        Assert.Contains("FinderSeconds", failures.FailureMessage);
    }

    // ------------------------------------------------------------------ D1: the body

    [Fact]
    public void EveryMessageAndEveryToolArgumentIsReplacedAndTheRestOfTheBodyIsNot()
    {
        const string body = """
            {"model":"llama3","options":{"temperature":0},"tools":[{"type":"function","function":{"name":"mail","description":"mail Maria"}}],
             "messages":[{"role":"system","content":"You help Maria."},{"role":"user","content":"Write to maria@example.com"},
                         {"role":"assistant","content":"","tool_calls":[{"function":{"name":"mail","arguments":{"to":"maria@example.com","n":3}}}]}]}
            """;
        var map = Map(NameText.Of("chat", body), ["Maria"]);
        var sent = JsonNode.Parse(NameText.Request("chat", body, map.Replace))!;

        Assert.Equal("You help NAME_1.", (string?)sent["messages"]![0]!["content"]);
        Assert.Equal("Write to EMAIL_1", (string?)sent["messages"]![1]!["content"]);
        Assert.Equal("EMAIL_1", (string?)sent["messages"]![2]!["tool_calls"]![0]!["function"]!["arguments"]!["to"]);
        Assert.Equal(3, (int)sent["messages"]![2]!["tool_calls"]![0]!["function"]!["arguments"]!["n"]!);
        Assert.Equal("mail Maria", (string?)sent["tools"]![0]!["function"]!["description"]); // the operator's schema, not the sender's text

        var generate = JsonNode.Parse(NameText.Request("generate", """{"model":"m","prompt":"Ask Maria","system":"Maria's aide"}""", map.Replace))!;
        Assert.Equal("Ask NAME_1", (string?)generate["prompt"]);
        Assert.Equal("NAME_1's aide", (string?)generate["system"]);
    }

    // ------------------------------------------------------------------ D4: a stream

    [Fact]
    public void APlaceholderCutBetweenPiecesComesBackWholeAndTheOrderIsTheNodes()
    {
        var map = Map("Ivan and Maria", ["Ivan", "Maria"]);
        Assert.Equal("NAME_2 and NAME_1", map.Replace("Ivan and Maria")); // numbered longest first
        var stream = new NameStream(map);
        string Chat(string text, bool done = false) => JsonSerializer.Serialize(new { model = "m", message = new { role = "assistant", content = text }, done });
        string Text(string json) => (string)JsonNode.Parse(json)!["message"]!["content"]!;

        var out1 = Text(stream.Piece(Chat("Dear NA")));
        var out2 = Text(stream.Piece(Chat("ME_2, and NAM")));
        var out3 = Text(stream.Piece(Chat("E_1")));
        var (tail, done) = stream.Finish(Chat(" thanks NAME_", done: true));

        Assert.Equal("Dear ", out1);
        Assert.Equal("Ivan, and ", out2);
        Assert.Equal("", out3);
        Assert.Equal("Maria thanks NAME_", Text(tail!));
        Assert.False((bool)JsonNode.Parse(tail!)!["done"]!);
        Assert.Equal("", Text(done));
        Assert.Equal("Dear Ivan, and Maria thanks NAME_", out1 + out2 + out3 + Text(tail!) + Text(done));
    }

    [Fact]
    public void ALongWordDoesNotWaitAndAGenerateStreamKeepsItsShape()
    {
        Assert.Equal(0, NameMap.Undecided("supercalifragilisticexpialidocious"));
        Assert.Equal(4, NameMap.Undecided("hi NAME"));
        Assert.Equal(0, NameMap.Undecided("hi there."));

        var stream = new NameStream(Map("Maria", ["Maria"]).Also(m => m.Replace("Maria")));
        Assert.Equal("To ", (string)JsonNode.Parse(stream.Piece("""{"model":"m","response":"To NAME_1","done":false}"""))!["response"]!);
        var (tail, _) = stream.Finish("""{"model":"m","response":"","done":true,"eval_count":3}""");
        Assert.Equal("Maria", (string)JsonNode.Parse(tail!)!["response"]!);
        Assert.Null(JsonNode.Parse(tail!)!["eval_count"]);
    }

    // ------------------------------------------------------------------ D1: the dispatcher

    private Dispatcher Dispatcher(RecordingHubContext hub) =>
        new(hub, registry, new Metrics(), new ThroughputTracker(), Options.Create(new DispatcherOptions { TimeoutSeconds = 30 }), NullLogger<Dispatcher>.Instance);

    private static InferenceJob Job() =>
        new(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"Is Maria Ivanova at maria@example.com?"}]}""");

    private static string SentText(RecordingHubContext hub) =>
        (string)JsonNode.Parse(((InferenceJob)hub.Sends.Last().Args[0]!).RequestJson)!["messages"]![0]!["content"]!;

    [Fact]
    public async Task ACommunityNodeIsSentPlaceholdersAndTheCallerGetsTheValuesBackWhileTheOperatorsOwnNodeGetsTheText()
    {
        var stranger = Node("stranger", community: true);
        var own = Node("own", community: false);
        var hub = new RecordingHubContext();
        var dispatcher = Dispatcher(hub);
        using var ask = CommunityNames.Enter(new NamesAsk(["Maria Ivanova"], null));

        var job = Job();
        var task = dispatcher.DispatchAsync(stranger, job, CancellationToken.None);
        Assert.Equal("Is NAME_1 at EMAIL_1?", SentText(hub));
        dispatcher.Complete(InferenceResult.Succeeded(job.JobId, """{"model":"llama3","message":{"role":"assistant","content":"Yes, NAME_1 reads EMAIL_1."},"done":true}"""));
        var answer = await task;
        Assert.Equal("Yes, Maria Ivanova reads maria@example.com.", (string)JsonNode.Parse(answer.ResponseJson!)!["message"]!["content"]!);

        var home = Job();
        var homeTask = dispatcher.DispatchAsync(own, home, CancellationToken.None);
        Assert.Equal("Is Maria Ivanova at maria@example.com?", SentText(hub));
        dispatcher.Complete(InferenceResult.Succeeded(home.JobId, """{"message":{"role":"assistant","content":"NAME_1"},"done":true}"""));
        Assert.Equal("NAME_1", (string)JsonNode.Parse((await homeTask).ResponseJson!)!["message"]!["content"]!);
    }

    [Fact]
    public async Task WithoutTheAskAStrangerGetsTheTextAsBefore()
    {
        var stranger = Node("stranger", community: true);
        var hub = new RecordingHubContext();
        var dispatcher = Dispatcher(hub);
        var job = Job();
        var task = dispatcher.DispatchAsync(stranger, job, CancellationToken.None);
        Assert.Equal("Is Maria Ivanova at maria@example.com?", SentText(hub));
        dispatcher.Complete(InferenceResult.Succeeded(job.JobId, """{"done":true}"""));
        await task;
    }

    [Fact]
    public async Task AStreamFromAStrangerIsRestoredPieceByPieceAndItsLastPieceStillEndsIt()
    {
        var stranger = Node("stranger", community: true);
        var hub = new RecordingHubContext();
        var dispatcher = Dispatcher(hub);
        using var ask = CommunityNames.Enter(new NamesAsk(["Maria Ivanova"], null));
        var job = Job();
        var streaming = dispatcher.DispatchStreamAsync(stranger, job, CancellationToken.None);

        string Piece(string text, bool done = false) => JsonSerializer.Serialize(new { model = "llama3", message = new { role = "assistant", content = text }, done, eval_count = done ? 4 : (int?)null });
        dispatcher.WriteChunk(new InferenceChunk(job.JobId, Piece("Yes, NAM"), false));
        var reader = await streaming;
        dispatcher.WriteChunk(new InferenceChunk(job.JobId, Piece("E_1 at EMAIL_1"), false));
        dispatcher.WriteChunk(new InferenceChunk(job.JobId, Piece(".", done: true), true));

        var pieces = new List<InferenceChunk>();
        await foreach (var chunk in reader.ReadAllAsync())
        {
            pieces.Add(chunk);
        }

        var text = string.Concat(pieces.Select(p => (string?)JsonNode.Parse(p.ResponseJson)!["message"]?["content"] ?? ""));
        Assert.Equal("Yes, Maria Ivanova at maria@example.com.", text);
        Assert.True(pieces[^1].Done);
        Assert.Equal(4, (int)JsonNode.Parse(pieces[^1].ResponseJson)!["eval_count"]!);
        Assert.Single(pieces, p => p.Done);
    }

    [Fact]
    public void AnEmbeddingToAStrangerWithTheAskIsRefusedRatherThanSentWithNamesOrPlaceholders()
    {
        var stranger = Node("stranger", community: true);
        using var ask = CommunityNames.Enter(new NamesAsk([], null));
        var job = new InferenceJob(Guid.NewGuid(), "embed", """{"model":"llama3","input":"Maria"}""");
        var refused = Assert.Throws<NamesNotKeptException>(() => CommunityNames.Prepare(registry, stranger, ref job));
        Assert.Equal(400, refused.Status);
    }

    // ------------------------------------------------------------------ the headers

    private static HttpContext Request(string path, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    [Fact]
    public void TheWordsArePercentEncodedAndAloneTheyMeanKeep()
    {
        var ask = CommunityNames.AskOf(Request("/api/chat", (CommunityNames.WordsHeader, "Ivan Petrov, " + Uri.EscapeDataString("Георги"))).Request, null, out var problem);
        Assert.Null(problem);
        Assert.Equal(["Ivan Petrov", "Георги"], ask!.Words);

        Assert.Null(CommunityNames.AskOf(Request("/api/chat").Request, null, out problem));
        Assert.Null(problem);
        Assert.NotNull(CommunityNames.AskOf(Request("/api/chat", (CommunityNames.Header, "KEEP")).Request, null, out _));
        Assert.Null(CommunityNames.AskOf(Request("/api/chat", (CommunityNames.Header, "yes")).Request, null, out problem));
        Assert.Contains("'keep'", problem);
        Assert.Null(CommunityNames.AskOf(Request("/api/chat", (CommunityNames.WordsHeader, "x")).Request, null, out problem));
        Assert.Contains("2 to 200", problem);
    }

    [Theory]
    [InlineData("/api/chat", 200)]
    [InlineData("/v1/chat/completions", 200)]
    [InlineData("/api/embed", 400)]
    [InlineData("/v1/embeddings", 400)]
    [InlineData("/v1beta/models/m:batchEmbedContents", 400)]
    public async Task TheMiddlewareRefusesTheAskWhereItCannotBeKeptAndCarriesItElsewhere(string path, int status)
    {
        var context = Request(path, (CommunityNames.Header, "keep"), ("X-InferHub-Community", "accept"));
        context.RequestServices = new ServiceCollection().BuildServiceProvider();
        NamesAsk? seen = null;
        var middleware = new CommunityConsentMiddleware(_ =>
        {
            seen = CommunityNames.Current;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(status == 200, seen is not null);
        Assert.Equal(status == 200, CommunityConsent.Of(context).Names is not null);
    }

    // ------------------------------------------------------------------ D3: the finder

    [Fact]
    public void TheFindersListKeepsOnlyWhatStandsInTheText()
    {
        const string text = "Ana Popova of Zora Ltd lives at 5 Oak St.";
        var answer = JsonSerializer.Serialize(new { message = new { content = """Here: {"people":["Ana Popova","John Doe"],"organisations":["Zora Ltd"],"places":["5 Oak St",""]}""" } });
        var found = NameKeeper.Parse(answer, text)!;
        Assert.Equal([new FoundName("PERSON", "Ana Popova"), new FoundName("ORG", "Zora Ltd"), new FoundName("PLACE", "5 Oak St")], found);
        Assert.Null(NameKeeper.Parse("""{"message":{"content":"I cannot help with that"}}""", text));

        var request = JsonNode.Parse(NameKeeper.FinderRequest("qwen", text))!;
        Assert.Equal(0, (int)request["options"]!["temperature"]!);
        Assert.Equal(text, (string)request["messages"]![1]!["content"]!);
    }

    private static NameKeeper Keeper(string? model, int maxChars = 32_000) =>
        new(Options.Create(new CommunityOptions { Names = new CommunityNamesOptions { FinderModel = model, FinderMaxChars = maxChars, FinderSeconds = 5 } }), NullLogger<NameKeeper>.Instance);

    [Fact]
    public async Task TheFinderAsksTheOperatorsOwnNodeNeverAStrangerAndWithoutOneTheRequestIsNotSent()
    {
        Node("stranger", community: true, model: "finder");
        var keeper = Keeper("finder");
        var dispatcher = new Answering("""{"people":["Ana Popova"],"organisations":[],"places":[]}""");

        using (CommunityConsent.Enter(true))
        {
            var none = await Assert.ThrowsAsync<NamesNotKeptException>(() => keeper.FindAsync("Ana Popova called.", registry, dispatcher, CancellationToken.None));
            Assert.Equal(503, none.Status);
            Assert.Empty(dispatcher.Nodes);

            Node("own", community: false, model: "finder");
            var found = await keeper.FindAsync("Ana Popova called.", registry, dispatcher, CancellationToken.None);
            Assert.Equal([new FoundName("PERSON", "Ana Popova")], found);
            Assert.Equal(["own"], dispatcher.Nodes);
        }

        var tooLong = await Assert.ThrowsAsync<NamesNotKeptException>(() => Keeper("finder", maxChars: 5).FindAsync("Ana Popova called.", registry, dispatcher, CancellationToken.None));
        Assert.Equal(413, tooLong.Status);
        Assert.Empty(await Keeper(null).FindAsync("Ana Popova called.", registry, dispatcher, CancellationToken.None));

        var garbled = new Answering("no");
        await Assert.ThrowsAsync<NamesNotKeptException>(() => keeper.FindAsync("Ana Popova called.", registry, garbled, CancellationToken.None));
    }

    private sealed class Answering(string content) : IDispatcher
    {
        public List<string> Nodes { get; } = [];

        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            Nodes.Add(node.NodeId);
            Assert.Null(CommunityNames.Current);
            Assert.False(CommunityConsent.Accepted);
            return Task.FromResult(InferenceResult.Succeeded(job.JobId, JsonSerializer.Serialize(new { message = new { role = "assistant", content }, done = true })));
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool Complete(InferenceResult result) => throw new NotSupportedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotSupportedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotSupportedException();
    }
}

internal static class NameMapTestExtensions
{
    public static NameMap Also(this NameMap map, Action<NameMap> action)
    {
        action(map);
        return map;
    }
}
