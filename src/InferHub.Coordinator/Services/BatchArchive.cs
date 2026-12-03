using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 162: a batch that outlives its hub — <c>Batches:Persistence</c>, rule 4's twelfth exception widened to the
/// answers of a batch (162 D1). <b>Nothing here can hold a request</b>: the input file is never written, so a batch the
/// restart caught comes back <c>failed</c>/<c>hub_restarted</c> with the answers it had, never sent again (157 D3's reason).
/// </summary>
public interface IBatchArchive
{
    /// <summary>Whether anything is written at all; checked before a record is built.</summary>
    bool Enabled { get; }

    /// <summary>Whether other members write here too — a coordinator cluster's Postgres (160 D2's terms).</summary>
    bool Shared => false;

    /// <summary>This host's batches and output files, as the previous process left them.</summary>
    BatchArchiveLoad Load();

    void SaveBatch(ArchivedBatch batch);

    /// <summary>One answered line of a running batch: the output line OpenAI's file would hold, written as it arrives.</summary>
    void SaveAnswer(string batchId, ArchivedBatchAnswer answer);

    IReadOnlyList<ArchivedBatchAnswer> ReadAnswers(string batchId);

    /// <summary>An output or error file. An input file never comes here (162 D1).</summary>
    void SaveFile(ArchivedBatchFile file, byte[] bytes);

    void DeleteFile(string id);

    /// <summary>The record and any answers kept for it.</summary>
    void DeleteBatch(string id);

    /// <summary>Phase 162 D4: a batch by id, whoever wrote it, with the member that last wrote it.</summary>
    (ArchivedBatch Batch, string Owner)? FindBatch(string id) => null;

    /// <summary>Phase 162 D4: a file by id, whoever wrote it.</summary>
    (ArchivedBatchFile File, byte[] Bytes)? FindFile(string id) => null;

    /// <summary>Writes <paramref name="failed"/> only while the stored batch is unfinished; false when it had already ended (160 D3).</summary>
    bool FailIfUnfinished(ArchivedBatch failed) => false;

    /// <summary>Deletes what nobody holds any more: ended or made before <paramref name="before"/>, unfinished before <paramref name="unfinishedBefore"/>.</summary>
    int Expire(DateTimeOffset before, DateTimeOffset unfinishedBefore) => 0;
}

public sealed record BatchArchiveLoad(
    IReadOnlyList<ArchivedBatch> Batches,
    IReadOnlyList<(ArchivedBatchFile File, byte[] Bytes)> Files)
{
    public static BatchArchiveLoad Empty { get; } = new([], []);
}

/// <summary>
/// A batch as it survives a restart: names, times and counts, and — while it runs — the <c>custom_id</c> of each line, so the
/// lines a restart left unanswered can be named in the error file (162 D2). <b>No field here could hold a line's body.</b>
/// </summary>
public sealed record ArchivedBatch(
    string Id,
    string ClientId,
    string Endpoint,
    string InputFileId,
    IReadOnlyDictionary<string, string>? Metadata,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? InProgressAt,
    DateTimeOffset? FinalizingAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? FailedAt,
    DateTimeOffset? ExpiredAt,
    DateTimeOffset? CancellingAt,
    DateTimeOffset? CancelledAt,
    string? OutputFileId,
    string? ErrorFileId,
    IReadOnlyList<BatchValidationError>? Errors,
    int Total,
    int Completed,
    int Failed,
    IReadOnlyList<string>? CustomIds = null)
{
    public bool IsTerminal => BatchVocabulary.IsTerminal(Status);

    public DateTimeOffset? EndedAt => CompletedAt ?? FailedAt ?? ExpiredAt ?? CancelledAt;
}

/// <summary>An answered line: its line number in the input, its <c>custom_id</c>, and the output line (the answer — content, rule 7).</summary>
public sealed record ArchivedBatchAnswer(int Number, string CustomId, string Output, bool Succeeded);

public sealed record ArchivedBatchFile(string Id, string ClientId, string Purpose, string Filename, DateTimeOffset CreatedAt);

public static class BatchPersistence
{
    public const string None = "none";
    public const string File = "file";
    public const string Postgres = "postgres";

    public static bool IsKnown(string? value) => Normalise(value) is None or File or Postgres;

    public static string Normalise(string? value) => string.IsNullOrWhiteSpace(value) ? None : value.Trim().ToLowerInvariant();
}

/// <summary>The default: a batch lives as long as the process does, as in 3.122.</summary>
public sealed class NoBatchArchive : IBatchArchive
{
    public static NoBatchArchive Instance { get; } = new();

    public bool Enabled => false;

    public BatchArchiveLoad Load() => BatchArchiveLoad.Empty;

    public void SaveBatch(ArchivedBatch batch)
    {
    }

    public void SaveAnswer(string batchId, ArchivedBatchAnswer answer)
    {
    }

    public IReadOnlyList<ArchivedBatchAnswer> ReadAnswers(string batchId) => [];

    public void SaveFile(ArchivedBatchFile file, byte[] bytes)
    {
    }

    public void DeleteFile(string id)
    {
    }

    public void DeleteBatch(string id)
    {
    }
}

/// <summary>
/// <c>Batches:Persistence=file</c> under <c>Batches:DataDirectory</c>: <c>{batch}.json</c> (the record),
/// <c>{batch}.answers.jsonl</c> (answered lines while it runs, appended, gone when it ends), <c>{file}.json</c> +
/// <c>{file}.jsonl</c> (an output file's name and bytes). A file per thing, as 56 D4 argued: a delete or the window is a
/// <c>File.Delete</c>. Nothing here throws into a batch — a full disk costs the archive, never the run.
/// </summary>
public sealed class FileBatchArchive : IBatchArchive
{
    public const string DefaultDataDirectory = "./data/batches";

