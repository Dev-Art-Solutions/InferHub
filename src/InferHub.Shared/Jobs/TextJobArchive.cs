using System.Text.Json;
using System.Text.Json.Serialization;

namespace InferHub.Shared.Jobs;

/// <summary>
/// Phase 157: a text job that outlives its hub — <b>rule 4's twelfth recorded exception</b>, and the seam that keeps it
/// one. Two implementations, selected by <c>Jobs:Persistence</c>, as image jobs have (56 D1): <see cref="NoTextJobArchive"/>
/// by default, under which nothing is created, opened or listed, and <see cref="FileTextJobArchive"/>.
/// </summary>
public interface ITextJobArchive
{
    /// <summary>Whether anything is written at all. Checked before a record is built, so the default path allocates nothing.</summary>
    bool Enabled { get; }

    /// <summary>Every archived job's record, without its answer. The registry applies the window before it reads one answer (157 D2).</summary>
    IReadOnlyList<ArchivedTextJob> Load();

    /// <summary>The answer of a job that succeeded, or null when it cannot be read back.</summary>
    string? ReadAnswer(Guid id);

    /// <summary>Writes a job's record and, for a job that succeeded, its answer. A record saved with no answer unlinks the old one.</summary>
    void Save(ArchivedTextJob job, string? answerJson);

    /// <summary>Forgets a job: its record and its answer.</summary>
    void Delete(Guid id);

    /// <summary>
    /// Phase 160: whether other hosts write here too — a coordinator cluster's Postgres. Only then is a job this host does not
    /// hold worth looking up (<see cref="Find"/>), because only then can it exist somewhere this host can read.
    /// </summary>
    bool Shared => false;

    /// <summary>Phase 160: a job by id, whoever wrote it, with its answer; null when there is none.</summary>
    ArchivedElsewhere? Find(Guid id) => null;

    /// <summary>
    /// Phase 160 D3: writes <paramref name="failed"/> only while the stored job is still unfinished. False when it had already
    /// ended — the member running it finished first, and its record is the truth.
    /// </summary>
    bool FailIfUnfinished(ArchivedTextJob failed) => false;

    /// <summary>
    /// Phase 160: deletes what nobody holds any more — finished before <paramref name="finishedBefore"/>, or still unfinished
    /// though created before <paramref name="unfinishedBefore"/>, which no job lives long enough to be. A shared store needs it
    /// because a member that stopped never sweeps its own jobs again.
    /// </summary>
    int Expire(DateTimeOffset finishedBefore, DateTimeOffset unfinishedBefore) => 0;
}

/// <summary>Phase 160: a job read from a shared archive, with the member that last wrote it and, if it succeeded, its answer.</summary>
public sealed record ArchivedElsewhere(ArchivedTextJob Job, string Owner, string? AnswerJson);

public static class TextJobPersistence
{
    public const string None = "none";
    public const string File = "file";

    /// <summary>Phase 160: a coordinator cluster's Postgres. The archive is the coordinator's (Npgsql is not this library's, rule 5).</summary>
    public const string Postgres = "postgres";

    public static bool IsKnown(string? value) => value is null || Normalise(value) is None or File or Postgres;

    public static string Normalise(string? value) => string.IsNullOrWhiteSpace(value) ? None : value.Trim().ToLowerInvariant();
}

public static class TextJobArchives
{
    public static ITextJobArchive Create(JobsOptions options, Action<string, Exception>? onError = null) =>
        TextJobPersistence.Normalise(options.Persistence) == TextJobPersistence.File
            ? new FileTextJobArchive(options.DataDirectory, onError)
            : NoTextJobArchive.Instance;
}

/// <summary>The default: a job lives as long as the process does, as in 3.103–3.117.</summary>
public sealed class NoTextJobArchive : ITextJobArchive
{
    public static NoTextJobArchive Instance { get; } = new();

    public bool Enabled => false;

    public IReadOnlyList<ArchivedTextJob> Load() => [];

    public string? ReadAnswer(Guid id) => null;

    public void Save(ArchivedTextJob job, string? answerJson)
    {
    }

    public void Delete(Guid id)
    {
    }
}

