using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Jobs;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 157. A text job that outlives its hub, under <c>Jobs:Persistence=file</c>: "a restart" is a second registry over
/// the same directory, as a new process would be. What comes back, what does not, and what is never on the disk.
/// </summary>
public class TextJobArchiveTests
{
    private const string Prompt = "a prompt nobody may write down";
    private const string Chat = """{"model":"llama3","messages":[{"role":"user","content":"a prompt nobody may write down"}],"stream":true}""";
    private static readonly TextJobIdempotency Submission = new("key-hash", "request-hash");

    [Fact]
    public async Task ASucceededJobAndItsAnswerAreThereAfterARestart()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var before = new Harness(directory.Path);
        var job = before.Submit();
        await WaitForAsync(() => before.Dispatcher.Dispatches == 1);

        before.Dispatcher.Stream.TryWrite(Piece(job, """{"model":"llama3","message":{"role":"assistant","content":"the kept "},"done":false}"""));
        before.Dispatcher.Stream.TryWrite(Piece(job, """{"model":"llama3","message":{"role":"assistant","content":"answer"},"done":true,"done_reason":"stop","eval_count":2,"eval_duration":1000000000,"prompt_eval_count":7}""", done: true));
        await WaitForAsync(() => Archived(directory.Path, job));

        var after = new Harness(directory.Path);
        var back = after.Jobs.Find(job.Id, ResolvedClient.Anonymous.Id);

        Assert.NotNull(back);
        Assert.Equal(TextJobStatus.Succeeded, back!.Status);
        Assert.Equal("node-a", back.NodeId);
        Assert.Equal(2, back.Tokens);
        Assert.Equal(job.CreatedAt, back.CreatedAt);
        Assert.Equal(TextJobPersistence.File, after.Jobs.Persistence);
        Assert.Equal(0, after.Dispatcher.Dispatches);

        using var result = JsonDocument.Parse(back.ResultJson());
        Assert.Equal("the kept answer", result.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.True(result.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal(7, result.RootElement.GetProperty("prompt_eval_count").GetInt32());

        // Somebody else's id is still the 404 of an id that never existed (25 D4).
        Assert.Null(after.Jobs.Find(job.Id, "somebody-else"));
    }

    [Fact]
    public async Task AJobTheRestartInterruptedComesBackFailedAndIsNeverSentAgain()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var before = new Harness(directory.Path);
        var running = before.Submit(Submission);
        await WaitForAsync(() => before.Dispatcher.Dispatches == 1);
        before.Dispatcher.Stream.TryWrite(Piece(running, """{"message":{"role":"assistant","content":"half an answer"},"done":false}"""));
        await WaitForAsync(() => running.Pieces == 1);

        var after = new Harness(directory.Path);
        var back = after.Submit(Submission);

        Assert.Equal(running.Id, back.Id);
        Assert.Equal(TextJobStatus.Failed, back.Status);
        Assert.Equal(TextJobStatus.HubRestarted, back.ErrorCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, back.ErrorStatus);
        Assert.Contains("not sent again", back.ErrorMessage);
        Assert.Contains("restarted while this job was running", back.ErrorMessage);
        Assert.Contains("new Idempotency-Key", back.ErrorMessage);
        Assert.Equal("node-a", back.NodeId);
        Assert.NotNull(back.CompletedAt);
        Assert.DoesNotContain("half an answer", back.ResultJson());

        // Never dispatched by the hub that read it back — there is nothing to send.
        await Task.Delay(200);
        Assert.Equal(0, after.Dispatcher.Dispatches);

        // And what it now is was written back: a third start reads a failed job, not an unfinished one.
        var third = new Harness(directory.Path);
        Assert.Equal(TextJobStatus.HubRestarted, third.Jobs.Find(running.Id, ResolvedClient.Anonymous.Id)!.ErrorCode);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.answer.json"));
    }

    [Fact]
    public async Task AJobKeyIsClientScopedAndCanBeReusedAfterRetention()
    {
        var clock = new MovableClock();
        var harness = new Harness(null, new JobsOptions { RetentionSeconds = 1 }, clock);
        var first = harness.Submit(Submission);
        var otherClient = ResolvedClient.Anonymous with { Id = "other" };
        var other = harness.Submit(Submission, otherClient);
        Assert.NotEqual(first.Id, other.Id);
        Assert.Equal(other.Id, harness.Submit(Submission, otherClient).Id);

        await WaitForAsync(() => harness.Dispatcher.Dispatches == 2);
        harness.Jobs.Cancel(first);
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.NotEqual(first.Id, harness.Submit(Submission).Id);
        Assert.Null(harness.Jobs.Find(first.Id, ResolvedClient.Anonymous.Id));
        harness.Jobs.Cancel(other);
    }

    [Fact]
    public async Task TheWindowIsAppliedOnLoadAndItsFilesGoWithIt()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var clock = new MovableClock();
        var before = new Harness(directory.Path, new JobsOptions { RetentionSeconds = 60 }, clock);
        var job = before.Submit();
        await WaitForAsync(() => before.Dispatcher.Dispatches == 1);
        before.Dispatcher.Stream.TryWrite(Piece(job, """{"message":{"role":"assistant","content":"old"},"done":true}""", done: true));
        await WaitForAsync(() => Archived(directory.Path, job));
        Assert.Equal(2, Directory.GetFiles(directory.Path).Length);

