using InferHub.Shared.Batches;
using System.Text;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Services;
using InferHub.Tests.Vector;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace InferHub.Tests;

/// <summary>
/// Phase 162 D4: <c>Batches:Persistence=postgres</c> against a real Postgres, gated on <c>INFERHUB_TEST_POSTGRES</c>. Two archives
/// with two instance ids are two members over one database: a member loads only its own, another member serves an ended batch with
/// its files, fails one whose member is gone with the answers it had, answers "elsewhere" for one whose member is alive, and the
/// conditional fail has one winner and never beats a finish. No table has a column a line's body could occupy.
/// </summary>
[Collection("postgres")]
public class PostgresBatchArchiveTests : IAsyncLifetime
{
    private static readonly string? ConnString = Environment.GetEnvironmentVariable("INFERHUB_TEST_POSTGRES");

    private readonly string schema = "batches_test_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<PostgresBatchArchive> archives = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var archive in archives)
        {
            archive.Dispose();
        }

        if (ConnString is null) return;

        await using var dataSource = new NpgsqlDataSourceBuilder(ConnString).Build();
        await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        await drop.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public void AMemberLoadsOnlyItsOwnAndTheConditionalFailHasOneWinnerAndNeverBeatsAFinish()
    {
        var hubA = Member("hub-a");
        var hubB = Member("hub-b");
        var running = Record(BatchVocabulary.InProgress);
        hubA.SaveBatch(running);
        hubA.SaveAnswer(running.Id, new ArchivedBatchAnswer(1, "a", """{"custom_id":"a"}""", true));
        hubA.SaveFile(new ArchivedBatchFile("file-1", "client-1", BatchVocabulary.PurposeOutput, "out.jsonl", DateTimeOffset.UtcNow), "x\n"u8.ToArray());

        Assert.Equal([running.Id], hubA.Load().Batches.Select(b => b.Id));
        Assert.Empty(hubB.Load().Batches);
        Assert.Single(hubA.Load().Files);
        Assert.Equal("hub-a", hubB.FindBatch(running.Id)!.Value.Owner);
        Assert.Equal("x\n"u8.ToArray(), hubB.FindFile("file-1")!.Value.Bytes);
        Assert.Single(hubB.ReadAnswers(running.Id));

        var failed = running with { Status = BatchVocabulary.Failed, FailedAt = DateTimeOffset.UtcNow, CustomIds = null };
        Assert.True(hubB.FailIfUnfinished(failed));
        Assert.False(Member("hub-c").FailIfUnfinished(failed));
        // The claim keeps the answers: the winner writes the files from them, then the ended record, which drops them.
        Assert.Single(hubA.ReadAnswers(running.Id));
        hubB.SaveBatch(failed);
        Assert.Empty(hubA.ReadAnswers(running.Id));
        Assert.Equal("hub-b", hubA.FindBatch(running.Id)!.Value.Owner);

        var finished = Record(BatchVocabulary.InProgress);
        hubA.SaveBatch(finished);
        hubA.SaveBatch(finished with { Status = BatchVocabulary.Completed, CompletedAt = DateTimeOffset.UtcNow, CustomIds = null });
        Assert.False(hubB.FailIfUnfinished(finished with { Status = BatchVocabulary.Failed, FailedAt = DateTimeOffset.UtcNow }));
        Assert.Equal(BatchVocabulary.Completed, hubB.FindBatch(finished.Id)!.Value.Batch.Status);
    }

    [PostgresFact]
    public void AnotherMembersRegistryServesTheEndedBatchFailsTheInterruptedOneAndWaitsForALiveOne()
    {
        var hubA = Member("hub-a");
        var ended = Record(BatchVocabulary.Completed) with { CompletedAt = DateTimeOffset.UtcNow, OutputFileId = "file-out" };
        hubA.SaveFile(new ArchivedBatchFile("file-out", "client-1", BatchVocabulary.PurposeOutput, "o.jsonl", DateTimeOffset.UtcNow), "answers\n"u8.ToArray());
        hubA.SaveBatch(ended);

        var interrupted = Record(BatchVocabulary.InProgress);
        hubA.SaveBatch(interrupted);
        hubA.SaveAnswer(interrupted.Id, new ArchivedBatchAnswer(2, "b", """{"custom_id":"b","response":{"status_code":200}}""", true));

        var hubB = new BatchTests.Harness(archive: Member("hub-b")).Batches;
        hubB.OwnerAlive = _ => true;

        Assert.Equal("hub-a", hubB.Lookup(interrupted.Id, "client-1").RunningOn);
        Assert.Null(hubB.Lookup(interrupted.Id, "someone-else").RunningOn);

        hubB.OwnerAlive = _ => false;
        var served = hubB.Find(ended.Id, "client-1")!;
        Assert.Equal(BatchVocabulary.Completed, served.Status);
        Assert.Equal("answers\n", Encoding.UTF8.GetString(hubB.FindFile("file-out", "client-1")!.Bytes));

        var failed = hubB.Find(interrupted.Id, "client-1")!;
        Assert.Equal(BatchVocabulary.Failed, failed.Status);
        Assert.Contains("'hub-a'", Assert.Single(failed.Errors).Message);
        Assert.Contains("\"b\"", Encoding.UTF8.GetString(hubB.FindFile(failed.OutputFileId!, "client-1")!.Bytes));
        Assert.Contains(BatchVocabulary.HubRestarted, Encoding.UTF8.GetString(hubB.FindFile(failed.ErrorFileId!, "client-1")!.Bytes));
        Assert.Equal(BatchVocabulary.Failed, hubA.FindBatch(interrupted.Id)!.Value.Batch.Status);
    }

