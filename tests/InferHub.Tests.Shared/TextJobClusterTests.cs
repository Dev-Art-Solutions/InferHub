using InferHub.Shared.Jobs;

namespace InferHub.Tests;

/// <summary>
/// Phase 160 D3, on the book itself: a job this host does not hold, read from a shared archive. A finished one is served, an
/// unfinished one whose member is gone is failed (only while still unfinished), one whose member is alive is left to it, and
/// somebody else's is the 404 it always was. The archive is an in-memory stand-in for the cluster's Postgres, which
/// <c>PostgresTextJobArchiveTests</c> runs for real.
/// </summary>
public class TextJobClusterTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AFinishedJobAnotherMemberRanIsServedWithItsAnswer()
    {
        var shared = new SharedArchive();
        var job = Record(TextJobStatus.Succeeded, completedAt: Start.AddSeconds(-30));
        shared.Put(job, "hub-b", """{"model":"llama3","message":{"role":"assistant","content":"kept"},"done":true}""");
        var book = Book(shared);

        var found = book.Find(job.Id, "client-1");

        Assert.NotNull(found);
        Assert.Equal(TextJobStatus.Succeeded, found!.Status);
        Assert.Contains("kept", found.ResultJson());
        Assert.True(book.Holds(job.Id), "held here from now on, so the next read costs no query");
        Assert.Equal(0, shared.Failed);
    }

    [Fact]
    public void AnUnfinishedJobWhoseMemberIsGoneIsFailedNamingThatMemberAndNeverSentAgain()
    {
        var shared = new SharedArchive();
        var job = Record(TextJobStatus.Running);
        shared.Put(job, "hub-b", null);
        var book = Book(shared, alive: _ => false);

        var found = book.Find(job.Id, "client-1");

        Assert.NotNull(found);
        Assert.Equal(TextJobStatus.Failed, found!.Status);
        Assert.Equal(TextJobStatus.HubRestarted, found.ErrorCode);
        Assert.Equal(503, found.ErrorStatus);
        Assert.Contains("'hub-b'", found.ErrorMessage);
        Assert.Equal(1, shared.Failed);
        Assert.Equal(TextJobStatus.Failed, shared.Get(job.Id)!.Job.Status);
    }

    [Fact]
    public void AnUnfinishedJobOnAMemberThatIsAliveIsLeftToIt()
    {
        var shared = new SharedArchive();
        var job = Record(TextJobStatus.Queued);
        shared.Put(job, "hub-b", null);
        var book = Book(shared, alive: owner => owner == "hub-b");

        Assert.Null(book.Find(job.Id, "client-1"));

        // Not a 404: the hub answers "ask again", naming where it runs (found live — a dead member stays alive for a lease).
        Assert.Equal((null, "hub-b"), book.Lookup(job.Id, "client-1"));
        Assert.Equal((null, null), book.Lookup(job.Id, "somebody-else"));
        Assert.Equal(0, shared.Failed);
        Assert.Equal(TextJobStatus.Queued, shared.Get(job.Id)!.Job.Status);
    }

    [Fact]
    public void AMemberThatFinishedTheJobAMomentAgoIsBelieved()
    {
        var shared = new SharedArchive();
        var job = Record(TextJobStatus.Running);
        shared.Put(job, "hub-b", null);

        // hub-b writes "succeeded" between this member's read and its conditional write.
        shared.BeforeFail = () => shared.Put(
            job with { Status = TextJobStatus.Succeeded, CompletedAt = Start }, "hub-b",
            """{"model":"llama3","message":{"role":"assistant","content":"finished in time"},"done":true}""");
        var book = Book(shared, alive: _ => false);

        var found = book.Find(job.Id, "client-1");

        Assert.Equal(TextJobStatus.Succeeded, found!.Status);
        Assert.Contains("finished in time", found.ResultJson());
    }

    [Fact]
    public void SomebodyElsesJobAndAJobPastTheWindowAreNotFound()
    {
        var shared = new SharedArchive();
        var theirs = Record(TextJobStatus.Succeeded, completedAt: Start);
        var old = Record(TextJobStatus.Succeeded, completedAt: Start.AddSeconds(-601));
        shared.Put(theirs, "hub-b", "{}");
        shared.Put(old, "hub-b", "{}");
        var book = Book(shared);

        Assert.Null(book.Find(theirs.Id, "somebody-else"));
        Assert.Null(book.Find(old.Id, "client-1"));
        Assert.Null(shared.Get(old.Id));
        Assert.NotNull(shared.Get(theirs.Id));
    }

    [Fact]
    public void ALocalArchiveIsNeverAskedForAJobThisHostDoesNotHold()
    {
        var local = new SharedArchive { IsShared = false };
        var job = Record(TextJobStatus.Succeeded, completedAt: Start);
        local.Put(job, "hub-b", "{}");

        Assert.Null(Book(local).Find(job.Id, "client-1"));
        Assert.Equal(0, local.Reads);
        Assert.Equal(TextJobPersistence.File, Book(local).Persistence);
        Assert.Equal(TextJobPersistence.Postgres, Book(new SharedArchive()).Persistence);
    }

    [Fact]
    public void TheSweepExpiresTheSharedArchiveOnceAMinuteWithTheLongestAJobCanLiveForUnfinishedOnes()
    {
        var shared = new SharedArchive();
        var clock = new Clock(Start);
        var book = new TextJobBook(new JobsOptions(), shared, clock, "hub");

        book.Sweep();
        clock.Now = Start.AddSeconds(30);
        book.Sweep();

        var (finished, unfinished) = Assert.Single(shared.Expired);
        Assert.Equal(Start.AddSeconds(-600), finished);
        Assert.Equal(Start.AddSeconds(-600 - 600 - 3600), unfinished);

        clock.Now = Start.AddSeconds(61);
        book.Sweep();
        Assert.Equal(2, shared.Expired.Count);
    }

    [Theory]
    [InlineData("postgres", false, true)]
    [InlineData("postgres", true, false)]
    [InlineData("file", false, false)]
    [InlineData("Postgres ", true, false)]
    public void PostgresIsAcceptedOnlyWhereThereIsAClustersDatabase(string persistence, bool cluster, bool refused)
    {
        var problems = new JobsOptions { Persistence = persistence }.Problems(clusterPostgres: cluster);

        Assert.Equal(refused, problems.Count > 0);

        if (refused)
        {
            Assert.Contains("Cluster:Enabled", Assert.Single(problems));
        }
    }

    private static TextJobBook Book(ITextJobArchive archive, Func<string, bool>? alive = null) =>
        new(new JobsOptions(), archive, new Clock(Start), "hub") { OwnerAlive = alive };

    private static ArchivedTextJob Record(string status, DateTimeOffset? completedAt = null) => new(
        Guid.NewGuid(), "client-1", "chat", TextJobDialect.Ollama, "llama3", Start.AddMinutes(-2), Start.AddMinutes(-2), completedAt,
        status, "node-b", "node-b", "node", 1, 3, 3, 1.5, null, null, null, null);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The cluster's Postgres, as the book sees it: rows with an owner, a conditional fail, an expiry.</summary>
    private sealed class SharedArchive : ITextJobArchive
    {
        private readonly Dictionary<Guid, ArchivedElsewhere> rows = [];

        public bool IsShared { get; init; } = true;

        public int Failed { get; private set; }

        public int Reads { get; private set; }

        public Action? BeforeFail { get; set; }

        public List<(DateTimeOffset Finished, DateTimeOffset Unfinished)> Expired { get; } = [];

        public bool Enabled => true;

        public bool Shared => IsShared;

        public void Put(ArchivedTextJob job, string owner, string? answer) => rows[job.Id] = new ArchivedElsewhere(job, owner, answer);

        public ArchivedElsewhere? Get(Guid id) => rows.GetValueOrDefault(id);

        public IReadOnlyList<ArchivedTextJob> Load() => [];

        public string? ReadAnswer(Guid id) => rows.GetValueOrDefault(id)?.AnswerJson;

        public void Save(ArchivedTextJob job, string? answerJson) => Put(job, "this-member", answerJson);

        public void Delete(Guid id) => rows.Remove(id);

        public ArchivedElsewhere? Find(Guid id)
        {
            Reads++;
            return rows.GetValueOrDefault(id);
        }

        public bool FailIfUnfinished(ArchivedTextJob failed)
        {
            BeforeFail?.Invoke();
            BeforeFail = null;

            if (!rows.TryGetValue(failed.Id, out var row) || TextJobStatus.IsTerminal(row.Job.Status))
            {
                return false;
            }

            Failed++;
            Put(failed, "this-member", null);
            return true;
        }

        public int Expire(DateTimeOffset finishedBefore, DateTimeOffset unfinishedBefore)
        {
            Expired.Add((finishedBefore, unfinishedBefore));
            return 0;
        }
    }
}