        // The hub was down longer than the window: the job is gone before the first request, from the disk as well.
        clock.Advance(TimeSpan.FromSeconds(61));
        var after = new Harness(directory.Path, new JobsOptions { RetentionSeconds = 60 }, clock);

        Assert.Null(after.Jobs.Find(job.Id, ResolvedClient.Anonymous.Id));
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task DeleteAndTheSweepTakeTheFilesAtOnce()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var clock = new MovableClock();
        var harness = new Harness(directory.Path, new JobsOptions { RetentionSeconds = 60 }, clock);

        var deleted = await harness.SucceedAsync();
        var swept = await harness.SucceedAsync();
        Assert.Equal(4, Directory.GetFiles(directory.Path).Length);

        harness.Jobs.Remove(deleted);
        Assert.Equal(2, Directory.GetFiles(directory.Path).Length);
        Assert.DoesNotContain(Directory.GetFiles(directory.Path), f => f.Contains(deleted.Id.ToString("N")));

        clock.Advance(TimeSpan.FromSeconds(61));
        harness.Jobs.Sweep();
        Assert.Null(harness.Jobs.Find(swept.Id, ResolvedClient.Anonymous.Id));
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task TheRequestIsOnNoFileAndTheAnswerOnlyInItsOwn()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var harness = new Harness(directory.Path);
        var queued = harness.Submit();

        // On arrival, before anything ran: a record, and the prompt nowhere in it.
        Assert.Single(Directory.GetFiles(directory.Path));
        await WaitForAsync(() => harness.Dispatcher.Dispatches == 1);
        harness.Dispatcher.Stream.TryWrite(Piece(queued, """{"message":{"role":"assistant","content":"the written answer"},"done":true}""", done: true));
        await WaitForAsync(() => Archived(directory.Path, queued));

        foreach (var file in Directory.GetFiles(directory.Path))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain(Prompt, text);
            Assert.DoesNotContain("messages", text);

