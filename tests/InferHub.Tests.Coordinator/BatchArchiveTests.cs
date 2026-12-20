using InferHub.Shared.Batches;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 162: <c>Batches:Persistence=file</c>. "The restart" is a second registry over the same directory, as 157's tests do:
/// an ended batch and its files are served again, a batch the restart caught comes back failed with the answers it had and is
/// never sent again, the window is applied on load, a delete unlinks, and no request is ever on the disk.
/// </summary>
public sealed class BatchArchiveTests : IDisposable
{
    private const string Secret = "a prompt nobody may log";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-batches-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Line(string id, string model = "llama3") =>
        $$$"""{"custom_id":"{{{id}}}","method":"POST","url":"/v1/chat/completions","body":{"model":"{{{model}}}","messages":[{"role":"user","content":"{{{Secret}}}"}]}}""";

    private static byte[] File(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");

    private FileBatchArchive Archive() => new(directory);

    private BatchTests.Harness Hub(bool hold = false, BatchesOptions? options = null, TimeProvider? clock = null) =>
        new(options, hold: hold, clock: clock, archive: Archive());

    [Fact]
    public async Task AnEndedBatchAndItsFilesAreServedAfterARestartAndTheInputIsNot()
    {
        var first = Hub();
        var input = first.Batches.Upload("anonymous", "batch", "in.jsonl", File(Line("a"), Line("b", model: "nobody-has-this"))).File!;
        var (batch, _) = first.Batches.Create(TestUsage.Context(first.Registry), input.Id, "/v1/chat/completions", "24h", null, default);
        // The status moves a moment before its record is written; the ended count moves after it.
        await WaitForAsync(() => first.Batches.Snapshot().Ended.Sum(e => e.Count) == 1);
        var output = first.Batches.FindFile(batch!.OutputFileId!, "anonymous")!.Bytes;

        var second = Hub();
        var restored = second.Batches.Find(batch.Id, "anonymous");

        Assert.NotNull(restored);
        Assert.Equal((BatchVocabulary.Completed, 2, 1, 1), (restored!.Status, restored.Total, restored.CompletedCount, restored.FailedCount));
        Assert.Equal(output, second.Batches.FindFile(batch.OutputFileId!, "anonymous")!.Bytes);
        Assert.NotNull(second.Batches.FindFile(batch.ErrorFileId!, "anonymous"));
        Assert.Null(second.Batches.FindFile(input.Id, "anonymous"));
        Assert.Null(second.Batches.Find(batch.Id, "someone-else"));
        Assert.Equal(0, second.Dispatcher.Dispatches);
        AssertNoRequestOnTheDisk();
    }

    [Fact]
    public async Task ABatchTheRestartCaughtComesBackFailedWithTheAnswersItHadAndIsNeverSentAgain()
    {
        // "first" is held at the node; "missing" is answered at once (404, a failed answer); "third" takes its place and is held too.
        var first = Hub(hold: true, options: new BatchesOptions { Parallel = 2 });
        var (batch, _) = first.Create(File(Line("first"), Line("missing", model: "nobody-has-this"), Line("third")));
        await WaitForAsync(() => batch!.FailedCount == 1 && first.Dispatcher.Running == 2);

        var second = Hub();
        var restored = second.Batches.Find(batch!.Id, "anonymous")!;

        Assert.Equal(BatchVocabulary.Failed, restored.Status);
        Assert.Equal(BatchVocabulary.HubRestarted, Assert.Single(restored.Errors).Code);
        Assert.Equal((3, 0, 3), (restored.Total, restored.CompletedCount, restored.FailedCount));
        Assert.Null(restored.OutputFileId);

        var errors = second.Lines(restored.ErrorFileId!);
        Assert.Equal(["first", "missing", "third"], errors.Select(l => l.GetProperty("custom_id").GetString()).ToArray());
        Assert.Equal(404, errors[1].GetProperty("response").GetProperty("status_code").GetInt32());
        Assert.Equal(BatchVocabulary.HubRestarted, errors[0].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(BatchVocabulary.HubRestarted, errors[2].GetProperty("error").GetProperty("code").GetString());

        await Task.Delay(200);
        Assert.Equal(0, second.Dispatcher.Dispatches);
        AssertNoRequestOnTheDisk();

        // Written back as ended: a third start reads a failed batch, and fails nothing twice.
        var third = Hub();
        Assert.Equal(BatchVocabulary.Failed, third.Batches.Find(batch.Id, "anonymous")!.Status);
        Assert.Equal(restored.ErrorFileId, third.Batches.Find(batch.Id, "anonymous")!.ErrorFileId);

        // The old process is let go only after the checks, and waited for, so nothing writes while the directory is removed.
        first.Dispatcher.Release();
        await WaitForAsync(() => batch.IsTerminal);
    }

    [Fact]
    public async Task AHubThatStopsGracefullyNeitherBurnsTheLinesLeftNorEndsTheBatch()
    {
        // Found on the published 3.123.0 image under `docker restart`: the node connections closed while the batch kept going,
        // and the lines it started then were kept as 404 model_not_found / 502 answers — and with time, the batch "completed".
        var first = Hub(hold: true, options: new BatchesOptions { Parallel = 2 });
        var (batch, _) = first.Create(File(Line("a"), Line("b"), Line("c"), Line("d")));
        await WaitForAsync(() => first.Dispatcher.Running == 2);

        first.Batches.HubStopping();
        first.Dispatcher.FailWith = new NodeDisconnectedException("conn-a", "node disconnected before returning a result");
        first.Dispatcher.Release();
        await WaitForAsync(() => first.Dispatcher.Running == 0);
        await Task.Delay(300);

        Assert.Equal(2, first.Dispatcher.Dispatches);
        Assert.False(batch!.IsTerminal);
        Assert.Equal(0, batch.FailedCount);

        var second = Hub();
        var restored = second.Batches.Find(batch.Id, "anonymous")!;
        Assert.Equal(BatchVocabulary.Failed, restored.Status);
        Assert.Equal(BatchVocabulary.HubRestarted, Assert.Single(restored.Errors).Code);
        var errors = second.Lines(restored.ErrorFileId!);
        Assert.Equal(["a", "b", "c", "d"], errors.Select(l => l.GetProperty("custom_id").GetString()).ToArray());
        Assert.All(errors, l => Assert.Equal(BatchVocabulary.HubRestarted, l.GetProperty("error").GetProperty("code").GetString()));
    }

    [Fact]
    public void AnInterruptedBatchKeepsItsAnswersInTheInputsOrderAndACancelAskedEndsCancelled()
    {
        var hub = Hub();
        var record = Record(BatchVocabulary.InProgress) with { CustomIds = ["a", "b", "c"] };
        ArchivedBatchAnswer[] answers =
        [
            new(3, "c", """{"custom_id":"c","response":{"status_code":200}}""", true),
            new(1, "a", """{"custom_id":"a","response":{"status_code":200}}""", true)
        ];

        var (failed, files) = hub.Batches.Interrupted(record, answers, "hub-a");

        Assert.Equal((BatchVocabulary.Failed, 2, 1), (failed.Status, failed.Completed, failed.Failed));
        Assert.Contains("'hub-a'", failed.Errors![0].Message);
        Assert.Null(failed.CustomIds);
        var output = Encoding.UTF8.GetString(files.Single(f => f.Id == failed.OutputFileId).Bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["a", "c"], output.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("custom_id").GetString()).ToArray());
        Assert.Equal(BatchRegistry.OutputFileId(record.Id, "output"), failed.OutputFileId);

        var (cancelled, _) = hub.Batches.Interrupted(record with { Status = BatchVocabulary.Cancelling }, answers, null);
        Assert.Equal(BatchVocabulary.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.CancelledAt);
        Assert.Null(cancelled.FailedAt);
    }

    [Fact]
    public async Task TheWindowIsAppliedOnLoadAndADeleteUnlinks()
    {
        var clock = new ClusterLeadershipTests.FakeTimeProvider(DateTimeOffset.UtcNow);
        var first = Hub(options: new BatchesOptions { RetentionSeconds = 60 }, clock: clock);
        var (batch, _) = first.Create(File(Line("a"), Line("b", model: "nobody-has-this")));
        await WaitForAsync(() => batch!.IsTerminal);

        first.Batches.DeleteFile(first.Batches.FindFile(batch!.ErrorFileId!, "anonymous")!);
        Assert.Null(Hub().Batches.FindFile(batch.ErrorFileId!, "anonymous"));

        clock.Advance(TimeSpan.FromSeconds(61));
        var later = Hub(options: new BatchesOptions { RetentionSeconds = 60 }, clock: clock);

        Assert.Null(later.Batches.Find(batch.Id, "anonymous"));
        Assert.Null(later.Batches.FindFile(batch.OutputFileId!, "anonymous"));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public void AnUnknownPersistenceAndPostgresWithoutAClusterFailStartup()
    {
        var unknown = new BatchesOptionsValidator().Validate(null, new BatchesOptions { Persistence = "disk" });
        Assert.Contains(unknown.Failures!, f => f.Contains("Batches:Persistence"));

        var lone = new BatchesOptionsValidator().Validate(null, new BatchesOptions { Persistence = "postgres" });
        Assert.Contains(lone.Failures!, f => f.Contains("Cluster:Enabled"));

        var cluster = new BatchesOptionsValidator(Options.Create(new ClusterOptions { Enabled = true }));
        Assert.True(cluster.Validate(null, new BatchesOptions { Persistence = "postgres" }).Succeeded);
        Assert.True(new BatchesOptionsValidator().Validate(null, new BatchesOptions { Persistence = "file" }).Succeeded);
    }

    [Fact]
    public async Task TheScrapeCountsEveryStatusAtZeroAndTheLinesThatEnded()
    {
        var hub = new BatchTests.Harness();
        var empty = PrometheusFormatter.Format(Scrape(hub));
        Assert.Contains("inferhub_batches{status=\"in_progress\"} 0", empty);
        Assert.Contains("inferhub_batches_ended_total{status=\"completed\"} 0", empty);

        var (batch, _) = hub.Create(File(Line("a"), Line("b", model: "nobody-has-this")));
        await WaitForAsync(() => batch!.IsTerminal && hub.Batches.Snapshot().Ended.Sum(e => e.Count) == 1);
        var text = PrometheusFormatter.Format(Scrape(hub));

        Assert.Contains("inferhub_batches{status=\"completed\"} 1", text);
        Assert.Contains("inferhub_batch_lines_total{outcome=\"succeeded\"} 1", text);
        Assert.Contains("inferhub_batch_lines_total{outcome=\"failed\"} 1", text);
        Assert.Contains("inferhub_batches_ended_total{status=\"completed\"} 1", text);
        Assert.Equal(1, text.Split('\n').Count(l => l == "# TYPE inferhub_batches gauge"));
        Assert.Null(Scrape(new BatchTests.Harness(new BatchesOptions { Enabled = false })).Batches);
    }

    private static PrometheusScrape Scrape(BatchTests.Harness hub) =>
        new("test", new Metrics().Snapshot(DateTimeOffset.UtcNow), [], [], new QueueSnapshot(0, 0, 0, 0, 0, null), [], 0,
            Batches: hub.Batches.Enabled ? hub.Batches.Snapshot() : null);

    private void AssertNoRequestOnTheDisk()
    {
        foreach (var path in Directory.GetFiles(directory))
        {
            Assert.DoesNotContain(Secret, System.IO.File.ReadAllText(path));
        }
    }

    private static ArchivedBatch Record(string status) => new(
        "batch_" + Guid.NewGuid().ToString("N"), "anonymous", "/v1/chat/completions", "file-x", null, status,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow, null, null, null, null, null, null,
        null, null, null, 3, 0, 0);

    private static async Task WaitForAsync(Func<bool> predicate, int seconds = 5)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);

        while (!predicate() && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.True(predicate(), "timed out");
    }
}
