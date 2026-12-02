using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Postgres;
using InferHub.Shared.Jobs;
using Npgsql;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 160 D2: <c>Jobs:Persistence=postgres</c> — text jobs in the cluster's own Postgres (<c>Cluster:ConnectionString</c>,
/// <c>Cluster:Schema</c>), table <c>text_jobs</c>, so a job is readable from every member and outlives the member that ran it.
/// The same record and answer as the file archive (157), and still never the request (157 D3): there is no column a message
/// could occupy. Each row names the member that last wrote it; a member loads only its own at start.
/// </summary>
/// <remarks>
/// Like the file archive it never throws into a caller: an unreachable database costs the archive, never the job — and a
/// cluster whose database is unreachable has fenced itself within a lease anyway (32 D3).
/// </remarks>
public sealed class PostgresTextJobArchive : ITextJobArchive, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] Unfinished = [TextJobStatus.Queued, TextJobStatus.Running];

    private readonly NpgsqlDataSource dataSource;
    private readonly ClusterOptions options;
    private readonly string self;
    private readonly ILogger logger;
    private readonly object bootstrapGate = new();
    private bool bootstrapped;

    public PostgresTextJobArchive(ClusterOptions options, string instanceId, ILogger logger)
    {
        this.options = options;
        self = instanceId;
        this.logger = logger;
        dataSource = new NpgsqlDataSourceBuilder(options.ConnectionString).Build();
    }

    private string Table => Quote(options.Schema) + ".\"text_jobs\"";

    public bool Enabled => true;

    public bool Shared => true;

    public IReadOnlyList<ArchivedTextJob> Load() => Run("load this member's text jobs", () =>
    {
        using var command = Command($"SELECT record FROM {Table} WHERE owner = @owner");
        command.Parameters.AddWithValue("owner", self);
        using var reader = command.ExecuteReader();
        var jobs = new List<ArchivedTextJob>();

        while (reader.Read())
        {
            if (Parse(reader.GetString(0)) is { } job)
            {
                jobs.Add(job);
            }
        }

        return (IReadOnlyList<ArchivedTextJob>)jobs;
    }, []);

    public string? ReadAnswer(Guid id) => Run($"read the answer of text job {id}", () =>
    {
        using var command = Command($"SELECT answer FROM {Table} WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return command.ExecuteScalar() as string;
    }, null);

    public void Save(ArchivedTextJob job, string? answerJson) => Run($"archive text job {job.Id}", () =>
    {
        // One statement: the record and its answer land together, so "succeeded" is never readable before the answer is.
        using var command = Command(
            $"""
            INSERT INTO {Table} (id, owner, client_id, status, created_at_utc, completed_at_utc, record, answer, updated_at_utc)
            VALUES (@id, @owner, @client, @status, @created, @completed, @record, @answer, now())
            ON CONFLICT (id) DO UPDATE SET owner = EXCLUDED.owner, status = EXCLUDED.status,
                completed_at_utc = EXCLUDED.completed_at_utc, record = EXCLUDED.record, answer = EXCLUDED.answer, updated_at_utc = now()
            """);
        Bind(command, job, answerJson);
        command.ExecuteNonQuery();
        return true;
    }, false);

    public void Delete(Guid id) => Run($"delete text job {id}", () =>
    {
        using var command = Command($"DELETE FROM {Table} WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        command.ExecuteNonQuery();
        return true;
    }, false);

    public ArchivedElsewhere? Find(Guid id) => Run($"read text job {id}", () =>
    {
        using var command = Command($"SELECT record, owner, answer FROM {Table} WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();

        return reader.Read() && Parse(reader.GetString(0)) is { } job
            ? new ArchivedElsewhere(job, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
    }, null);

    public bool FailIfUnfinished(ArchivedTextJob failed) => Run($"fail interrupted text job {failed.Id}", () =>
    {
        // Decided by the database, as the lease is (32 D2): two members failing the same job, or a member that finished it a
        // moment ago, cannot both win.
        using var command = Command(
            $"""
            UPDATE {Table} SET owner = @owner, status = @status, completed_at_utc = @completed, record = @record, answer = NULL,
                updated_at_utc = now()
            WHERE id = @id AND status = ANY(@unfinished)
            """);
        Bind(command, failed, null);
        command.Parameters.AddWithValue("unfinished", Unfinished);
        return command.ExecuteNonQuery() == 1;
    }, false);

    public int Expire(DateTimeOffset finishedBefore, DateTimeOffset unfinishedBefore) => Run("expire text jobs", () =>
    {
        using var command = Command(
            $"""
            DELETE FROM {Table}
            WHERE (completed_at_utc IS NOT NULL AND completed_at_utc < @finished)
               OR (status = ANY(@unfinished) AND created_at_utc < @unfinishedBefore)
            """);
        command.Parameters.AddWithValue("finished", finishedBefore.UtcDateTime);
        command.Parameters.AddWithValue("unfinishedBefore", unfinishedBefore.UtcDateTime);
        command.Parameters.AddWithValue("unfinished", Unfinished);
        return command.ExecuteNonQuery();
    }, 0);

    private void Bind(NpgsqlCommand command, ArchivedTextJob job, string? answerJson)
    {
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("owner", self);
        command.Parameters.AddWithValue("client", job.ClientId);
        command.Parameters.AddWithValue("status", job.Status);
        command.Parameters.AddWithValue("created", job.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("completed", job.CompletedAt is { } completed ? completed.UtcDateTime : DBNull.Value);
        command.Parameters.AddWithValue("record", JsonSerializer.Serialize(job, Json));
        command.Parameters.AddWithValue("answer", (object?)answerJson ?? DBNull.Value);
    }

    private ArchivedTextJob? Parse(string record)
    {
        try
        {
            return JsonSerializer.Deserialize<ArchivedTextJob>(record, Json);
        }
        catch (JsonException ex)
        {
            // A member on a newer release may write a record this one cannot read; it is skipped, not fatal.
            logger.LogWarning(ex, "Could not read an archived text job record");
            return null;
        }
    }

    private NpgsqlCommand Command(string sql)
    {
        Bootstrap();
        var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = options.CommandTimeoutSeconds;
        return command;
    }

    private T Run<T>(string what, Func<T> action, T fallback)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not {What} in the cluster's Postgres", what);
            return fallback;
        }
    }

    private void Bootstrap()
    {
        if (Volatile.Read(ref bootstrapped))
        {
            return;
        }

        lock (bootstrapGate)
        {
            if (bootstrapped)
            {
                return;
            }

            // 32 D7: members boot at once as a matter of course, and IF NOT EXISTS is not atomic.
            ConcurrentDdl.RunAsync(async ct =>
            {
                await using var command = dataSource.CreateCommand(
                    $"""
                    CREATE SCHEMA IF NOT EXISTS {Quote(options.Schema)};
                    CREATE TABLE IF NOT EXISTS {Table} (
                        id               uuid PRIMARY KEY,
                        owner            text NOT NULL,
                        client_id        text NOT NULL,
                        status           text NOT NULL,
                        created_at_utc   timestamptz NOT NULL,
                        completed_at_utc timestamptz NULL,
                        record           text NOT NULL,
                        answer           text NULL,
                        updated_at_utc   timestamptz NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS "text_jobs_owner" ON {Table} (owner);
                    """);
                command.CommandTimeout = options.CommandTimeoutSeconds;
                await command.ExecuteNonQueryAsync(ct);
            }, logger, "the text job table", CancellationToken.None).GetAwaiter().GetResult();

            Volatile.Write(ref bootstrapped, true);
        }
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public void Dispose() => dataSource.Dispose();
}
