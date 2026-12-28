using InferHub.Shared.Batches;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Vector;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 161. A batch through the real <see cref="InferHub.Coordinator.Endpoints.InferenceCore"/>, the real queue and the
/// real registry, over a dispatcher the test answers: what a file must be, what a line does with "not now", what the output
/// and error files hold, and that the hub keeps nothing it should not. The wire and a real node are <c>BatchMeshTests</c>.
/// </summary>
public class BatchTests
{
    private const string Secret = "a prompt nobody may log";

    private static string Line(string id, string model = "llama3", string url = "/v1/chat/completions") =>
        $$$"""{"custom_id":"{{{id}}}","method":"POST","url":"{{{url}}}","body":{"model":"{{{model}}}","messages":[{"role":"user","content":"{{{Secret}}}"}]}}""";

    private static byte[] File(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");

    [Fact]
    public void AFileIsCheckedLineByLineAndEveryProblemIsNamedWithItsLine()
    {
        var (lines, errors) = BatchRegistry.Parse(File(
            Line("a"),
            "not json",
            Line("a"),
            """{"custom_id":"b","method":"GET","url":"/v1/chat/completions","body":{"model":"x"}}""",
            Line("c", url: "/v1/completions"),
            """{"custom_id":"d","method":"POST","url":"/v1/chat/completions","body":{"messages":[]}}""",
            """{"method":"POST","url":"/v1/chat/completions","body":{"model":"x"}}"""), "/v1/chat/completions", 100);

        Assert.Single(lines);
        Assert.Equal(
            [(2, "invalid_json_line"), (3, "duplicate_custom_id"), (4, "invalid_request"), (5, "mismatched_endpoint"), (6, "missing_required_parameter"), (7, "missing_required_parameter")],
            errors.Select(e => (e.Line!.Value, e.Code)).ToArray());
    }

    [Fact]
    public void MoreLinesThanABatchHoldsIsAnErrorAndAnEmptyFileIsToo()
    {
        Assert.Contains(BatchRegistry.Parse(File(Line("a"), Line("b"), Line("c")), "/v1/chat/completions", 2).Errors, e => e.Code == "too_many_requests");
        Assert.Contains(BatchRegistry.Parse(File("", "  "), "/v1/chat/completions", 2).Errors, e => e.Code == "empty_file");
    }

    [Fact]
    public async Task ABadFileIsABatchCreatedFailedWithItsErrorsAndNothingIsSent()
    {
        var harness = new Harness();
        var (batch, refusal) = harness.Create(File(Line("a"), "{"));

        Assert.Null(refusal);
        Assert.Equal(BatchVocabulary.Failed, batch!.Status);
        Assert.NotNull(batch.FailedAt);
        Assert.Equal(2, Assert.Single(batch.Errors).Line);
        await Task.Delay(100);
        Assert.Equal(0, harness.Dispatcher.Dispatches);
    }

    [Fact]
    public async Task EveryLineIsAnsweredAndTheFilesKeepTheInputsOrder()
    {
        var harness = new Harness();
        var (batch, _) = harness.Create(File(Line("first"), Line("missing", model: "nobody-has-this"), Line("third")));

        await WaitForAsync(() => batch!.IsTerminal);

        Assert.Equal(BatchVocabulary.Completed, batch!.Status);
        Assert.Equal((3, 2, 1), (batch.Total, batch.CompletedCount, batch.FailedCount));

        var output = harness.Lines(batch.OutputFileId!);
        Assert.Equal(["first", "third"], output.Select(l => l.GetProperty("custom_id").GetString()).ToArray());
        var response = output[0].GetProperty("response");
        Assert.Equal(200, response.GetProperty("status_code").GetInt32());
        Assert.StartsWith("req_", response.GetProperty("request_id").GetString());
        Assert.Equal("chat.completion", response.GetProperty("body").GetProperty("object").GetString());
        Assert.Equal("ok", response.GetProperty("body").GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, output[0].GetProperty("error").ValueKind);

        var failed = Assert.Single(harness.Lines(batch.ErrorFileId!));
        Assert.Equal("missing", failed.GetProperty("custom_id").GetString());
        Assert.Equal(404, failed.GetProperty("response").GetProperty("status_code").GetInt32());
        Assert.Equal("model_not_found", failed.GetProperty("response").GetProperty("body").GetProperty("error").GetProperty("code").GetString());

        // A line runs on the batch's own clock, not on Dispatcher:TimeoutSeconds.
        Assert.Equal("Batches:LineDeadlineSeconds", harness.Dispatcher.Deadline!.Value.Source);
        Assert.Equal(TimeSpan.FromSeconds(3600), harness.Dispatcher.Deadline.Value.Timeout);
    }

    [Fact]
    public async Task NoMoreThanParallelLinesAreInFlightAtOnce()
    {
        var harness = new Harness(new BatchesOptions { Parallel = 2 }, hold: true);
        var (batch, _) = harness.Create(File(Enumerable.Range(0, 6).Select(i => Line($"l{i}")).ToArray()));

        await WaitForAsync(() => harness.Dispatcher.Running == 2);
        await Task.Delay(150);
        Assert.Equal(2, harness.Dispatcher.Running);
        Assert.Equal(BatchVocabulary.InProgress, batch!.Status);

        harness.Dispatcher.Release();
        await WaitForAsync(() => batch.IsTerminal);

        Assert.Equal(6, batch.CompletedCount);
        Assert.Equal(2, harness.Dispatcher.MostAtOnce);
    }

    [Fact]
    public async Task ALineWaitsOutAFullFleetInsteadOfFailing()
    {
        var harness = new Harness(maxConcurrency: 1);
        harness.Registry.IncrementInFlight("conn-a");
        var (batch, _) = harness.Create(File(Line("a")));

        await Task.Delay(300);
        Assert.Equal(0, harness.Dispatcher.Dispatches);
        Assert.Equal(BatchVocabulary.InProgress, batch!.Status);

        harness.Registry.DecrementInFlight("conn-a");
        await WaitForAsync(() => batch.IsTerminal, seconds: 15);

        Assert.Equal(1, batch.CompletedCount);
    }

    [Fact]
    public async Task WhenTheWindowEndsTheUnansweredLinesAreExpiredAndWhatWasAnsweredIsKept()
    {
        var harness = new Harness(new BatchesOptions { WindowSeconds = 1, Parallel = 1 }, hold: true);
        var (batch, _) = harness.Create(File(Line("a"), Line("b")));

        await WaitForAsync(() => batch!.IsTerminal, seconds: 10);

        Assert.Equal(BatchVocabulary.Expired, batch!.Status);
        Assert.NotNull(batch.ExpiredAt);
        Assert.Null(batch.OutputFileId);
        var errors = harness.Lines(batch.ErrorFileId!);
        Assert.Equal(["a", "b"], errors.Select(l => l.GetProperty("custom_id").GetString()).ToArray());
        Assert.All(errors, l => Assert.Equal("batch_expired", l.GetProperty("error").GetProperty("code").GetString()));
        Assert.All(errors, l => Assert.Equal(JsonValueKind.Null, l.GetProperty("response").ValueKind));
    }

    [Fact]
    public async Task ACancelStopsTheLinesInFlightAndStartsNoOther()
    {
        var harness = new Harness(new BatchesOptions { Parallel = 1 }, hold: true);
        var (batch, _) = harness.Create(File(Line("a"), Line("b"), Line("c")));
        await WaitForAsync(() => harness.Dispatcher.Running == 1);

        Assert.True(harness.Batches.Cancel(batch!));
        Assert.False(harness.Batches.Cancel(batch!));
        await WaitForAsync(() => batch.IsTerminal);

        Assert.Equal(BatchVocabulary.Cancelled, batch.Status);
        Assert.NotNull(batch.CancellingAt);
        Assert.Equal(1, harness.Dispatcher.Dispatches);
        Assert.All(harness.Lines(batch.ErrorFileId!), l => Assert.Equal("batch_cancelled", l.GetProperty("error").GetProperty("code").GetString()));
    }

    [Fact]
    public async Task AnEmbeddingLineOutsideItsSubmittersAllowlistIsA404AndIsNeverSent()
    {
        // Phase 167: a line takes the door /v1/embeddings takes.
        var harness = new Harness();
        var client = new ResolvedClient("team-a", new ClientLimits { AllowedModels = ["llama3"] });
        var file = harness.Batches.Upload(client.Id, "batch", "e.jsonl", File(
            """{"custom_id":"e1","method":"POST","url":"/v1/embeddings","body":{"model":"nomic","input":"x"}}""")).File!;
        var (batch, _) = harness.Batches.Create(TestUsage.Context(harness.Registry, client), file.Id, "/v1/embeddings", "24h", null, default);

        await WaitForAsync(() => batch!.IsTerminal);

        Assert.Equal(1, batch!.FailedCount);
        Assert.Null(harness.Embeddings.AttributedTo);
        var response = Assert.Single(harness.Lines(batch.ErrorFileId!, client.Id)).GetProperty("response");
        Assert.Equal(404, response.GetProperty("status_code").GetInt32());
        Assert.Equal("model_not_found", response.GetProperty("body").GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnEmbeddingLineIsTheSubmittersUsageNotAnonymous()
    {
        var harness = new Harness();
        var client = new ResolvedClient("team-a", null);
        var file = harness.Batches.Upload(client.Id, "batch", "e.jsonl", File(
            """{"custom_id":"e1","method":"POST","url":"/v1/embeddings","body":{"model":"nomic","input":"x"}}""")).File!;
        var (batch, _) = harness.Batches.Create(TestUsage.Context(harness.Registry, client), file.Id, "/v1/embeddings", "24h", null, default);

        await WaitForAsync(() => batch!.IsTerminal);

        Assert.Equal(1, batch!.CompletedCount);
        Assert.Equal("team-a", harness.Embeddings.AttributedTo);
        var body = Assert.Single(harness.Lines(batch.OutputFileId!, client.Id)).GetProperty("response").GetProperty("body");
        Assert.Equal("list", body.GetProperty("object").GetString());
        Assert.Equal(3, body.GetProperty("data")[0].GetProperty("embedding").GetArrayLength());
    }

    [Fact]
    public void AFileOrABatchIsItsSubmittersAndAnotherClientsIdIsNotFound()
    {
        var harness = new Harness();
        var file = harness.Batches.Upload("team-a", "batch", "f.jsonl", File(Line("a"))).File!;

        Assert.NotNull(harness.Batches.FindFile(file.Id, "team-a"));
        Assert.Null(harness.Batches.FindFile(file.Id, "team-b"));

        var (_, refusal) = harness.Batches.Create(TestUsage.Context(harness.Registry, new ResolvedClient("team-b", null)), file.Id, "/v1/chat/completions", "24h", null, default);
        Assert.Equal(404, refusal!.Status);
    }

    [Theory]
    [InlineData("assistants", null, null, 400)]
    [InlineData("batch", "/v1/images/generations", "24h", 400)]
    [InlineData("batch", "/v1/chat/completions", "1h", 400)]
    public void WhatACreateAndAnUploadRefuse(string purpose, string? endpoint, string? window, int status)
    {
        var harness = new Harness();
        var (file, refused) = harness.Batches.Upload("anonymous", purpose, "f.jsonl", File(Line("a")));

        if (file is null)
        {
            Assert.Equal(status, refused!.Status);
            Assert.Equal("purpose", refused.Param);
            return;
        }

        var (_, refusal) = harness.Batches.Create(TestUsage.Context(harness.Registry), file.Id, endpoint, window, null, default);
        Assert.Equal(status, refusal!.Status);
    }

    [Fact]
    public void AnUploadPastTheStoredBytesIsRefusedAndNothingIsDroppedToMakeRoom()
    {
        var harness = new Harness(new BatchesOptions { MaxFileBytes = 1000, MaxStoredBytes = 1000 });
        var first = harness.Batches.Upload("anonymous", "batch", "a.jsonl", new byte[600]).File!;
        var (second, refusal) = harness.Batches.Upload("anonymous", "batch", "b.jsonl", new byte[600]);

        Assert.Null(second);
        Assert.Equal(503, refusal!.Status);
        Assert.Contains("Batches:MaxStoredBytes", refusal.Message);
        Assert.NotNull(harness.Batches.FindFile(first.Id, "anonymous"));

        harness.Batches.DeleteFile(first);
        Assert.Equal(0, harness.Batches.StoredBytes);
        Assert.NotNull(harness.Batches.Upload("anonymous", "batch", "b.jsonl", new byte[600]).File);
    }

    [Fact]
    public void AClientHasAtMostItsActiveBatches()
    {
        var harness = new Harness(new BatchesOptions { MaxActivePerClient = 1 }, hold: true);
        harness.Create(File(Line("a")));
        var (_, refusal) = harness.Create(File(Line("b")));

        Assert.Equal(429, refusal!.Status);
        harness.Dispatcher.Release();
    }

    [Fact]
    public async Task FilesAndFinishedBatchesGoAfterTheWindow()
    {
        var clock = new MovableClock();
        var harness = new Harness(clock: clock);
        var (batch, _) = harness.Create(File(Line("a")));
        await WaitForAsync(() => batch!.IsTerminal);

        harness.Batches.Sweep();
        Assert.NotNull(harness.Batches.Find(batch!.Id, "anonymous"));

        clock.Advance(TimeSpan.FromSeconds(86_401));
        harness.Batches.Sweep();

        Assert.Null(harness.Batches.Find(batch.Id, "anonymous"));
        Assert.Null(harness.Batches.FindFile(batch.OutputFileId!, "anonymous"));
        Assert.Equal(0, harness.Batches.StoredBytes);
    }

    [Fact]
    public async Task NoPromptAndNoAnswerReachesTheLog()
    {
        var logs = new CapturingLoggerProvider();
        var harness = new Harness(logger: logs);
        var (batch, _) = harness.Create(File(Line("a"), Line("b", model: "nobody-has-this")));
        await WaitForAsync(() => batch!.IsTerminal);

        Assert.True(logs.Contains(batch!.Id));
        Assert.False(logs.Contains(Secret));
        Assert.False(logs.Contains("\"ok\""));
    }

    [Theory]
    [InlineData("essential", "background", "background")]
    [InlineData("normal", "background", "background")]
    [InlineData("background", "normal", "background")]
    [InlineData("essential", "normal", "normal")]
    public void ALineRunsAtTheBatchsClassOrTheClientsIfLowerNeverHigher(string client, string batch, string expected)
    {
        var registry = new NodeRegistry();
        var gate = new PriorityGate(registry, Options.Create(new PriorityOptions { Enabled = true }), Microsoft.Extensions.Logging.Abstractions.NullLogger<PriorityGate>.Instance);
        var context = TestUsage.Context(registry) with { Priority = gate, PriorityClass = client };

        Assert.Equal(expected, BatchRegistry.LineContext(context, new BatchesOptions { Priority = batch }).PriorityClass);

        // Priority off: nothing is classed, as for every other request.
        Assert.Equal("normal", BatchRegistry.LineContext(TestUsage.Context(registry), new BatchesOptions()).PriorityClass);
    }

    [Fact]
    public void TheValidatorRefusesEssentialAndAStoreSmallerThanAFile()
    {
        var result = new BatchesOptionsValidator().Validate(null, new BatchesOptions { Priority = "essential", MaxStoredBytes = 10, MaxFileBytes = 20, Parallel = 0 });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Batches:Priority"));
        Assert.Contains(result.Failures!, f => f.Contains("Batches:MaxStoredBytes"));
        Assert.Contains(result.Failures!, f => f.Contains("Batches:Parallel"));
        Assert.True(new BatchesOptionsValidator().Validate(null, new BatchesOptions()).Succeeded);
    }

    private static async Task WaitForAsync(Func<bool> predicate, int seconds = 5)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);

        while (!predicate() && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.True(predicate(), "timed out");
    }

    internal sealed class Harness
    {
        public Harness(BatchesOptions? options = null, bool hold = false, int? maxConcurrency = null, TimeProvider? clock = null, ILoggerProvider? logger = null, IBatchArchive? archive = null)
        {
            Registry.Upsert("conn-a", new NodeRegistration("node-a", "node-a", "http://localhost:11434/", "3.122.0", null, maxConcurrency), DateTimeOffset.UtcNow);
            Registry.ReportModels("conn-a", new NodeModels("node-a", [new ModelInfo("llama3", null, null)], DateTimeOffset.UtcNow), DateTimeOffset.UtcNow);
            Dispatcher = new BlockingDispatcher(hold);

            using var factory = LoggerFactory.Create(b =>
            {
                if (logger is not null)
                {
                    b.AddProvider(logger);
                }
            });

            Batches = new BatchRegistry(
                Options.Create(options ?? new BatchesOptions()),
                new ModelRouter(),
                Registry,
                Dispatcher,
                new NoProvider(),
                Embeddings,
                new Metrics(),
                factory.CreateLogger<BatchRegistry>(),
                clock,
                archive);
        }

        public NodeRegistry Registry { get; } = new();

        public BlockingDispatcher Dispatcher { get; }

        public AttributingEmbeddings Embeddings { get; } = new();

        public BatchRegistry Batches { get; }

        public (Batch? Batch, BatchRefusal? Refusal) Create(byte[] bytes)
        {
            var file = Batches.Upload("anonymous", "batch", "in.jsonl", bytes).File!;
            return Batches.Create(TestUsage.Context(Registry, queueOptions: new QueueOptions { MaxWaitSeconds = 0 }), file.Id, "/v1/chat/completions", "24h", null, default);
        }

        public JsonElement[] Lines(string fileId, string client = "anonymous") => Encoding.UTF8.GetString(Batches.FindFile(fileId, client)!.Bytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

        /// <summary>The router's answer for a model the node holds, and none for any other — the 404 path is InferenceCore's own.</summary>
        private sealed class ModelRouter : InferHub.Coordinator.Services.IRouter
        {
            public RoutableNode? Route(string model, string? conversationKey = null, string? excludeConnectionId = null, string? capability = null, bool requireStreamedAttachments = false, bool requireStreamedSpeech = false, IReadOnlySet<string>? excludeNodeIds = null)
                => model == "llama3" || model == "nomic" ? new RoutableNode("conn-a", "node-a", "alpha") : null;
        }
    }

    internal sealed class BlockingDispatcher(bool hold) : IDispatcher
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int dispatches, running, mostAtOnce;

        public int Dispatches => Volatile.Read(ref dispatches);

        public int Running => Volatile.Read(ref running);

        public int MostAtOnce => Volatile.Read(ref mostAtOnce);

        public DispatchDeadline? Deadline { get; private set; }

        public void Release() => released.TrySetResult();

        /// <summary>What a dispatch throws from now on, as a node connection closing does.</summary>
        public Exception? FailWith { get; set; }

        public async Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref dispatches);
            Deadline = DispatchDeadlineScope.Current;

            if (job.Kind == "embed")
            {
                return new InferenceResult(job.JobId, true, """{"model":"nomic","embeddings":[[0.1,0.2,0.3]]}""", null);
            }

            var now = Interlocked.Increment(ref running);
            int seen;

            while (now > (seen = Volatile.Read(ref mostAtOnce)) && Interlocked.CompareExchange(ref mostAtOnce, now, seen) != seen)
            {
            }

            try
            {
                if (hold)
                {
                    await released.Task.WaitAsync(cancellationToken);
                }

                if (FailWith is { } failure)
                {
                    throw failure;
                }

                return new InferenceResult(job.JobId, true,
                    """{"model":"llama3","message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop","prompt_eval_count":3,"eval_count":1}""", null);
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        }

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new InvalidOperationException("a batch line is answered whole");

        public bool Complete(InferenceResult result) => throw new NotImplementedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotImplementedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotImplementedException();
    }

    internal sealed class AttributingEmbeddings : IEmbeddingDispatcher
    {
        public string? AttributedTo { get; private set; }

        public Task<string> DispatchEmbedAsync(string rawJson, string? modelOverride, CancellationToken cancellationToken)
        {
            AttributedTo = EmbeddingAttribution.Client?.Id;
            return Task.FromResult("""{"model":"nomic","embeddings":[[0.1,0.2,0.3]]}""");
        }

        public Task<float[]> EmbedSingleAsync(string text, string? model, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    private sealed class NoProvider : IProviderDispatcher
    {
        public ProviderDecision Decide(string model, bool hasCapableNode, ProviderSteer steer) => ProviderDecision.No;

        public Task<ProviderResult> DispatchAsync(string kind, string rawJson, string model, bool stream, CancellationToken cancellationToken)
            => throw new InvalidOperationException("must not be called");
    }

    private sealed class MovableClock : TimeProvider
    {
        private TimeSpan offset;

        public void Advance(TimeSpan by) => offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
