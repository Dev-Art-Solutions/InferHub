using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Services;
using InferHub.Shared.Jobs;
using InferHub.Tests.Vector;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace InferHub.Tests;

/// <summary>
/// Phase 160 D2–D3: <c>Jobs:Persistence=postgres</c> against a real Postgres, gated on <c>INFERHUB_TEST_POSTGRES</c> like the
/// lease and the ledger. Two archives with two instance ids are two members over one database. The properties that matter:
/// a member loads only its own jobs, another member reads a finished one with its answer, the conditional fail has exactly
/// one winner and never beats a finish, and there is no column a request could occupy.
/// </summary>
[Collection("postgres")]
public class PostgresTextJobArchiveTests : IAsyncLifetime
{
    private static readonly string? ConnString = Environment.GetEnvironmentVariable("INFERHUB_TEST_POSTGRES");
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow;

    private readonly string schema = "jobs_test_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<PostgresTextJobArchive> archives = [];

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
    public void AMemberLoadsOnlyItsOwnJobsAndAnotherReadsAFinishedOneWithItsAnswer()
    {
        var hubA = Member("hub-a");
        var hubB = Member("hub-b");
        var mine = Record(TextJobStatus.Succeeded, Start);
        var theirs = Record(TextJobStatus.Running);

        hubA.Save(mine, """{"message":{"content":"kept in the cluster"},"done":true}""");
        hubB.Save(theirs, null);

        Assert.Equal([mine.Id], hubA.Load().Select(j => j.Id));
        Assert.Equal([theirs.Id], hubB.Load().Select(j => j.Id));

        var found = hubB.Find(mine.Id);
        Assert.Equal(("hub-a", TextJobStatus.Succeeded), (found!.Owner, found.Job.Status));
        Assert.Contains("kept in the cluster", found.AnswerJson);
        Assert.Contains("kept in the cluster", hubA.ReadAnswer(mine.Id));

        // A record saved again with no answer drops the old one, as the file archive unlinks it (157).
        hubA.Save(mine with { Status = TextJobStatus.Failed }, null);
        Assert.Null(hubB.Find(mine.Id)!.AnswerJson);

        hubB.Delete(mine.Id);
        Assert.Null(hubA.Find(mine.Id));
    }

    [PostgresFact]
    public void AnotherMembersBookServesTheFinishedJobAndFailsTheInterruptedOne()
    {
        var hubA = Member("hub-a");
        var finished = Record(TextJobStatus.Succeeded, Start);
        var interrupted = Record(TextJobStatus.Running);
        hubA.Save(finished, """{"model":"llama3","message":{"role":"assistant","content":"read on hub-b"},"done":true}""");
        hubA.Save(interrupted, null);

        // hub-a is gone: nothing on hub-b's list of live members.
        var book = new TextJobBook(new JobsOptions(), Member("hub-b"), null, "hub") { OwnerAlive = _ => false };

        Assert.Contains("read on hub-b", book.Find(finished.Id, "client-1")!.ResultJson());

        var failed = book.Find(interrupted.Id, "client-1")!;
        Assert.Equal((TextJobStatus.Failed, TextJobStatus.HubRestarted), (failed.Status, failed.ErrorCode));
        Assert.Contains("'hub-a'", failed.ErrorMessage);

        // Written back, under the member that failed it — so a restart of hub-b reads it, and hub-a's restart does not.
        var row = hubA.Find(interrupted.Id)!;
        Assert.Equal(("hub-b", TextJobStatus.Failed), (row.Owner, row.Job.Status));
        Assert.DoesNotContain(hubA.Load(), j => j.Id == interrupted.Id);
    }

