using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Postgres;
using Npgsql;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 162 D4: <c>Batches:Persistence=postgres</c> — batches in the cluster's own Postgres (<c>Cluster:ConnectionString</c>,
/// <c>Cluster:Schema</c>), tables <c>batches</c>, <c>batch_answers</c> and <c>batch_files</c>, so a batch and its answers are readable
/// from every member and outlive the member that ran them (160 D2's terms). Still never the request: no table has a column a
/// line's body could occupy. Each batch and file names the member that last wrote it; a member loads only its own at start.
/// </summary>
public sealed class PostgresBatchArchive : IBatchArchive, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly NpgsqlDataSource dataSource;
    private readonly ClusterOptions options;
    private readonly string self;
    private readonly ILogger logger;
    private readonly object bootstrapGate = new();
    private bool bootstrapped;

    public PostgresBatchArchive(ClusterOptions options, string instanceId, ILogger logger)
    {
        this.options = options;
        self = instanceId;
        this.logger = logger;
        dataSource = new NpgsqlDataSourceBuilder(options.ConnectionString).Build();
    }

    private string Batches => Quote(options.Schema) + ".\"batches\"";

    private string Answers => Quote(options.Schema) + ".\"batch_answers\"";

    private string Files => Quote(options.Schema) + ".\"batch_files\"";

    public bool Enabled => true;

    public bool Shared => true;

    public BatchArchiveLoad Load() => Run("load this member's batches", () =>
    {
        var batches = new List<ArchivedBatch>();
        var files = new List<(ArchivedBatchFile, byte[])>();

        using (var command = Command($"SELECT record FROM {Batches} WHERE owner = @owner"))
        {
            command.Parameters.AddWithValue("owner", self);
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                if (Parse<ArchivedBatch>(reader.GetString(0)) is { } batch)
                {
                    batches.Add(batch);
                }
            }
        }

        using (var command = Command($"SELECT record, bytes FROM {Files} WHERE owner = @owner"))
        {
            command.Parameters.AddWithValue("owner", self);
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                if (Parse<ArchivedBatchFile>(reader.GetString(0)) is { } file)
                {
                    files.Add((file, (byte[])reader[1]));
                }
            }
        }

        return new BatchArchiveLoad(batches, files);
    }, BatchArchiveLoad.Empty);

    public void SaveBatch(ArchivedBatch batch) => Run($"archive batch {batch.Id}", () =>
    {
        // One command: an ended batch's record and the removal of its running answers land together.
        using var command = Command(
            $"""
            INSERT INTO {Batches} (id, owner, client_id, status, created_at_utc, ended_at_utc, record, updated_at_utc)
            VALUES (@id, @owner, @client, @status, @created, @ended, @record, now())
            ON CONFLICT (id) DO UPDATE SET owner = EXCLUDED.owner, status = EXCLUDED.status, ended_at_utc = EXCLUDED.ended_at_utc,
                record = EXCLUDED.record, updated_at_utc = now();
            DELETE FROM {Answers} WHERE batch_id = @id AND @ended IS NOT NULL;
            """);
        Bind(command, batch);
        command.ExecuteNonQuery();
        return true;
    }, false);

    public void SaveAnswer(string batchId, ArchivedBatchAnswer answer) => Run($"keep an answer of batch {batchId}", () =>
    {
        using var command = Command(
            $"""
            INSERT INTO {Answers} (batch_id, number, record) VALUES (@batch, @number, @record)
            ON CONFLICT (batch_id, number) DO UPDATE SET record = EXCLUDED.record
            """);
        command.Parameters.AddWithValue("batch", batchId);
        command.Parameters.AddWithValue("number", answer.Number);
        command.Parameters.AddWithValue("record", JsonSerializer.Serialize(answer, Json));
        command.ExecuteNonQuery();
        return true;
    }, false);

    public IReadOnlyList<ArchivedBatchAnswer> ReadAnswers(string batchId) => Run($"read the answers of batch {batchId}", () =>
    {
        using var command = Command($"SELECT record FROM {Answers} WHERE batch_id = @batch ORDER BY number");
        command.Parameters.AddWithValue("batch", batchId);
        using var reader = command.ExecuteReader();
        var answers = new List<ArchivedBatchAnswer>();

        while (reader.Read())
        {
            if (Parse<ArchivedBatchAnswer>(reader.GetString(0)) is { } answer)
            {
                answers.Add(answer);
            }
        }

        return (IReadOnlyList<ArchivedBatchAnswer>)answers;
    }, []);

    public void SaveFile(ArchivedBatchFile file, byte[] bytes) => Run($"archive file {file.Id}", () =>
    {
        using var command = Command(
            $"""
            INSERT INTO {Files} (id, owner, client_id, created_at_utc, record, bytes) VALUES (@id, @owner, @client, @created, @record, @bytes)
            ON CONFLICT (id) DO UPDATE SET owner = EXCLUDED.owner, record = EXCLUDED.record, bytes = EXCLUDED.bytes
            """);
        command.Parameters.AddWithValue("id", file.Id);
        command.Parameters.AddWithValue("owner", self);
        command.Parameters.AddWithValue("client", file.ClientId);
        command.Parameters.AddWithValue("created", file.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("record", JsonSerializer.Serialize(file, Json));
        command.Parameters.AddWithValue("bytes", bytes);
        command.ExecuteNonQuery();
        return true;
    }, false);

    public void DeleteFile(string id) => Execute($"delete file {id}", $"DELETE FROM {Files} WHERE id = @id", id);

    public void DeleteBatch(string id) =>
        Execute($"delete batch {id}", $"DELETE FROM {Answers} WHERE batch_id = @id; DELETE FROM {Batches} WHERE id = @id;", id);

    public (ArchivedBatch Batch, string Owner)? FindBatch(string id) => Run($"read batch {id}", () =>
    {
        using var command = Command($"SELECT record, owner FROM {Batches} WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();

        return reader.Read() && Parse<ArchivedBatch>(reader.GetString(0)) is { } batch
            ? (batch, reader.GetString(1))
            : ((ArchivedBatch, string)?)null;
    }, null);

    public (ArchivedBatchFile File, byte[] Bytes)? FindFile(string id) => Run($"read file {id}", () =>
    {
        using var command = Command($"SELECT record, bytes FROM {Files} WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();

        return reader.Read() && Parse<ArchivedBatchFile>(reader.GetString(0)) is { } file
            ? (file, (byte[])reader[1])
            : ((ArchivedBatchFile, byte[])?)null;
    }, null);

    public bool FailIfUnfinished(ArchivedBatch failed) => Run($"fail interrupted batch {failed.Id}", () =>
    {
        // Decided by the database (160 D3): two members failing one batch, or a member that just finished it, cannot both win.
        using var command = Command(
            $"""
            WITH won AS (
                UPDATE {Batches} SET owner = @owner, status = @status, ended_at_utc = @ended, record = @record, updated_at_utc = now()
                WHERE id = @id AND ended_at_utc IS NULL
                RETURNING id)
            SELECT count(*) FROM won
            """);
        Bind(command, failed);
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }, false);

    public int Expire(DateTimeOffset before, DateTimeOffset unfinishedBefore) => Run("expire batches", () =>
    {
        using var command = Command(
            $"""
            DELETE FROM {Batches}
            WHERE (ended_at_utc IS NOT NULL AND ended_at_utc < @before)
               OR (ended_at_utc IS NULL AND created_at_utc < @unfinishedBefore);
            DELETE FROM {Answers} a WHERE NOT EXISTS (SELECT 1 FROM {Batches} b WHERE b.id = a.batch_id);
            DELETE FROM {Files} WHERE created_at_utc < @before;
            """);
        command.Parameters.AddWithValue("before", before.UtcDateTime);
        command.Parameters.AddWithValue("unfinishedBefore", unfinishedBefore.UtcDateTime);
        return command.ExecuteNonQuery();
    }, 0);

    private void Execute(string what, string sql, string id) => Run(what, () =>
    {
        using var command = Command(sql);
        command.Parameters.AddWithValue("id", id);
        command.ExecuteNonQuery();
        return true;
    }, false);

    private void Bind(NpgsqlCommand command, ArchivedBatch batch)
    {
        command.Parameters.AddWithValue("id", batch.Id);
        command.Parameters.AddWithValue("owner", self);
        command.Parameters.AddWithValue("client", batch.ClientId);
        command.Parameters.AddWithValue("status", batch.Status);
        command.Parameters.AddWithValue("created", batch.CreatedAt.UtcDateTime);
        command.Parameters.Add(new NpgsqlParameter("ended", NpgsqlTypes.NpgsqlDbType.TimestampTz)
        {
            Value = batch.IsTerminal && batch.EndedAt is { } ended ? ended.UtcDateTime : DBNull.Value
        });
        command.Parameters.AddWithValue("record", JsonSerializer.Serialize(batch, Json));
    }

    private T? Parse<T>(string record) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(record, Json);
        }
        catch (JsonException ex)
        {
            // A member on a newer release may write a record this one cannot read; it is skipped, not fatal.
            logger.LogWarning(ex, "Could not read an archived batch record");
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
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException or InvalidCastException)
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
                    CREATE TABLE IF NOT EXISTS {Batches} (
                        id             text PRIMARY KEY,
                        owner          text NOT NULL,
                        client_id      text NOT NULL,
                        status         text NOT NULL,
                        created_at_utc timestamptz NOT NULL,
                        ended_at_utc   timestamptz NULL,
                        record         text NOT NULL,
                        updated_at_utc timestamptz NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS "batches_owner" ON {Batches} (owner);
                    CREATE TABLE IF NOT EXISTS {Answers} (
                        batch_id text NOT NULL,
                        number   integer NOT NULL,
                        record   text NOT NULL,
                        PRIMARY KEY (batch_id, number)
                    );
                    CREATE TABLE IF NOT EXISTS {Files} (
                        id             text PRIMARY KEY,
                        owner          text NOT NULL,
                        client_id      text NOT NULL,
                        created_at_utc timestamptz NOT NULL,
                        record         text NOT NULL,
                        bytes          bytea NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS "batch_files_owner" ON {Files} (owner);
                    """);
                command.CommandTimeout = options.CommandTimeoutSeconds;
                await command.ExecuteNonQueryAsync(ct);
            }, logger, "the batch tables", CancellationToken.None).GetAwaiter().GetResult();

            Volatile.Write(ref bootstrapped, true);
        }
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public void Dispose() => dataSource.Dispose();
}