    [PostgresFact]
    public void AMemberThatLosesTheClaimWritesNothingSoTheOwnersFilesStand()
    {
        // The owner finished while hub-b was reading: hub-b saw it unfinished, its member gone, and tries to end it.
        var hubA = Member("hub-a");
        var running = Record(BatchVocabulary.InProgress);
        hubA.SaveBatch(running);
        hubA.SaveAnswer(running.Id, new ArchivedBatchAnswer(1, "a", """{"custom_id":"a","response":{"status_code":200}}""", true));

        var outputId = BatchRegistry.OutputFileId(running.Id, "output");
        hubA.SaveFile(new ArchivedBatchFile(outputId, "client-1", BatchVocabulary.PurposeOutput, "o.jsonl", DateTimeOffset.UtcNow), "the owner's answers\n"u8.ToArray());
        var errorId = BatchRegistry.OutputFileId(running.Id, "error");
        hubA.SaveFile(new ArchivedBatchFile(errorId, "client-1", BatchVocabulary.PurposeOutput, "e.jsonl", DateTimeOffset.UtcNow), "the owner's errors\n"u8.ToArray());
        hubA.SaveBatch(running with { Status = BatchVocabulary.Completed, CompletedAt = DateTimeOffset.UtcNow, OutputFileId = outputId, ErrorFileId = errorId, Completed = 1, Failed = 1, CustomIds = null });

        var stale = new StaleRead(Member("hub-b"), running);
        var hubB = new BatchTests.Harness(archive: stale).Batches;
        hubB.OwnerAlive = _ => false;
        stale.Stale = true;

        hubB.Lookup(running.Id, "client-1");

        Assert.Equal("the owner's answers\n", Encoding.UTF8.GetString(hubA.FindFile(outputId)!.Value.Bytes));
        Assert.Equal("the owner's errors\n", Encoding.UTF8.GetString(hubA.FindFile(errorId)!.Value.Bytes));
        Assert.Equal(BatchVocabulary.Completed, hubA.FindBatch(running.Id)!.Value.Batch.Status);
    }

    /// <summary>A shared archive whose reads of one batch return what it was a moment ago — the race, held still.</summary>
    private sealed class StaleRead(PostgresBatchArchive inner, ArchivedBatch then) : IBatchArchive
    {
        public bool Stale { get; set; }

        public bool Enabled => true;

        public bool Shared => true;

        public BatchArchiveLoad Load() => inner.Load();

        public void SaveBatch(ArchivedBatch batch) => inner.SaveBatch(batch);

        public void SaveAnswer(string batchId, ArchivedBatchAnswer answer) => inner.SaveAnswer(batchId, answer);

        public IReadOnlyList<ArchivedBatchAnswer> ReadAnswers(string batchId) => inner.ReadAnswers(batchId);

        public void SaveFile(ArchivedBatchFile file, byte[] bytes) => inner.SaveFile(file, bytes);

        public void DeleteFile(string id) => inner.DeleteFile(id);

        public void DeleteBatch(string id) => inner.DeleteBatch(id);

        public (ArchivedBatch Batch, string Owner)? FindBatch(string id) => Stale && id == then.Id ? (then, "hub-a") : inner.FindBatch(id);

        public (ArchivedBatchFile File, byte[] Bytes)? FindFile(string id) => inner.FindFile(id);

        public bool FailIfUnfinished(ArchivedBatch failed) => inner.FailIfUnfinished(failed);

        public int Expire(DateTimeOffset before, DateTimeOffset unfinishedBefore) => inner.Expire(before, unfinishedBefore);
    }

    [PostgresFact]
    public async Task ThereIsNoColumnALinesBodyCouldOccupy()
    {
        Member("hub-a").Load();
        await using var dataSource = new NpgsqlDataSourceBuilder(ConnString!).Build();
        await using var command = dataSource.CreateCommand(
            $"SELECT table_name || '.' || column_name FROM information_schema.columns WHERE table_schema = '{schema}' ORDER BY 1");
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<string>();

        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        Assert.Equal(
            ["batch_answers.batch_id", "batch_answers.number", "batch_answers.record", "batch_files.bytes", "batch_files.client_id",
             "batch_files.created_at_utc", "batch_files.id", "batch_files.owner", "batch_files.record", "batches.client_id",
             "batches.created_at_utc", "batches.ended_at_utc", "batches.id", "batches.owner", "batches.record", "batches.status",
             "batches.updated_at_utc"],
            columns);
        Assert.DoesNotContain(typeof(ArchivedBatch).GetProperties(), p => p.Name is "Body" or "Request" or "Messages" or "Prompt");
    }

    private PostgresBatchArchive Member(string instance)
    {
        var archive = new PostgresBatchArchive(
            new ClusterOptions { Enabled = true, InstanceId = instance, ConnectionString = ConnString!, Schema = schema },
            instance,
            NullLogger.Instance);
        archives.Add(archive);
        return archive;
    }

    private static ArchivedBatch Record(string status) => new(
        "batch_" + Guid.NewGuid().ToString("N"), "client-1", "/v1/chat/completions", "file-in", null, status,
        DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddMinutes(-1), null, null, null, null, null, null,
        null, null, null, 2, 0, 0, ["a", "b"]);
}