            if (file.EndsWith(".answer.json", StringComparison.Ordinal))
            {
                Assert.Contains("the written answer", text);
            }
            else
            {
                Assert.DoesNotContain("the written answer", text);
            }
        }
    }

    [Fact]
    public async Task ASucceededRecordWhoseAnswerIsGoneSaysSo()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var job = await new Harness(directory.Path).SucceedAsync();

        File.Delete(Directory.GetFiles(directory.Path, "*.answer.json").Single());

        var back = new Harness(directory.Path).Jobs.Find(job.Id, ResolvedClient.Anonymous.Id)!;
        Assert.Equal(TextJobStatus.Failed, back.Status);
        Assert.Equal("answer_lost", back.ErrorCode);
        Assert.Equal(StatusCodes.Status410Gone, back.ErrorStatus);
    }

    [Fact]
    public async Task TheCapIsAppliedOnLoadKeepingTheNewest()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        var clock = new MovableClock();
        var harness = new Harness(directory.Path, clock: clock);
        var older = await harness.SucceedAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        var newer = await harness.SucceedAsync();

        var after = new Harness(directory.Path, new JobsOptions { MaxJobs = 1 }, clock);

        Assert.Null(after.Jobs.Find(older.Id, ResolvedClient.Anonymous.Id));
        Assert.NotNull(after.Jobs.Find(newer.Id, ResolvedClient.Anonymous.Id));
        Assert.Equal(2, Directory.GetFiles(directory.Path).Length);
    }

    [Fact]
    public void ByDefaultNothingIsWrittenOrCreated()
    {
        var path = Path.Combine(Path.GetTempPath(), $"inferhub-jobs-none-{Guid.NewGuid():N}");
        var archive = TextJobArchives.Create(new JobsOptions { DataDirectory = path });

        Assert.Same(NoTextJobArchive.Instance, archive);
        Assert.False(Directory.Exists(path));
        Assert.Equal(TextJobPersistence.None, new Harness(directory: null).Jobs.Persistence);
    }

    [Fact]
    public void AnUnknownPersistenceFailsStartupRatherThanMeaningNone()
    {
        var result = new JobsOptionsValidator().Validate(null, new JobsOptions { Persistence = "postgres" });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Jobs:Persistence"));
        Assert.True(new JobsOptionsValidator().Validate(null, new JobsOptions { Persistence = "FILE" }).Succeeded);
    }

    [Fact]
    public void ALeftoverWriteAndAnOrphanAnswerAreDeletedOnLoad()
    {
        using var directory = new ToolWorkerFixture.TempDirectory("inferhub-jobs");
        File.WriteAllText(Path.Combine(directory.Path, $"{Guid.NewGuid():N}.json.tmp"), "{");
        File.WriteAllText(Path.Combine(directory.Path, $"{Guid.NewGuid():N}.answer.json"), "{}");
        File.WriteAllText(Path.Combine(directory.Path, $"{Guid.NewGuid():N}.json"), "not json");

        var errors = new List<string>();
        var archive = new FileTextJobArchive(directory.Path, (message, _) => errors.Add(message));

        Assert.Empty(archive.Load());
        Assert.Single(Directory.GetFiles(directory.Path));
        Assert.Single(errors);
    }

    /// <summary>The job turns terminal a moment before the archive has written it: wait for the record to say succeeded.</summary>
    private static bool Archived(string directory, TextJob job)
    {
        var record = Path.Combine(directory, job.Id.ToString("N") + ".json");

        try
        {
            return job.IsTerminal && File.Exists(record) && File.ReadAllText(record).Contains("\"succeeded\"");
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static InferenceChunk Piece(TextJob job, string json, bool done = false) => new(job.Id, json, done);

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        for (var i = 0; i < 400 && !predicate(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(predicate(), "timed out");
    }

    private sealed class Harness
    {
        private readonly QueueOptions queue = new() { MaxWaitSeconds = 0 };

        private readonly string? directory;

        public Harness(string? directory, JobsOptions? options = null, TimeProvider? clock = null)
        {
            this.directory = directory;
            Registry.Upsert(
                "conn-a",
                new NodeRegistration("node-a", "node-a", "http://localhost:11434/", "3.118.0", null, null),
                DateTimeOffset.UtcNow);
            Registry.ReportModels(
                "conn-a",
                new NodeModels("node-a", [new ModelInfo("llama3", null, null)], DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow);

            var settings = options ?? new JobsOptions();

            if (directory is not null)
            {
                settings.Persistence = TextJobPersistence.File;
                settings.DataDirectory = directory;
            }

            Jobs = new TextJobRegistry(
                Options.Create(settings),
                new StubRouter(new RoutableNode("conn-a", "node-a", "alpha")),
                Registry,
                Dispatcher,
                new NoProvider(),
                new Metrics(),
                NullLogger<TextJobRegistry>.Instance,
                time: clock,
                archive: TextJobArchives.Create(settings));
        }

        public NodeRegistry Registry { get; } = new();

        public StreamDispatcher Dispatcher { get; } = new();

        public TextJobRegistry Jobs { get; }

        public TextJob Submit(TextJobIdempotency? idempotency = null, ResolvedClient? client = null) => Jobs.Submit(
            TestUsage.Context(Registry, client, queueOptions: queue), "chat", Chat, "llama3", conversationKey: null, default,
            idempotency: idempotency).Job!;

        /// <summary>One job to its answer, on a channel of its own.</summary>
        public async Task<TextJob> SucceedAsync()
        {
            var before = Dispatcher.Dispatches;
            var job = Submit();
            await WaitForAsync(() => Dispatcher.Dispatches == before + 1);
            Dispatcher.Stream.TryWrite(Piece(job, """{"message":{"role":"assistant","content":"ok"},"done":true}""", done: true));
            await WaitForAsync(() => directory is null || Archived(directory, job));
            return job;
        }
    }

    private sealed class MovableClock : TimeProvider
    {
        private TimeSpan offset;

        public void Advance(TimeSpan by) => offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private sealed class StubRouter(RoutableNode node) : InferHub.Coordinator.Services.IRouter
    {
        public RoutableNode? Route(string model, string? conversationKey = null, string? excludeConnectionId = null, string? capability = null, bool requireStreamedAttachments = false, bool requireStreamedSpeech = false, IReadOnlySet<string>? excludeNodeIds = null)
            => node;
    }

    private sealed class StreamDispatcher : IDispatcher
    {
        private int dispatches;

        public int Dispatches => Volatile.Read(ref dispatches);

        private Channel<InferenceChunk> channel = System.Threading.Channels.Channel.CreateUnbounded<InferenceChunk>();

        public ChannelWriter<InferenceChunk> Stream => Volatile.Read(ref channel).Writer;

        public Task<InferenceResult> DispatchAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
            => throw new NotImplementedException();

        public Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(RoutableNode node, InferenceJob job, CancellationToken cancellationToken)
        {
            JobWatch.Current?.Dispatched(node);
            var current = System.Threading.Channels.Channel.CreateUnbounded<InferenceChunk>();
            Volatile.Write(ref channel, current);
            cancellationToken.Register(() => current.Writer.TryComplete(new OperationCanceledException()));
            Interlocked.Increment(ref dispatches);
            return Task.FromResult(current.Reader);
        }

        public bool Complete(InferenceResult result) => throw new NotImplementedException();

        public bool WriteChunk(InferenceChunk chunk) => throw new NotImplementedException();

        public void FailForConnection(string connectionId, Exception? exception) => throw new NotImplementedException();
    }

    private sealed class NoProvider : IProviderDispatcher
    {
        public ProviderDecision Decide(string model, bool hasCapableNode, ProviderSteer steer) => ProviderDecision.No;

        public Task<ProviderResult> DispatchAsync(string kind, string rawJson, string model, bool stream, CancellationToken cancellationToken)
            => throw new InvalidOperationException("must not be called");
    }
}
