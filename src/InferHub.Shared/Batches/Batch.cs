namespace InferHub.Shared.Batches;

// Phase 173 D1: moved here from InferHub.Coordinator/Services/Batches.cs so a solo node runs the hub's own book. Nothing in
// this folder references ASP.NET, IOptions or ILogger (rule 1): the hosts pass plain options and a log delegate.

/// <summary>Phase 161: <c>Batches:</c> — OpenAI's Batch API, held in memory. Since 173 the same section on a solo node.</summary>
public sealed class BatchesOptions
{
    public const string SectionName = "Batches";

    /// <summary>Off answers <c>/v1/files</c> and <c>/v1/batches</c> with a 404 naming this key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The largest one upload may be.</summary>
    public long MaxFileBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>Every file the host holds at once — inputs and outputs. Past it an upload is a 503 naming this key.</summary>
    public long MaxStoredBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Lines one batch may hold.</summary>
    public int MaxRequestsPerBatch { get; set; } = 10_000;

    /// <summary>Unfinished batches one client may have; past it a create is a 429.</summary>
    public int MaxActivePerClient { get; set; } = 4;

    /// <summary>Lines of one batch in flight at once, so one batch cannot fill the fleet (or, on a node, every slot).</summary>
    public int Parallel { get; set; } = 4;

    /// <summary>
    /// The class a line runs at while the hub's priority is on (126): <c>background</c> or <c>normal</c>. It only lowers a
    /// client's class. A solo node has no classes and ignores it (173).
    /// </summary>
    public string Priority { get; set; } = "background";

    /// <summary>How long a file and a finished batch are kept, from when they were made or finished.</summary>
    public int RetentionSeconds { get; set; } = 86_400;

    /// <summary>The completion window: past it the lines not yet answered are <c>batch_expired</c> and the batch is <c>expired</c>.</summary>
    public int WindowSeconds { get; set; } = 86_400;

    /// <summary>The dispatch deadline of one line, in place of <c>Dispatcher:TimeoutSeconds</c>.</summary>
    public int LineDeadlineSeconds { get; set; } = 3600;

    /// <summary>
    /// Phase 162: <c>none</c> (default — in memory, as 3.122), <c>file</c> (under <see cref="DataDirectory"/>) or <c>postgres</c> (a
    /// coordinator cluster's own database; never on a node). Kept: a batch's record, the answers of a running one, its output
    /// and error files — never the input file (162 D1).
    /// </summary>
    public string Persistence { get; set; } = BatchPersistence.None;

    /// <summary>Where <c>Persistence=file</c> keeps them. The images set <c>/data/batches</c>.</summary>
    public string DataDirectory { get; set; } = FileBatchArchive.DefaultDataDirectory;

    /// <summary>
    /// What is wrong with these settings, each a sentence naming its key; empty when nothing is. <paramref name="postgresAllowed"/>
    /// is whether this host is a coordinator cluster member (the only place <c>postgres</c> means anything). The hub's
    /// <c>Priority</c> is checked by the hub, which owns the classes.
    /// </summary>
    public IReadOnlyList<string> Problems(bool postgresAllowed = false)
    {
        var failures = new List<string>();

        void AtLeast(long value, long minimum, string key)
        {
            if (value < minimum)
            {
                failures.Add($"{SectionName}:{key} must be >= {minimum} (got {value}).");
            }
        }

        AtLeast(MaxFileBytes, 1, nameof(MaxFileBytes));
        AtLeast(MaxStoredBytes, MaxFileBytes, nameof(MaxStoredBytes));
        AtLeast(MaxRequestsPerBatch, 1, nameof(MaxRequestsPerBatch));
        AtLeast(MaxActivePerClient, 1, nameof(MaxActivePerClient));
        AtLeast(Parallel, 1, nameof(Parallel));
        AtLeast(RetentionSeconds, 1, nameof(RetentionSeconds));
        AtLeast(WindowSeconds, 1, nameof(WindowSeconds));
        AtLeast(LineDeadlineSeconds, 1, nameof(LineDeadlineSeconds));

        // An unknown value would otherwise run as 'none' and drop every batch on the next restart (56's reason).
        if (!BatchPersistence.IsKnown(Persistence))
        {
            failures.Add($"{SectionName}:{nameof(Persistence)} must be 'none', 'file' or 'postgres' (got '{Persistence}').");
        }
        else if (BatchPersistence.Normalise(Persistence) == BatchPersistence.Postgres && !postgresAllowed)
        {
            failures.Add($"{SectionName}:{nameof(Persistence)}=postgres keeps batches in a coordinator cluster's Postgres "
                + "(Cluster:Enabled and Cluster:ConnectionString); here it is 'none' or 'file'.");
        }

        return failures;
    }
}

