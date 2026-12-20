using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Batches;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 179: a batch or a document is sent so that no community account gets more than the share its sender allowed — asked where nodes
/// are found and taken where a job is sent (D1), refused before anything leaves when it cannot be met (D2), never to a provider or a
/// community group (D3), and put together here or on the operator's own node (D4).
/// </summary>
public sealed class CommunityScatterTests
{
    private readonly NodeRegistry registry = new();
    private readonly Recorder sent;
    private readonly NoVendor vendor = new();

    public CommunityScatterTests() => sent = new Recorder(registry);

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private void Node(string id, string? account, string model = "llama3")
    {
        var now = DateTimeOffset.UtcNow;
        registry.Upsert(id, new NodeRegistration(id, id, "http://x/", "3.140.0", Community: account is null ? null : new NodeCommunity(account)), now);
        registry.ReportModels(id, new NodeModels(id, [new ModelInfo(model, "d", 1)], now), now);
    }

    private InferHub.Coordinator.Services.Router Router()
    {
        var options = Options.Create(new RouterOptions());
        return new(registry, new ConversationAffinity(options), new ThroughputTracker(), options);
    }

    // ------------------------------------------------------------------ the plan

    [Fact]
    public void AnAccountIsSentItsShareAndNotOnePartMoreAndAPartSentCountsForGood()
    {
        var plan = new ScatterPlan([10, 10, 10, 10, 60], 0.4m);
        Assert.Equal(2, plan.Limit);
        Assert.True(plan.Take("a", 0));
        Assert.True(plan.Take("a", 4));
        Assert.False(plan.Take("a", 1));
        Assert.False(plan.HasRoom("a", 1));
        Assert.True(plan.Take("a", 4)); // the same part again tells it nothing new
        Assert.True(plan.Take("b", 4)); // sent to another too: both saw it
        Assert.True(plan.Take(null, 1));
        Assert.True(plan.IsBeside("a", 1) && plan.IsBeside("b", 3) && !plan.IsBeside("b", 1));

        // The share is kept in parts; the report says what it was in text.
        Assert.Equal(new ScatterReport(5, 0.4m, 2, 2, 2, 0.7m, 1), plan.Report());
    }