    [PostgresFact]
    public async Task TheConditionalFailHasOneWinnerAndNeverBeatsAFinish()
    {
        var hubA = Member("hub-a");
        var running = Record(TextJobStatus.Running);
        hubA.Save(running, null);
        var failed = running with { Status = TextJobStatus.Failed, CompletedAt = Start, ErrorCode = TextJobStatus.HubRestarted };

        var members = Enumerable.Range(0, 6).Select(i => Member($"hub-{i}")).ToArray();
        var wins = await Task.WhenAll(members.Select(member => Task.Run(() => member.FailIfUnfinished(failed))));

        Assert.Equal(1, wins.Count(won => won));

        var done = Record(TextJobStatus.Running);
        hubA.Save(done, null);
        hubA.Save(done with { Status = TextJobStatus.Succeeded, CompletedAt = Start }, "{}");
        Assert.False(members[0].FailIfUnfinished(done with { Status = TextJobStatus.Failed, CompletedAt = Start }));
        Assert.Equal(TextJobStatus.Succeeded, hubA.Find(done.Id)!.Job.Status);
    }

    [PostgresFact]
    public void ExpiryDeletesWhatIsPastTheWindowAndWhatNoJobLivesLongEnoughToStillBe()
    {
        var hub = Member("hub-a");
        var oldFinished = Record(TextJobStatus.Succeeded, Start.AddHours(-2));
        var freshFinished = Record(TextJobStatus.Succeeded, Start);
        var orphan = Record(TextJobStatus.Running) with { CreatedAt = Start.AddHours(-3) };
        var running = Record(TextJobStatus.Running);

        foreach (var job in new[] { oldFinished, freshFinished, orphan, running })
        {
            hub.Save(job, null);
        }

        Assert.Equal(2, hub.Expire(Start.AddHours(-1), Start.AddHours(-2)));
        Assert.Equal(
            new[] { freshFinished.Id, running.Id }.OrderBy(id => id),
            hub.Load().Select(j => j.Id).OrderBy(id => id));
    }

    [PostgresFact]
    public async Task ThereIsNoColumnARequestCouldOccupy()
    {
        Member("hub-a").Save(Record(TextJobStatus.Queued), null);

        await using var dataSource = new NpgsqlDataSourceBuilder(ConnString!).Build();
        await using var command = dataSource.CreateCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = @schema AND table_name = 'text_jobs' ORDER BY column_name");
        command.Parameters.AddWithValue("schema", schema);
        var columns = new List<string>();

        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        // 157 D3: the record (names, counts, times) and the answer. A field is an invitation (25 D3).
        Assert.Equal(
            ["answer", "client_id", "completed_at_utc", "created_at_utc", "id", "owner", "record", "status", "updated_at_utc"],
            columns);
    }

    [Fact]
    public void AnUnreachableDatabaseCostsTheArchiveAndNeverThrowsIntoTheJob()
    {
        using var archive = new PostgresTextJobArchive(
            new ClusterOptions { ConnectionString = "Host=127.0.0.1;Port=1;Timeout=1;Pooling=false", CommandTimeoutSeconds = 1 },
            "hub-a",
            NullLogger.Instance);
        var job = Record(TextJobStatus.Queued);

        archive.Save(job, null);

        Assert.Empty(archive.Load());
        Assert.Null(archive.Find(job.Id));
        Assert.False(archive.FailIfUnfinished(job));
        Assert.Equal(0, archive.Expire(Start, Start));
        Assert.Equal(TextJobPersistence.Postgres, new TextJobBook(new JobsOptions(), archive, null, "hub").Persistence);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheCoordinatorsValidatorTakesPostgresOnlyInACluster(bool clusterEnabled, bool refused)
    {
        var result = new JobsOptionsValidator(Options.Create(new ClusterOptions { Enabled = clusterEnabled }))
            .Validate(null, new JobsOptions { Persistence = "postgres" });

        Assert.Equal(refused, result.Failed);
    }

    private PostgresTextJobArchive Member(string instance)
    {
        var archive = new PostgresTextJobArchive(
            new ClusterOptions { Enabled = true, InstanceId = instance, ConnectionString = ConnString!, Schema = schema },
            instance,
            NullLogger.Instance);
        archives.Add(archive);
        return archive;
    }

    private static ArchivedTextJob Record(string status, DateTimeOffset? completedAt = null) => new(
        Guid.NewGuid(), "client-1", "chat", TextJobDialect.Ollama, "llama3", Start.AddMinutes(-1), Start.AddMinutes(-1), completedAt,
        status, "node-a", "node-a", "node", 1, 2, 2, 1.0, null, null, null, null);
}