/// <summary>The endpoints a batch may run, and the purposes a file has (OpenAI's words).</summary>
public static class BatchVocabulary
{
    public const string ChatCompletions = "/v1/chat/completions";
    public const string Completions = "/v1/completions";
    public const string Embeddings = "/v1/embeddings";

    public static readonly IReadOnlyList<string> Endpoints = [ChatCompletions, Completions, Embeddings];

    public const string PurposeBatch = "batch";
    public const string PurposeOutput = "batch_output";

    /// <summary>The only completion window OpenAI accepts; the hub's own length is <c>Batches:WindowSeconds</c>.</summary>
    public const string Window = "24h";

    public const string Validating = "validating";
    public const string Failed = "failed";
    public const string InProgress = "in_progress";
    public const string Finalizing = "finalizing";
    public const string Completed = "completed";
    public const string Expired = "expired";
    public const string Cancelling = "cancelling";
    public const string Cancelled = "cancelled";

    /// <summary>Phase 162: the code of a batch, and of each line, a restart left without an answer.</summary>
    public const string HubRestarted = "hub_restarted";

    public static bool IsTerminal(string status) => status is Completed or Failed or Expired or Cancelled;

    public static readonly IReadOnlyList<string> Statuses = [Validating, InProgress, Finalizing, Cancelling, Completed, Failed, Expired, Cancelled];
}

/// <summary>Phase 162: the batch series of <c>/metrics</c>.</summary>
public sealed record BatchSnapshot(
    IReadOnlyList<(string Status, int Count)> ByStatus,
    long StoredBytes,
    long LinesSucceeded,
    long LinesFailed,
    IReadOnlyList<(string Status, long Count)> Ended);

/// <summary>A file held for a batch: the caller's upload, or a batch's output. Content (rule 7): in memory only, never logged.</summary>
public sealed class BatchFile(string id, string clientId, string purpose, string filename, byte[] bytes, DateTimeOffset createdAt)
{
    public string Id { get; } = id;

    public string ClientId { get; } = clientId;

    public string Purpose { get; } = purpose;

    public string Filename { get; } = filename;

    public byte[] Bytes { get; } = bytes;

    public DateTimeOffset CreatedAt { get; } = createdAt;
}

/// <summary>Why a call about a batch or a file is refused, in OpenAI's error vocabulary.</summary>
public sealed record BatchRefusal(int Status, string Message, string? Param = null, string? Code = null, int? RetryAfterSeconds = null);

/// <summary>One line of a batch: what it asked (held until it ran) and the output line it produced.</summary>
public sealed class BatchLine(int number, string customId, string body)
{
    public int Number { get; } = number;

    public string CustomId { get; } = customId;

    /// <summary>The request, dropped the moment the line has its answer (rule 7: held for the dispatch).</summary>
    public string? Body { get; internal set; } = body;

    /// <summary>The output line, JSONL; null until the line ran.</summary>
    public string? Output { get; internal set; }

    public bool Succeeded { get; internal set; }
}

public sealed class Batch
{
    private readonly object gate = new();

    internal Batch(string id, string clientId, string endpoint, string inputFileId, IReadOnlyDictionary<string, string>? metadata, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        Id = id;
        ClientId = clientId;
        Endpoint = endpoint;
        InputFileId = inputFileId;
        Metadata = metadata;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
    }

    public string Id { get; }

    public string ClientId { get; }

    public string Endpoint { get; }

    public string InputFileId { get; }

    public IReadOnlyDictionary<string, string>? Metadata { get; }

    public string Status { get; private set; } = BatchVocabulary.Validating;

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset ExpiresAt { get; }

    public DateTimeOffset? InProgressAt { get; private set; }

    public DateTimeOffset? FinalizingAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset? FailedAt { get; private set; }

    public DateTimeOffset? ExpiredAt { get; private set; }

    public DateTimeOffset? CancellingAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    public string? OutputFileId { get; private set; }

    public string? ErrorFileId { get; private set; }

    /// <summary>Validation errors, by line: <c>code</c>, <c>message</c>, <c>param</c>, <c>line</c>.</summary>
    public IReadOnlyList<BatchValidationError> Errors { get; private set; } = [];

    /// <summary>
    /// Phase 179: how the lines were spread, when the host was asked to scatter them — counts, rendered with the batch. In memory
    /// only: a batch restored after a restart has none.
    /// </summary>
    public Func<object>? Spread { get; set; }