    [Fact]
    public async Task ManyTakingAtOnceNeverPassTheLimit()
    {
        var plan = new ScatterPlan(Enumerable.Repeat(1L, 400).ToArray(), 0.25m);
        var taken = await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => plan.Take("a", i))));
        Assert.Equal(100, taken.Count(t => t));
    }

    // ------------------------------------------------------------------ D1: the registry

    [Fact]
    public void TheRegistryLeavesOutAnAccountWithItsShareOnEveryMachineOfItsAndACommunityGroupAltogether()
    {
        var (one, two) = (NewAccount(), NewAccount());
        Node("one-a", one);
        Node("one-b", one);
        Node("two", two);
        Node("own", null);
        var plan = new ScatterPlan([1, 1], 0.5m);
        plan.Take(one, 0);

        string[] Found() => registry.FindNodesWithModel("llama3", CapabilityKinds.Chat).Select(n => n.NodeId).ToArray();

        using var consent = CommunityConsent.Enter(true);
        Assert.Equal(4, Found().Length);

        using (CommunityScatter.Enter(plan, 1))
        {
            Assert.Equal(["own", "two"], Found());
            Assert.Equal(4, registry.FindNodesWithModel("llama3", includeUnserviceable: true).Count);
            registry.IsCommunityGroup = _ => true;
            Assert.Empty(Found());
        }

        Assert.Equal(4, Found().Length);
    }

    [Fact]
    public void AmongNodesEquallyFreeThePartGoesToOneThatHasNoNeighbourOfIt()
    {
        var (one, two) = (NewAccount(), NewAccount());
        Node("one", one);
        Node("two", two);
        var plan = new ScatterPlan(Enumerable.Repeat(1L, 8).ToArray(), 0.5m);
        plan.Take(one, 2);
        using var consent = CommunityConsent.Enter(true);
        using var part = CommunityScatter.Enter(plan, 3);
        var router = Router();

        Assert.All(Enumerable.Range(0, 6), _ => Assert.Equal("two", router.Route("llama3", capability: CapabilityKinds.Chat)!.NodeId));

        // A preference: a busier machine is not chosen for it.
        registry.IncrementInFlight("two");
        Assert.Equal("one", router.Route("llama3", capability: CapabilityKinds.Chat)!.NodeId);
    }

    // ------------------------------------------------------------------ a batch

    private static byte[] Lines(int count, string model = "llama3") => Encoding.UTF8.GetBytes(string.Join("\n", Enumerable.Range(0, count).Select(i =>
        $$$"""{"custom_id":"r{{{i}}}","method":"POST","url":"/v1/chat/completions","body":{"model":"{{{model}}}","messages":[{"role":"user","content":"line {{{i}}}"}]}}""")));

    private (Batch? Batch, BatchRefusal? Refusal) Submit(int lines, decimal? share, bool accept = true, bool unpaid = false, ProviderSteer steer = default, string model = "llama3")
    {
        var batches = new BatchRegistry(Options.Create(new BatchesOptions()), Router(), registry, sent, vendor, new BatchTests.AttributingEmbeddings(), new Metrics(),
            NullLogger<BatchRegistry>.Instance);
        var file = batches.Upload("anonymous", "batch", "in.jsonl", Lines(lines, model)).File!;
        using var consent = CommunityConsent.Enter(accept, unpaid: unpaid);
        return batches.Create(
            TestUsage.Context(registry) with { CommunityAccepted = accept, CommunityWord = new CommunityConsent.Word(accept, Unpaid: unpaid) },
            file.Id, "/v1/chat/completions", "24h", null, steer, share);
    }

    private static async Task EndOf(Batch batch)
    {
        var until = DateTime.UtcNow.AddSeconds(20);

        while (!batch.IsTerminal && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.Equal(BatchVocabulary.Completed, batch.Status);
    }

    [Fact]
    public async Task AScatteredBatchIsAnsweredWholeAndNoAccountIsSentMoreThanItsShare()
    {
        var accounts = Enumerable.Range(0, 4).Select(_ => NewAccount()).ToArray();

        foreach (var (account, i) in accounts.Select((a, i) => (a, i)))
        {
            Node($"n{i}", account);
        }

        Node("n0-second", accounts[0]); // two machines, one account, one share
        var (batch, refusal) = Submit(20, 0.25m);
        Assert.Null(refusal);
        await EndOf(batch!);

        Assert.Equal(20, batch!.CompletedCount);
        Assert.Equal(4, sent.ByOwner.Count);
        Assert.All(sent.ByOwner, o => Assert.Equal(5, o.Value.Count));

        var wire = JsonSerializer.SerializeToElement(BatchWire.BatchObject(batch), BatchWire.Json).GetProperty("inferhub_scatter");
        Assert.Equal((5, 4, 0), (wire.GetProperty("largest").GetInt32(), wire.GetProperty("accounts").GetInt32(), wire.GetProperty("at_home").GetInt32()));
        Assert.DoesNotContain("ih1", wire.GetRawText());
        Assert.All(vendor.Steers, s => Assert.True(s.NodeOnly)); // D3
    }

    [Fact]
    public async Task ABatchNobodyAskedToScatterIsUnchanged()
    {
        Node("one", NewAccount());
        var (batch, _) = Submit(4, null);
        await EndOf(batch!);
        Assert.Equal(4, Assert.Single(sent.ByOwner).Value.Count);
        Assert.False(BatchWire.BatchObject(batch!).ContainsKey("inferhub_scatter"));
    }

    [Fact]
    public void ABatchThatCannotBeSpreadIsRefusedBeforeALineIsSent()
    {
        Node("one", NewAccount());
        Node("two", NewAccount());

        var few = Submit(12, 0.25m).Refusal!;
        Assert.Equal((503, "scatter_accounts", 60), (few.Status, few.Code, few.RetryAfterSeconds));
        Assert.Contains("need 4 accounts, and 2 can answer now", few.Message);

        Assert.Contains("at least 4", Submit(3, 0.25m).Refusal!.Message);
        Assert.Equal(400, Submit(12, 0.5m, accept: false).Refusal!.Status);
        Assert.Equal(402, Submit(12, 0.5m, accept: false, unpaid: true).Refusal!.Status);
        Assert.Equal(400, Submit(12, 0.5m, steer: new ProviderSteer("vendor", false)).Refusal!.Status);
        registry.IsCommunityGroup = _ => true;
        Assert.Equal(400, Submit(12, 0.5m).Refusal!.Status);
        Assert.Empty(sent.ByOwner);
    }

    [Fact]
    public async Task TheOperatorsOwnNodeTakesAnyNumber()
    {
        Node("own", null);
        Node("one", NewAccount());
        var (batch, refusal) = Submit(12, 0.1m);
        Assert.Null(refusal);
        await EndOf(batch!);
        Assert.True(sent.ByOwner.Values.All(p => p.Count <= 1));
        Assert.True(sent.AtHome >= 11);
    }

    // ------------------------------------------------------------------ a document

    [Fact]
    public void ADocumentIsCutBetweenParagraphsIntoNearEqualPartsThatLoseNothing()
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 60).Select(i => $"Paragraph {i}. " + new string((char)('a' + i % 26), 90) + "."));
        var parts = DocumentParts.Split(text, 1000, 0.34m);

        Assert.Equal(0, parts.Count % 3);
        Assert.Equal(text, string.Concat(parts.Select((p, i) => p.Text + (i == parts.Count - 1 ? "" : p.Break))));
        Assert.All(parts, p => Assert.StartsWith("Paragraph", p.Text));
        Assert.All(parts, p => Assert.InRange(p.Text.Length, 400, 1500));
    }

    [Theory]
    [InlineData("One two three four five six seven eight nine ten.")]
    [InlineData("nospacesatallinthistextwhichgoesonandonandon")]
    [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀")]
    [InlineData("a\r\n\r\nb\r\n\r\nc\r\n\r\nd")]
    public void AnyTextIsCutWithoutLosingACharacterOrSplittingOne(string text)
    {
        var parts = DocumentParts.Split(text, 10, 0.5m);
        static string Bare(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
        Assert.True(parts.Count >= 2);
        Assert.Equal(Bare(text), Bare(string.Concat(parts.Select(p => p.Text))));
        Assert.All(parts, p => Assert.False(char.IsLowSurrogate(p.Text[0]) || char.IsHighSurrogate(p.Text[^1])));
    }

    private async Task<(int Status, JsonElement Body)> Document(ScatterRequest request, bool accept = true, CommunityScatterOptions? options = null)
    {
        var admission = new AdmissionControl();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(Options.Create(new CommunityOptions { Scatter = options ?? new CommunityScatterOptions { WaitSeconds = 1 } }))
            .AddSingleton<INodeRegistry>(registry).AddSingleton<InferHub.Coordinator.Services.IRouter>(Router()).AddSingleton<IDispatcher>(sent)
            .AddSingleton<IProviderDispatcher>(vendor).AddSingleton(new Metrics()).AddSingleton(admission)
            .AddSingleton(TestUsage.Meter(admission: admission)).AddSingleton(TestUsage.Queue(registry))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();
        http.Items[typeof(CommunityConsent.Word)] = new CommunityConsent.Word(accept);
        using var consent = CommunityConsent.Enter(accept);
        await (await DocumentScatter.HandleAsync(request, http, CancellationToken.None)).ExecuteAsync(http);
        return (http.Response.StatusCode, JsonSerializer.Deserialize<JsonElement>(((MemoryStream)http.Response.Body).ToArray()));
    }

    private static string Text(int paragraphs) => string.Join("\n\n", Enumerable.Range(0, paragraphs).Select(i => $"P{i:00} " + new string('x', 296)));

    [Fact]
    public async Task ADocumentsPartsGoToDifferentAccountsAndTheAnswersComeBackInItsOrder()
    {
        Node("one", NewAccount());
        Node("two", NewAccount());
        Node("three", NewAccount());
        sent.Answer = prompt => prompt.Split("\n\n", 2)[1].ToUpperInvariant();

        var (status, body) = await Document(new ScatterRequest("llama3", "Upper-case this.", Text(12), 0.34m, 300));

        Assert.Equal(200, status);
        Assert.Equal(Text(12).ToUpperInvariant(), body.GetProperty("response").GetString());
        var scatter = body.GetProperty("scatter");
        Assert.Equal(3, sent.ByOwner.Count);
        Assert.All(sent.ByOwner.Values, p => Assert.True(p.Count <= scatter.GetProperty("limit").GetInt32()));
        Assert.DoesNotContain("ih1", body.GetRawText());
    }

    [Fact]
    public async Task CombiningRunsOnTheOperatorsOwnNodeOrTheDocumentIsRefusedFirst()
    {
        Node("one", NewAccount());
        Node("two", NewAccount());
        var request = new ScatterRequest("llama3", "Summarise.", Text(4), 0.5m, 300, Combine: "Merge these.");

        var (status, body) = await Document(request);
        Assert.Equal(503, status);
        Assert.Contains("own nodes", body.GetProperty("error").GetString());
        Assert.Empty(sent.ByOwner);

        Node("own", null, "home-model");
        sent.Answer = prompt => prompt.StartsWith("Merge", StringComparison.Ordinal) ? "merged" : "part";
        (status, body) = await Document(request with { CombineModel = "home-model" });
        Assert.Equal((200, "merged", true), (status, body.GetProperty("response").GetString(), body.GetProperty("combined").GetBoolean()));
        Assert.Equal(["own"], sent.Jobs.Where(j => j.Prompt.StartsWith("Merge", StringComparison.Ordinal)).Select(j => j.Node).ToArray());
    }

    [Fact]
    public async Task APartThatFailsTwiceFailsTheDocumentAndGivesWhatWasAnswered()
    {
        Node("one", NewAccount());
        Node("two", NewAccount());
        sent.Answer = prompt => prompt.Contains("P03") ? null : "fine";
        var (status, body) = await Document(new ScatterRequest("llama3", "Read.", Text(4), 0.5m, 300), options: new CommunityScatterOptions { WaitSeconds = 1, Parallel = 1 });

        Assert.True(status >= 500);
        Assert.Contains("the engine broke", body.GetProperty("error").GetString());
        Assert.Equal("fine", body.GetProperty("parts")[0].GetProperty("response").GetString());
    }

    [Fact]
    public async Task WhatADocumentMustBeIsSaidBeforeAnythingIsSent()
    {
        Node("one", NewAccount());
        var good = new ScatterRequest("llama3", "Read.", Text(4));
        Assert.Equal(403, (await Document(good, accept: false)).Status);
        Assert.Equal(400, (await Document(good with { Instruction = " " })).Status);
        Assert.Equal(400, (await Document(good with { MaxShare = 0.9m })).Status);
        Assert.Equal(400, (await Document(good with { PartChars = 10 })).Status);
        Assert.Equal(400, (await Document(good with { Document = "x" })).Status);
        Assert.Equal(413, (await Document(good, options: new CommunityScatterOptions { MaxDocumentChars = 100 })).Status);
        Assert.Equal(503, (await Document(good)).Status); // one account, and half is the most
        Assert.Empty(sent.ByOwner);
    }

    // ------------------------------------------------------------------ the header and the settings

    [Theory]
    [InlineData("/v1/batches", "0.25", 200)]
    [InlineData("/v1/files", "on", 200)] // an SDK sends its default headers with the upload too
    [InlineData("/api/community/scatter", "on", 200)]
    [InlineData("/v1/chat/completions", "on", 400)]
    [InlineData("/api/embed", "0.25", 400)]
    [InlineData("/v1/batches", "0.9", 400)]
    [InlineData("/v1/batches", "yes please", 400)]
    public async Task TheHeaderIsTakenWhereWorkIsSplitAndRefusedEverywhereElse(string path, string value, int expected)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        http.Request.Method = "POST";
        http.Request.Path = path;
        http.Request.Headers[CommunityScatter.Header] = value;
        http.Response.Body = new MemoryStream();
        decimal? share = null;
        await new CommunityConsentMiddleware(c => { share = CommunityConsent.ScatterOf(c); return Task.CompletedTask; }).InvokeAsync(http);

        Assert.Equal(expected, http.Response.StatusCode);
        Assert.Equal(expected == 200 ? value == "on" ? 0.5m : 0.25m : null, share);
    }

    [Fact]
    public void TheSettingsAreCheckedEvenWithThePointsOff()
    {
        var validator = new CommunityOptionsValidator(new ConfigurationBuilder().Build());
        Assert.True(validator.Validate(null, new CommunityOptions()).Succeeded);
        var bad = validator.Validate(null, new CommunityOptions { Scatter = new CommunityScatterOptions { MaxShare = 0.8m, PartChars = 5, Parallel = 0, WaitSeconds = 0, MaxDocumentChars = 0 } });
        Assert.Equal(5, bad.Failures!.Count());
    }

    // ------------------------------------------------------------------ fakes

    /// <summary>Takes the part as the real dispatcher does, and remembers who was sent what.</summary>
    private sealed class Recorder(NodeRegistry registry) : IDispatcher
    {
        private readonly List<(string Node, string? Owner, string Prompt)> jobs = [];

        public Func<string, string?> Answer { get; set; } = _ => "ok";

        public (string Node, string? Owner, string Prompt)[] Jobs { get { lock (jobs) { return [.. jobs]; } } }

        public Dictionary<string, HashSet<string>> ByOwner =>
            Jobs.Where(j => j.Owner is not null).GroupBy(j => j.Owner!).ToDictionary(g => g.Key, g => g.Select(j => j.Prompt).ToHashSet());

        public int AtHome => Jobs.Count(j => j.Owner is null);

        public async Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            CommunityScatter.Take(registry, node);
            var prompt = JsonDocument.Parse(job.RequestJson).RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;

            lock (jobs)
            {
                jobs.Add((node.NodeId, registry.Snapshot(DateTimeOffset.UtcNow).First(n => n.NodeId == node.NodeId).Community?.Account, prompt));
            }

            await Task.Delay(5, cancellationToken);
            return Answer(prompt) is { } answer
                ? new InferenceResult(job.JobId, true, JsonSerializer.Serialize(new { model = "m", message = new { role = "assistant", content = answer }, done = true, prompt_eval_count = 3, eval_count = 1 }), null)
                : new InferenceResult(job.JobId, false, null, "the engine broke");
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool Complete(InferenceResult result) => throw new NotSupportedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotSupportedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotSupportedException();
    }

    private sealed class NoVendor : IProviderDispatcher
    {
        public System.Collections.Concurrent.ConcurrentBag<ProviderSteer> Steers { get; } = [];

        public ProviderDecision Decide(string model, bool hasCapableNode, ProviderSteer steer)
        {
            Steers.Add(steer);
            return ProviderDecision.No;
        }

        public Task<ProviderResult> DispatchAsync(string kind, string rawJson, string model, bool stream, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no vendor may be asked");
    }
}