/// <summary>
/// A text job as it survives a restart. <b>There is no field here that could hold the request</b> — the messages, the
/// prompt, the system text — and that is the decision rather than an omission (157 D3): a job interrupted by the restart
/// cannot be sent again, because the hub would have had to write down what was asked. The answer is not here either; it is
/// a file of its own, so this document cannot hold a sentence of it.
/// </summary>
public sealed record ArchivedTextJob(
    Guid Id,
    string ClientId,
    string Kind,
    string Dialect,
    string Model,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,
    string? NodeId,
    string? NodeName,
    string? ServedBy,
    int Attempts,
    int Pieces,
    int? Tokens,
    double? TokensPerSecond,
    int? ErrorStatus,
    string? ErrorCode,
    string? ErrorMessage,
    int? RetryAfterSeconds,
    TextJobIdempotency? Idempotency = null);

/// <summary>
/// <c>Jobs:Persistence=file</c>: <c>{id}.json</c> (the record) and <c>{id}.answer.json</c> (a succeeded job's answer)
/// under <c>Jobs:DataDirectory</c>. A file per job, as 56 D4 argued: deleting a job is <c>File.Delete</c>, so a
/// <c>DELETE</c> or the retention window leaves nothing of the answer on the disk. Writes are temp-file-then-move;
/// nothing here throws into a caller — a full disk costs the archive, never the job.
/// </summary>
public sealed class FileTextJobArchive : ITextJobArchive
{
    public const string DefaultDataDirectory = "./data/jobs";

    private const string AnswerSuffix = ".answer.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object gate = new();
    private readonly string directory;
    private readonly Action<string, Exception>? onError;

    public FileTextJobArchive(string? directory, Action<string, Exception>? onError = null)
    {
        this.directory = string.IsNullOrWhiteSpace(directory) ? DefaultDataDirectory : directory;
        this.onError = onError;

        Directory.CreateDirectory(this.directory);
    }

    public string DataDirectory => directory;

    public bool Enabled => true;

    public IReadOnlyList<ArchivedTextJob> Load()
    {
        lock (gate)
        {
            // A .tmp is a write the previous process did not finish; nothing would ever read it or delete it.
            foreach (var stale in Enumerate("*.tmp"))
            {
                TryDelete(stale);
            }

            var jobs = new List<ArchivedTextJob>();

            foreach (var path in Enumerate("*.json"))
            {
                if (path.EndsWith(AnswerSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (JsonSerializer.Deserialize<ArchivedTextJob>(File.ReadAllText(path), JsonOptions) is { } job)
                    {
                        jobs.Add(job);
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    Report($"could not read the archived text job at '{path}'", ex);
                }
            }

            // An answer whose record is gone belongs to nobody, and nobody would ever delete it.
            var known = jobs.Select(j => j.Id).ToHashSet();

            foreach (var answer in Enumerate("*" + AnswerSuffix))
            {
                var name = Path.GetFileName(answer);

                if (!Guid.TryParse(name[..^AnswerSuffix.Length], out var id) || !known.Contains(id))
                {
                    TryDelete(answer);
                }
            }

            return jobs;
        }
    }

    public string? ReadAnswer(Guid id)
    {
        lock (gate)
        {
            try
            {
                var path = AnswerPath(id);
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report($"could not read the answer of archived job {id}", ex);
                return null;
            }
        }
    }

    public void Save(ArchivedTextJob job, string? answerJson)
    {
        lock (gate)
        {
            try
            {
                // The answer first: a record that says "succeeded" must never be on the disk before its answer is.
                if (answerJson is null)
                {
                    TryDelete(AnswerPath(job.Id));
                }
                else
                {
                    WriteAtomically(AnswerPath(job.Id), answerJson);
                }

                WriteAtomically(RecordPath(job.Id), JsonSerializer.Serialize(job, JsonOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report($"could not archive text job {job.Id}", ex);
            }
        }
    }

    public void Delete(Guid id)
    {
        lock (gate)
        {
            TryDelete(AnswerPath(id));
            TryDelete(RecordPath(id));
        }
    }

    private string RecordPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    private string AnswerPath(Guid id) => Path.Combine(directory, id.ToString("N") + AnswerSuffix);

    private static void WriteAtomically(string path, string content)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    private IEnumerable<string> Enumerate(string pattern)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"could not list the job directory '{directory}'", ex);
            return [];
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"could not delete '{path}'", ex);
        }
    }

    private void Report(string message, Exception ex) => onError?.Invoke(message, ex);
}