    private const string AnswersSuffix = ".answers.jsonl";
    private const string BytesSuffix = ".jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object gate = new();
    private readonly string directory;
    private readonly Action<string, Exception>? onError;

    public FileBatchArchive(string? directory, Action<string, Exception>? onError = null)
    {
        this.directory = string.IsNullOrWhiteSpace(directory) ? DefaultDataDirectory : directory;
        this.onError = onError;
        Directory.CreateDirectory(this.directory);
    }

    public string DataDirectory => directory;

    public bool Enabled => true;

    public BatchArchiveLoad Load()
    {
        lock (gate)
        {
            foreach (var stale in Enumerate("*.tmp"))
            {
                TryDelete(stale);
            }

            var batches = new List<ArchivedBatch>();
            var files = new List<(ArchivedBatchFile, byte[])>();

            foreach (var path in Enumerate("batch_*.json").Where(p => p.EndsWith(".json", StringComparison.Ordinal)))
            {
                if (Read<ArchivedBatch>(path) is { } batch)
                {
                    batches.Add(batch);
                }
            }

            foreach (var path in Enumerate("file-*.json").Where(p => p.EndsWith(".json", StringComparison.Ordinal)))
            {
                var bytesPath = Path.ChangeExtension(path, null) + BytesSuffix;

                if (Read<ArchivedBatchFile>(path) is { } file && TryReadBytes(bytesPath) is { } bytes)
                {
                    files.Add((file, bytes));
                }
                else
                {
                    // A record whose bytes are gone serves nothing; nothing would ever delete it.
                    TryDelete(path);
                    TryDelete(bytesPath);
                }
            }

            // Answers and bytes that belong to nothing are a crash's leftovers, and the only copies of an answer nobody can reach.
            var known = batches.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);

            foreach (var answers in Enumerate("*" + AnswersSuffix))
            {
                if (!known.Contains(Path.GetFileName(answers)[..^AnswersSuffix.Length]))
                {
                    TryDelete(answers);
                }
            }

            var held = files.Select(f => f.Item1.Id).ToHashSet(StringComparer.Ordinal);

            foreach (var bytes in Enumerate("file-*" + BytesSuffix))
            {
                if (!held.Contains(Path.GetFileName(bytes)[..^BytesSuffix.Length]))
                {
                    TryDelete(bytes);
                }
            }

            return new BatchArchiveLoad(batches, files);
        }
    }

    public void SaveBatch(ArchivedBatch batch) => Guarded($"could not archive batch {batch.Id}", () =>
    {
        WriteAtomically(Record(batch.Id), JsonSerializer.Serialize(batch, Json));

        // An ended batch's answers are in its files now; the running copy goes with the status that made it redundant.
        if (batch.IsTerminal)
        {
            TryDelete(Answers(batch.Id));
        }
    });

    public void SaveAnswer(string batchId, ArchivedBatchAnswer answer) => Guarded($"could not keep an answer of batch {batchId}", () =>
        File.AppendAllText(Answers(batchId), JsonSerializer.Serialize(answer, Json) + "\n", Encoding.UTF8));

    public IReadOnlyList<ArchivedBatchAnswer> ReadAnswers(string batchId)
    {
        lock (gate)
        {
            var path = Answers(batchId);
            var answers = new List<ArchivedBatchAnswer>();

            try
            {
                if (!File.Exists(path))
                {
                    return answers;
                }

                foreach (var line in File.ReadAllLines(path))
                {
                    // A torn last line from a crash mid-append is skipped, as the affinity log does (30 D2).
                    try
                    {
                        if (line.Length > 0 && JsonSerializer.Deserialize<ArchivedBatchAnswer>(line, Json) is { } answer)
                        {
                            answers.Add(answer);
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report($"could not read the answers of batch {batchId}", ex);
            }

            return answers;
        }
    }

    public void SaveFile(ArchivedBatchFile file, byte[] bytes) => Guarded($"could not archive file {file.Id}", () =>
    {
        // The bytes first: a record on the disk always has its bytes beside it.
        var temporary = FileBytes(file.Id) + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, FileBytes(file.Id), overwrite: true);
        WriteAtomically(FileRecord(file.Id), JsonSerializer.Serialize(file, Json));
    });

    public void DeleteFile(string id)
    {
        lock (gate)
        {
            TryDelete(FileRecord(id));
            TryDelete(FileBytes(id));
        }
    }

    public void DeleteBatch(string id)
    {
        lock (gate)
        {
            TryDelete(Answers(id));
            TryDelete(Record(id));
        }
    }

    // Ids are minted by the hub ("batch_" / "file-" and 32 hex), but a path is built from them, so anything else is refused.
    private string Record(string id) => Path.Combine(directory, Safe(id) + ".json");

    private string Answers(string id) => Path.Combine(directory, Safe(id) + AnswersSuffix);

    private string FileRecord(string id) => Path.Combine(directory, Safe(id) + ".json");

    private string FileBytes(string id) => Path.Combine(directory, Safe(id) + BytesSuffix);

    private static string Safe(string id) =>
        id.Length is > 0 and <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? id
            : throw new ArgumentException($"'{id}' is not an id this hub minted", nameof(id));

    private void Guarded(string what, Action action)
    {
        lock (gate)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Report(what, ex);
            }
        }
    }

    private T? Read<T>(string path) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Report($"could not read '{path}'", ex);
            return null;
        }
    }

    private byte[]? TryReadBytes(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"could not read '{path}'", ex);
            return null;
        }
    }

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
            Report($"could not list the batch directory '{directory}'", ex);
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