    private int completed;
    private int failed;
    private int total;
    private IReadOnlyList<BatchLine> lines = [];

    public int Total => total;

    public int CompletedCount => Volatile.Read(ref completed);

    public int FailedCount => Volatile.Read(ref failed);

    /// <summary>The lines while the batch runs; a batch restored from the archive has none, and keeps its counts (162).</summary>
    internal IReadOnlyList<BatchLine> Lines
    {
        get => lines;
        set
        {
            lines = value;
            total = value.Count;
        }
    }

    /// <summary>Phase 162: the record the archive keeps — with each line's <c>custom_id</c> while it runs, and never a body.</summary>
    internal ArchivedBatch ToArchive()
    {
        lock (gate)
        {
            return new ArchivedBatch(
                Id, ClientId, Endpoint, InputFileId, Metadata, Status, CreatedAt, ExpiresAt, InProgressAt, FinalizingAt, CompletedAt,
                FailedAt, ExpiredAt, CancellingAt, CancelledAt, OutputFileId, ErrorFileId, Errors.Count == 0 ? null : Errors,
                Total, CompletedCount, FailedCount,
                IsTerminal ? null : Lines.Select(l => l.CustomId).ToArray());
        }
    }

    /// <summary>Phase 162: a batch as the archive kept it. Only an ended one is restored to be served; it has no lines.</summary>
    internal static Batch Restore(ArchivedBatch record)
    {
        var batch = new Batch(record.Id, record.ClientId, record.Endpoint, record.InputFileId, record.Metadata, record.CreatedAt, record.ExpiresAt)
        {
            Status = record.Status,
            InProgressAt = record.InProgressAt,
            FinalizingAt = record.FinalizingAt,
            CompletedAt = record.CompletedAt,
            FailedAt = record.FailedAt,
            ExpiredAt = record.ExpiredAt,
            CancellingAt = record.CancellingAt,
            CancelledAt = record.CancelledAt,
            OutputFileId = record.OutputFileId,
            ErrorFileId = record.ErrorFileId,
            Errors = record.Errors ?? []
        };

        batch.total = record.Total;
        batch.completed = record.Completed;
        batch.failed = record.Failed;
        batch.Cancellation.Dispose();
        return batch;
    }

    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>When it reached a terminal status — what the retention window counts from.</summary>
    public DateTimeOffset? EndedAt => CompletedAt ?? FailedAt ?? ExpiredAt ?? CancelledAt;

    public bool IsTerminal => Status is BatchVocabulary.Completed or BatchVocabulary.Failed or BatchVocabulary.Expired or BatchVocabulary.Cancelled;

    public bool IsActive => !IsTerminal;

    internal void Fail(IReadOnlyList<BatchValidationError> errors, DateTimeOffset now)
    {
        lock (gate)
        {
            Errors = errors;
            Status = BatchVocabulary.Failed;
            FailedAt = now;
        }
    }

    internal void Start(DateTimeOffset now)
    {
        lock (gate)
        {
            if (Status == BatchVocabulary.Validating)
            {
                Status = BatchVocabulary.InProgress;
                InProgressAt = now;
            }
        }
    }

    internal void LineEnded(bool succeeded)
    {
        if (succeeded)
        {
            Interlocked.Increment(ref completed);
        }
        else
        {
            Interlocked.Increment(ref failed);
        }
    }

    /// <summary>False when the batch had already ended or was already being cancelled.</summary>
    internal bool RequestCancel(DateTimeOffset now)
    {
        lock (gate)
        {
            if (IsTerminal || Status == BatchVocabulary.Cancelling)
            {
                return false;
            }

            Status = BatchVocabulary.Cancelling;
            CancellingAt = now;
            return true;
        }
    }

    internal void Finalizing(DateTimeOffset now)
    {
        lock (gate)
        {
            FinalizingAt = now;

            if (Status == BatchVocabulary.InProgress)
            {
                Status = BatchVocabulary.Finalizing;
            }
        }
    }

    internal void End(string status, string? outputFileId, string? errorFileId, DateTimeOffset now)
    {
        lock (gate)
        {
            OutputFileId = outputFileId;
            ErrorFileId = errorFileId;
            Status = status;

            switch (status)
            {
                case BatchVocabulary.Completed: CompletedAt = now; break;
                case BatchVocabulary.Expired: ExpiredAt = now; break;
                case BatchVocabulary.Cancelled: CancelledAt = now; break;
                default: FailedAt = now; break;
            }
        }
    }
}

public sealed record BatchValidationError(string Code, string Message, string? Param = null, int? Line = null);
