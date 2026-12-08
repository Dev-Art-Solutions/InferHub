using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using InferHub.Shared.Vector;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

/// <summary>Phase 161: <c>Batches:</c> — OpenAI's Batch API on the fleet, held in memory.</summary>
public sealed class BatchesOptions
{
    public const string SectionName = "Batches";

    /// <summary>Off answers <c>/v1/files</c> and <c>/v1/batches</c> with a 404 naming this key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The largest one upload may be.</summary>
    public long MaxFileBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>Every file the hub holds at once — inputs and outputs. Past it an upload is a 503 naming this key.</summary>
    public long MaxStoredBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Lines one batch may hold.</summary>
    public int MaxRequestsPerBatch { get; set; } = 10_000;

    /// <summary>Unfinished batches one client may have; past it a create is a 429.</summary>
    public int MaxActivePerClient { get; set; } = 4;

    /// <summary>Lines of one batch in flight at once, so one batch cannot fill the fleet.</summary>
    public int Parallel { get; set; } = 4;

    /// <summary>The class a line runs at while priority is on (126): <c>background</c> or <c>normal</c>. It only lowers a client's class.</summary>
    public string Priority { get; set; } = PriorityClasses.Background;

    /// <summary>How long a file and a finished batch are kept, from when they were made or finished.</summary>
    public int RetentionSeconds { get; set; } = 86_400;

    /// <summary>The completion window: past it the lines not yet answered are <c>batch_expired</c> and the batch is <c>expired</c>.</summary>
    public int WindowSeconds { get; set; } = 86_400;

    /// <summary>The dispatch deadline of one line, in place of <c>Dispatcher:TimeoutSeconds</c>.</summary>
    public int LineDeadlineSeconds { get; set; } = 3600;

    /// <summary>
    /// Phase 162: <c>none</c> (default — in memory, as 3.122), <c>file</c> (under <see cref="DataDirectory"/>) or <c>postgres</c> (a
    /// coordinator cluster's own database). Kept: a batch's record, the answers of a running one, its output and error files —
    /// never the input file (162 D1).
    /// </summary>
    public string Persistence { get; set; } = BatchPersistence.None;

    /// <summary>Where <c>Persistence=file</c> keeps them. The image sets <c>/data/batches</c>.</summary>
    public string DataDirectory { get; set; } = FileBatchArchive.DefaultDataDirectory;
}

public sealed class BatchesOptionsValidator(IOptions<Cluster.ClusterOptions>? cluster = null) : IValidateOptions<BatchesOptions>
{
    public ValidateOptionsResult Validate(string? name, BatchesOptions options)
    {
        var failures = new List<string>();

        void AtLeast(long value, long minimum, string key)
        {
            if (value < minimum)
            {
                failures.Add($"{BatchesOptions.SectionName}:{key} must be >= {minimum} (got {value}).");
            }
        }

        AtLeast(options.MaxFileBytes, 1, nameof(options.MaxFileBytes));
        AtLeast(options.MaxStoredBytes, options.MaxFileBytes, nameof(options.MaxStoredBytes));
        AtLeast(options.MaxRequestsPerBatch, 1, nameof(options.MaxRequestsPerBatch));
        AtLeast(options.MaxActivePerClient, 1, nameof(options.MaxActivePerClient));
        AtLeast(options.Parallel, 1, nameof(options.Parallel));
        AtLeast(options.RetentionSeconds, 1, nameof(options.RetentionSeconds));
        AtLeast(options.WindowSeconds, 1, nameof(options.WindowSeconds));
        AtLeast(options.LineDeadlineSeconds, 1, nameof(options.LineDeadlineSeconds));

        // A batch only lowers a class (126 D2), so essential is not a value it may name.
        if (PriorityClasses.Normalize(options.Priority) is var priority
            && (!PriorityClasses.IsKnown(options.Priority) || priority == PriorityClasses.Essential))
        {
            failures.Add($"{BatchesOptions.SectionName}:{nameof(options.Priority)} must be 'background' or 'normal' (got '{options.Priority}').");
        }

        // An unknown value would otherwise run as 'none' and drop every batch on the next restart (56's reason).
        if (!BatchPersistence.IsKnown(options.Persistence))
        {
            failures.Add($"{BatchesOptions.SectionName}:{nameof(options.Persistence)} must be 'none', 'file' or 'postgres' (got '{options.Persistence}').");
        }
        else if (BatchPersistence.Normalise(options.Persistence) == BatchPersistence.Postgres && cluster?.Value.Enabled != true)
        {
            failures.Add($"{BatchesOptions.SectionName}:{nameof(options.Persistence)}=postgres keeps batches in a coordinator cluster's Postgres "
                + "(Cluster:Enabled and Cluster:ConnectionString); here it is 'none' or 'file'.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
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
internal sealed class BatchLine(int number, string customId, string body)
{
    public int Number { get; } = number;

    public string CustomId { get; } = customId;

    /// <summary>The request, dropped the moment the line has its answer (rule 7: held for the dispatch).</summary>
    public string? Body { get; set; } = body;

    /// <summary>The output line, JSONL; null until the line ran.</summary>
    public string? Output { get; set; }

    public bool Succeeded { get; set; }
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

/// <summary>
/// Phase 161: the hub's batches and the files they read and write. A line is the blocking request
/// <see cref="InferenceCore"/> already runs (chat, completions) or the embed <see cref="IEmbeddingDispatcher"/> runs, sent by
/// the hub on its submitter's behalf, so admission, limits, routing, the queues, organisations, providers and metering are
/// the route's own (161 D1). Everything here is in memory (rule 4) and bounded; unless (162) <c>Batches:Persistence</c> keeps a
/// batch's record, its answers and its output files, a restart loses every file and batch. The input file is never kept.
/// </summary>
public sealed class BatchRegistry
{
    private static readonly JsonSerializerOptions OpenAiJson = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, BatchFile> files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Batch> batches = new(StringComparer.Ordinal);
    private readonly object admit = new();
    private readonly TimeProvider clock;
    private readonly IOptions<BatchesOptions> options;
    private readonly IRouter router;
    private readonly INodeRegistry nodes;
    private readonly IDispatcher dispatcher;
    private readonly IProviderDispatcher providers;
    private readonly IEmbeddingDispatcher embeddings;
    private readonly Metrics metrics;
    private readonly ILogger<BatchRegistry> logger;
    private readonly IBatchArchive archive;
    /// <summary>160 D3: whether a cluster member is alive — set from the peers; a test sets it.</summary>
    internal Func<string, bool>? OwnerAlive { get; set; }
    private long storedBytes;
    private long linesSucceeded;
    private long linesFailed;
    private readonly ConcurrentDictionary<string, long> ended = new(StringComparer.Ordinal);
    private DateTimeOffset lastExpired = DateTimeOffset.MinValue;
    /// <summary>162 D2: set when the hub begins to stop — before its node connections close.</summary>
    private readonly CancellationTokenSource stopping = new();

    public BatchRegistry(
        IOptions<BatchesOptions> options,
        IRouter router,
        INodeRegistry nodes,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        IEmbeddingDispatcher embeddings,
        Metrics metrics,
        ILogger<BatchRegistry> logger,
        TimeProvider? time = null,
        IBatchArchive? archive = null,
        Cluster.ClusterPeers? peers = null)
    {
        this.options = options;
        this.router = router;
        this.nodes = nodes;
        this.dispatcher = dispatcher;
        this.providers = providers;
        this.embeddings = embeddings;
        this.metrics = metrics;
        this.logger = logger;
        this.archive = archive ?? NoBatchArchive.Instance;
        clock = time ?? TimeProvider.System;

        // 160 D3's liveness: a member of an active-active cluster is alive while it heartbeats.
        OwnerAlive = peers is null ? null : owner => peers.Live.Any(peer => string.Equals(peer.Instance, owner, StringComparison.Ordinal));

        if (this.archive.Enabled)
        {
            Restore();
        }
    }

    public BatchesOptions Options => options.Value;

    /// <summary>
    /// 162 D2: the hub is stopping. Its node connections close next, and a line sent then would come back
    /// <c>404 model_not_found</c> or <c>502</c> — the hub's own stop, not the line's answer. So no batch starts another line,
    /// a line that fails from here on is left unanswered, and a batch with lines left is not ended: the next start ends it
    /// <c>hub_restarted</c>, naming those lines for a resubmit. A 200 that arrives meanwhile is kept.
    /// </summary>
    public void HubStopping()
    {
        try
        {
            stopping.Cancel();
        }
        catch (AggregateException ex)
        {
            logger.LogWarning(ex, "A batch line did not take the hub's stop cleanly");
        }
    }

    /// <summary><c>none</c>, <c>file</c> or <c>postgres</c>, as <c>/api/admin/batches</c> and the console report it.</summary>
    public string Persistence => archive.Shared ? BatchPersistence.Postgres : archive.Enabled ? BatchPersistence.File : BatchPersistence.None;


    /// <summary>What <c>/metrics</c> reads (162 D5): every status, held and ended, at zero where there is none.</summary>
    public BatchSnapshot Snapshot()
    {
        var held = batches.Values.GroupBy(b => b.Status).ToDictionary(g => g.Key, g => g.Count());

        return new BatchSnapshot(
            BatchVocabulary.Statuses.Select(s => (s, held.GetValueOrDefault(s))).ToArray(),
            StoredBytes,
            Interlocked.Read(ref linesSucceeded),
            Interlocked.Read(ref linesFailed),
            BatchVocabulary.Statuses.Where(BatchVocabulary.IsTerminal).Select(s => (s, ended.GetValueOrDefault(s))).ToArray());
    }

    public bool Enabled => options.Value.Enabled;

    public long StoredBytes => Interlocked.Read(ref storedBytes);

    public DateTimeOffset Now => clock.GetUtcNow();

    // ---- files ------------------------------------------------------------------------------------------------------

    /// <summary>Keeps an upload. Refused past <see cref="BatchesOptions.MaxStoredBytes"/>, never past it by eviction: nothing a caller still needs is dropped to make room.</summary>
    public (BatchFile? File, BatchRefusal? Refusal) Upload(string clientId, string purpose, string filename, byte[] bytes)
    {
        if (!string.Equals(purpose, BatchVocabulary.PurposeBatch, StringComparison.Ordinal))
        {
            return (null, new BatchRefusal(400, $"purpose '{purpose}' is not one this hub keeps files for; it is 'batch'", "purpose", "invalid_purpose"));
        }

        if (bytes.Length == 0)
        {
            return (null, new BatchRefusal(400, "the file is empty", "file"));
        }

        return Keep(new BatchFile(NewId("file-"), clientId, purpose, filename, bytes, Now));
    }

    private (BatchFile? File, BatchRefusal? Refusal) Keep(BatchFile file, bool force = false)
    {
        lock (admit)
        {
            if (!force && StoredBytes + file.Bytes.Length > options.Value.MaxStoredBytes)
            {
                return (null, new BatchRefusal(503,
                    $"the hub holds {StoredBytes} bytes of batch files and this one would pass {BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxStoredBytes)} "
                    + $"({options.Value.MaxStoredBytes}); delete files you have read, or wait for them to expire",
                    Code: "storage_full", RetryAfterSeconds: 60));
            }

            if (files.TryGetValue(file.Id, out var previous))
            {
                Interlocked.Add(ref storedBytes, -previous.Bytes.Length);
            }

            files[file.Id] = file;
            Interlocked.Add(ref storedBytes, file.Bytes.Length);
        }

        return (file, null);
    }

    /// <summary>Phase 162: an output or error file kept by the archive too. An input file is never written (162 D1).</summary>
    private BatchFile KeepOutput(BatchFile file)
    {
        if (archive.Enabled)
        {
            archive.SaveFile(new ArchivedBatchFile(file.Id, file.ClientId, file.Purpose, file.Filename, file.CreatedAt), file.Bytes);
        }

        return Keep(file, force: true).File!;
    }

    /// <summary>
    /// The caller's file. Another client's id is the 404 of one that never existed (25 D4). In a cluster whose batches are in
    /// its Postgres (162 D4), a file this member does not hold is read from there and held here from then on.
    /// </summary>
    public BatchFile? FindFile(string id, string clientId)
    {
        if (files.TryGetValue(id, out var file))
        {
            return file.ClientId == clientId ? file : null;
        }

        if (!archive.Shared || archive.FindFile(id) is not { } found || found.File.ClientId != clientId)
        {
            return null;
        }

        if (found.File.CreatedAt < Now.AddSeconds(-options.Value.RetentionSeconds))
        {
            archive.DeleteFile(id);
            return null;
        }

        return Keep(FromArchive(found.File, found.Bytes), force: true).File;
    }

    private static BatchFile FromArchive(ArchivedBatchFile file, byte[] bytes) =>
        new(file.Id, file.ClientId, file.Purpose, file.Filename, bytes, file.CreatedAt);

    public bool HoldsFile(string id) => files.ContainsKey(id);

    public IReadOnlyList<BatchFile> FilesOf(string clientId, string? purpose = null) => files.Values
        .Where(f => f.ClientId == clientId && (purpose is null || f.Purpose == purpose))
        .OrderByDescending(f => f.CreatedAt)
        .ToArray();

    public void DeleteFile(BatchFile file)
    {
        lock (admit)
        {
            if (files.TryRemove(file.Id, out _))
            {
                Interlocked.Add(ref storedBytes, -file.Bytes.Length);
            }
        }

        if (archive.Enabled && file.Purpose == BatchVocabulary.PurposeOutput)
        {
            archive.DeleteFile(file.Id);
        }
    }

    public DateTimeOffset ExpiresAt(BatchFile file) => file.CreatedAt.AddSeconds(options.Value.RetentionSeconds);

    // ---- batches ----------------------------------------------------------------------------------------------------

    public Batch? Find(string id, string clientId) => Lookup(id, clientId).Batch;

    /// <summary>
    /// The caller's batch, and (162 D4) when it is not here but runs on a cluster member that is alive, that member's name — so
    /// the caller hears "try again" rather than the 404 of a batch that never existed (160 D3's answer, for a batch).
    /// </summary>
    public (Batch? Batch, string? RunningOn) Lookup(string id, string clientId)
    {
        if (batches.TryGetValue(id, out var batch))
        {
            return (batch.ClientId == clientId ? batch : null, null);
        }

        return archive.Shared ? Adopt(id, clientId) : (null, null);
    }

    /// <summary>
    /// Phase 162 D4: a batch this member does not hold, read from the cluster's Postgres. An ended one is served from there with
    /// its files; an unfinished one whose member is gone was interrupted and is failed with the answers it had — only if it is
    /// still unfinished when the write lands, so a member that finished it meanwhile is believed.
    /// </summary>
    private (Batch? Batch, string? RunningOn) Adopt(string id, string clientId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (archive.FindBatch(id) is not { } found || found.Batch.ClientId != clientId)
            {
                return (null, null);
            }

            var record = found.Batch;

            if (record.IsTerminal)
            {
                if (record.EndedAt is { } at && at < Now.AddSeconds(-options.Value.RetentionSeconds))
                {
                    archive.DeleteBatch(id);
                    return (null, null);
                }

                foreach (var fileId in new[] { record.OutputFileId, record.ErrorFileId }.OfType<string>())
                {
                    FindFile(fileId, clientId);
                }

                return (Hold(Batch.Restore(record)), null);
            }

            if (OwnerAlive?.Invoke(found.Owner) == true)
            {
                // Its member answers for it (the cluster passes the request there); reaching here means it did not answer just now.
                return (null, found.Owner);
            }

            var (failed, outputs) = Interrupted(record, archive.ReadAnswers(id), found.Owner);

            // The claim first, then the files (162 D3): a member that loses the claim writes nothing, so it can never overwrite the
            // files of the member that won, or of the owner that finished a moment earlier — they share ids by design.
            if (archive.FailIfUnfinished(failed))
            {
                logger.LogInformation("Batch {BatchId} was {Status} on '{Member}', which is gone; failed it here with the answers it had", id, record.Status, found.Owner);
                Conclude(failed, outputs);
                return (Hold(Batch.Restore(failed)), null);
            }
        }

        return (null, null);

        Batch Hold(Batch restored)
        {
            lock (admit)
            {
                return batches.GetOrAdd(restored.Id, restored);
            }
        }
    }

    /// <summary>
    /// Phase 162 D2: what a batch the restart caught becomes — <c>failed</c> with <c>hub_restarted</c> (or <c>cancelled</c> if a cancel
    /// was asked), its answered lines in the output and error files in the input's order, and every line with no answer in the
    /// error file under <c>hub_restarted</c>. Nothing is sent again: the request was never written.
    /// </summary>
    internal (ArchivedBatch Record, IReadOnlyList<BatchFile> Files) Interrupted(ArchivedBatch record, IReadOnlyList<ArchivedBatchAnswer> answers, string? member)
    {
        var now = Now;
        var cancelling = record.Status == BatchVocabulary.Cancelling;
        var byId = new Dictionary<string, ArchivedBatchAnswer>(StringComparer.Ordinal);

        foreach (var answer in answers.OrderBy(a => a.Number))
        {
            byId.TryAdd(answer.CustomId, answer);
        }

        var order = record.CustomIds ?? byId.Keys.ToArray();
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var succeeded = 0;

        foreach (var customId in order)
        {
            if (byId.TryGetValue(customId, out var answer))
            {
                (answer.Succeeded ? output : errors).Append(answer.Output).Append('\n');
                succeeded += answer.Succeeded ? 1 : 0;
                continue;
            }

            errors.Append(cancelling
                ? Unanswered(customId, "batch_cancelled", "the batch was cancelled before this request ran")
                : Unanswered(customId, BatchVocabulary.HubRestarted,
                    "the hub restarted before this request was answered, and it does not keep requests; submit it again")).Append('\n');
        }

        var made = new List<BatchFile>();
        string? outputId = null, errorId = null;

        if (output.Length > 0)
        {
            made.Add(new BatchFile(outputId = OutputFileId(record.Id, "output"), record.ClientId, BatchVocabulary.PurposeOutput,
                $"{record.Id}_output.jsonl", Encoding.UTF8.GetBytes(output.ToString()), now));
        }

        if (errors.Length > 0)
        {
            made.Add(new BatchFile(errorId = OutputFileId(record.Id, "error"), record.ClientId, BatchVocabulary.PurposeOutput,
                $"{record.Id}_error.jsonl", Encoding.UTF8.GetBytes(errors.ToString()), now));
        }

        var where = member is null ? "" : $" on '{member}'";
        var failedRecord = record with
        {
            Status = cancelling ? BatchVocabulary.Cancelled : BatchVocabulary.Failed,
            FailedAt = cancelling ? null : now,
            CancelledAt = cancelling ? now : null,
            OutputFileId = outputId,
            ErrorFileId = errorId,
            Errors = cancelling ? record.Errors : [new BatchValidationError(BatchVocabulary.HubRestarted,
                $"the hub restarted while this batch ran{where}: {succeeded} of {record.Total} requests were answered and are in the output file; "
                + $"the error file holds the rest, and the {record.Total - byId.Count} with no answer carry the code '{BatchVocabulary.HubRestarted}' — submit those again")],
            Completed = succeeded,
            Failed = record.Total - succeeded,
            CustomIds = null
        };

        return (failedRecord, made);
    }

    /// <summary>
    /// Phase 162 D3: a batch's output and error files have ids made from the batch's, so writing them twice — a crash between the
    /// files and the record, two members failing one batch — writes the same file and leaves no orphan.
    /// </summary>
    internal static string OutputFileId(string batchId, string which) =>
        "file-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(batchId + ":" + which)))[..32];

    public bool HoldsBatch(string id) => batches.ContainsKey(id);

    public IReadOnlyList<Batch> BatchesOf(string clientId) =>
        batches.Values.Where(b => b.ClientId == clientId).OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<Batch> All() => batches.Values.OrderByDescending(b => b.CreatedAt).ToArray();

    /// <summary>
    /// D4: the create call validates the file, and a file that is not a batch is a batch created <c>failed</c> with its errors
    /// by line — OpenAI's answer — never one half-run. A well-formed one starts at once.
    /// </summary>
    internal (Batch? Batch, BatchRefusal? Refusal) Create(
        InferenceCore.ClientContext context,
        string? inputFileId,
        string? endpoint,
        string? completionWindow,
        IReadOnlyDictionary<string, string>? metadata,
        ProviderSteer steer)
    {
        if (string.IsNullOrWhiteSpace(inputFileId))
        {
            return (null, new BatchRefusal(400, "input_file_id is required", "input_file_id"));
        }

        if (endpoint is null || !BatchVocabulary.Endpoints.Contains(endpoint))
        {
            return (null, new BatchRefusal(400,
                $"endpoint '{endpoint}' is not one a batch runs; it is {string.Join(", ", BatchVocabulary.Endpoints.Select(e => $"'{e}'"))}", "endpoint"));
        }

        if (completionWindow != BatchVocabulary.Window)
        {
            return (null, new BatchRefusal(400, $"completion_window '{completionWindow}' is not supported; it is '{BatchVocabulary.Window}'", "completion_window"));
        }

        if (FindFile(inputFileId, context.Client.Id) is not { } file)
        {
            return (null, new BatchRefusal(404, $"file '{inputFileId}' not found", "input_file_id", "file_not_found"));
        }

        if (file.Purpose != BatchVocabulary.PurposeBatch)
        {
            return (null, new BatchRefusal(400, $"file '{inputFileId}' has purpose '{file.Purpose}'; a batch reads a file uploaded with purpose 'batch'", "input_file_id"));
        }

        var now = Now;
        Batch batch;

        lock (admit)
        {
            var mine = batches.Values.Count(b => b.IsActive && b.ClientId == context.Client.Id);

            if (mine >= options.Value.MaxActivePerClient)
            {
                return (null, new BatchRefusal(429,
                    $"this client already has {mine} unfinished batches ({BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxActivePerClient)}); "
                    + "wait for one to finish or cancel one", Code: "batch_limit", RetryAfterSeconds: 30));
            }

            batch = new Batch(NewId("batch_"), context.Client.Id, endpoint, file.Id, metadata, now, now.AddSeconds(options.Value.WindowSeconds));
            batches[batch.Id] = batch;
        }

        var (lines, errors) = Parse(file.Bytes, endpoint, options.Value.MaxRequestsPerBatch);

        if (errors.Count > 0)
        {
            batch.Fail(errors, now);
            Ended(batch);
            logger.LogInformation("Batch {BatchId} for client {ClientId} failed validation with {Errors} error(s)", batch.Id, context.Client.Id, errors.Count);
            return (batch, null);
        }

        batch.Lines = lines;
        Save(batch);

        // Counts and names — never a line (rule 7).
        logger.LogInformation("Accepted batch {BatchId}: {Lines} line(s) for {Endpoint} from client {ClientId}", batch.Id, lines.Count, endpoint, context.Client.Id);

        var organisation = OrganisationScope.Current;

        // The batch outlives the request that created it, so it takes nothing of that request's flow with it but the
        // organisation it is routed in (130), entered again in the run — 150's reason.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => RunAsync(batch, context, steer, organisation));
        }

        return (batch, null);
    }

    /// <summary>Asks a batch to stop: no line starts after this, the ones in flight are cancelled, the ones answered are kept.</summary>
    public bool Cancel(Batch batch)
    {
        if (!batch.RequestCancel(Now))
        {
            return false;
        }

        // Written before the cancel lands: a restart after it ends the batch `cancelled`, not `failed` (162 D2).
        Save(batch);

        try
        {
            batch.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return true;
    }

    private void Save(Batch batch)
    {
        if (archive.Enabled)
        {
            archive.SaveBatch(batch.ToArchive());
        }
    }

    private void Ended(Batch batch)
    {
        Save(batch);
        ended.AddOrUpdate(batch.Status, 1, (_, count) => count + 1);
    }

    /// <summary>Files past the window, and finished batches past it. A file a running batch reads is not needed: the batch holds its lines.</summary>
    public void Sweep()
    {
        var cutoff = Now.AddSeconds(-options.Value.RetentionSeconds);

        foreach (var file in files.Values.Where(f => f.CreatedAt < cutoff))
        {
            DeleteFile(file);
        }

        foreach (var batch in batches.Values.Where(b => b.EndedAt is { } ended && ended < cutoff))
        {
            if (batches.TryRemove(batch.Id, out _) && archive.Enabled)
            {
                archive.DeleteBatch(batch.Id);
            }
        }

        // 160 D2's reason: a member that stopped never sweeps its own rows again, so the shared tables are swept by whoever is up.
        // Nothing unfinished lives longer than the window plus one line's deadline.
        if (archive.Shared && Now - lastExpired >= TimeSpan.FromMinutes(1))
        {
            lastExpired = Now;
            var settings = options.Value;
            archive.Expire(cutoff, cutoff.AddSeconds(-(settings.WindowSeconds + settings.LineDeadlineSeconds)));
        }
    }

    /// <summary>
    /// Phase 162 D2: what the archive kept, read before any route answers (157 D2). An ended batch past the window is deleted, an
    /// ended one within it is served; one the restart caught is ended now with the answers it had and never sent again. A file
    /// past the window is deleted.
    /// </summary>
    private void Restore()
    {
        var load = archive.Load();
        var cutoff = Now.AddSeconds(-options.Value.RetentionSeconds);
        var restored = 0;
        var interrupted = 0;

        foreach (var (file, bytes) in load.Files)
        {
            if (file.CreatedAt < cutoff)
            {
                archive.DeleteFile(file.Id);
                continue;
            }

            Keep(FromArchive(file, bytes), force: true);
        }

        foreach (var record in load.Batches)
        {
            if (record.IsTerminal)
            {
                if (record.EndedAt is { } at && at < cutoff)
                {
                    archive.DeleteBatch(record.Id);
                    continue;
                }

                batches[record.Id] = Batch.Restore(record);
                restored++;
                continue;
            }

            var (failed, outputs) = Interrupted(record, archive.ReadAnswers(record.Id), member: null);

            // In a cluster another member may have ended it while this one was down (162 D4); its record is then the truth, and
            // this member writes nothing. Alone, the record is this host's to write.
            if (!archive.Shared || archive.FailIfUnfinished(failed))
            {
                Conclude(failed, outputs);
                batches[record.Id] = Batch.Restore(failed);
                interrupted++;
            }
        }

        if (restored + interrupted > 0)
        {
            logger.LogInformation(
                "Restored {Restored} ended batch(es) and ended {Interrupted} the restart interrupted ({Key}={Persistence})",
                restored, interrupted, $"{BatchesOptions.SectionName}:{nameof(BatchesOptions.Persistence)}", Persistence);
        }

    }

    /// <summary>
    /// The files of a batch this member has ended for a restart, then its record again — which is what drops the answers it was
    /// built from (162 D3). A member that dies between the claim and the files leaves a record naming files that are not there — named,
    /// not fixed: the answers stay in the archive until the window expires them, and the caller is told the batch ended.
    /// </summary>
    private void Conclude(ArchivedBatch failed, IReadOnlyList<BatchFile> outputs)
    {
        foreach (var file in outputs)
        {
            KeepOutput(file);
        }

        archive.SaveBatch(failed);
    }

    internal static (IReadOnlyList<BatchLine> Lines, IReadOnlyList<BatchValidationError> Errors) Parse(byte[] bytes, string endpoint, int maxRequests)
    {
        const int MaxErrors = 100;
        var lines = new List<BatchLine>();
        var errors = new List<BatchValidationError>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string text;

        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return ([], [new BatchValidationError("invalid_file", "the file is not UTF-8 text")]);
        }

        var number = 0;

        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.TrimEnd('\r');

            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (errors.Count >= MaxErrors)
            {
                break;
            }

            void Error(string code, string message, string? param = null) => errors.Add(new BatchValidationError(code, message, param, number));

            JsonObject? item;

            try
            {
                item = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                item = null;
            }

            if (item is null)
            {
                Error("invalid_json_line", "this line is not a JSON object");
                continue;
            }

            var customId = (item["custom_id"] as JsonValue)?.TryGetValue<string>(out var id) == true ? id : null;

            if (string.IsNullOrEmpty(customId))
            {
                Error("missing_required_parameter", "custom_id is required", "custom_id");
                continue;
            }

            if (!seen.Add(customId))
            {
                Error("duplicate_custom_id", $"custom_id '{customId}' is used by an earlier line; each must be unique", "custom_id");
                continue;
            }

            var method = (item["method"] as JsonValue)?.TryGetValue<string>(out var m) == true ? m : null;

            if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                Error("invalid_request", $"method '{method}' is not supported; it is 'POST'", "method");
                continue;
            }

            var url = (item["url"] as JsonValue)?.TryGetValue<string>(out var u) == true ? u : null;

            if (!string.Equals(url, endpoint, StringComparison.Ordinal))
            {
                Error("mismatched_endpoint", $"url '{url}' is not the batch's endpoint '{endpoint}'", "url");
                continue;
            }

            if (item["body"] is not JsonObject body)
            {
                Error("missing_required_parameter", "body is required and is a JSON object", "body");
                continue;
            }

            if ((body["model"] as JsonValue)?.TryGetValue<string>(out var model) != true || string.IsNullOrWhiteSpace(model))
            {
                Error("missing_required_parameter", "body.model is required", "body.model");
                continue;
            }

            lines.Add(new BatchLine(number, customId, body.ToJsonString()));
        }

        if (errors.Count == 0 && lines.Count == 0)
        {
            errors.Add(new BatchValidationError("empty_file", "the file has no requests"));
        }

        if (lines.Count > maxRequests)
        {
            errors.Add(new BatchValidationError("too_many_requests",
                $"the file has {lines.Count} requests and a batch holds at most {maxRequests} ({BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxRequestsPerBatch)})"));
        }

        return (lines, errors);
    }

    private async Task RunAsync(Batch batch, InferenceCore.ClientContext context, ProviderSteer steer, OrganisationScope? organisation)
    {
        var settings = options.Value;
        var cancellation = batch.Cancellation;
        var window = batch.ExpiresAt - Now;
        cancellation.CancelAfter(window > TimeSpan.Zero ? window : TimeSpan.Zero);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, stopping.Token);
        var token = linked.Token;

        context = LineContext(context, settings);

        using var inOrganisation = OrganisationScope.Enter(organisation);
        using var attributed = EmbeddingAttribution.Enter(context.Client, context.Priority is null ? null : context.PriorityClass);
        batch.Start(Now);
        Save(batch);

        try
        {
            using var gate = new SemaphoreSlim(settings.Parallel);
            var running = new List<Task>(batch.Lines.Count);

            foreach (var line in batch.Lines)
            {
                try
                {
                    await gate.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                running.Add(RunOneAsync(line));
            }

            await Task.WhenAll(running);

            async Task RunOneAsync(BatchLine line)
            {
                try
                {
                    await RunLineAsync(batch, line, context, steer, token);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Batch {BatchId} stopped on an error of the hub's own", batch.Id);
        }

        if (stopping.IsCancellationRequested && batch.Lines.Any(l => l.Output is null))
        {
            // 162 D2: left as it is; the next start ends it hub_restarted with the answers it has.
            logger.LogInformation("Batch {BatchId} left for the restart: {Completed} answered, {Failed} failed, of {Total}",
                batch.Id, batch.CompletedCount, batch.FailedCount, batch.Total);
            return;
        }

        Finish(batch);
    }

    /// <summary>D2: a line runs at the batch's class, or the client's if that is lower — a batch only lowers (126 D2). With priority off, as asked.</summary>
    internal static InferenceCore.ClientContext LineContext(InferenceCore.ClientContext context, BatchesOptions settings) =>
        context.Priority is not null && PriorityClasses.Rank(settings.Priority) < PriorityClasses.Rank(context.PriorityClass)
            ? context with { PriorityClass = PriorityClasses.Normalize(settings.Priority) }
            : context;

    private async Task RunLineAsync(Batch batch, BatchLine line, InferenceCore.ClientContext context, ProviderSteer steer, CancellationToken token)
    {
        var requestId = NewId("req_");

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var (status, body, retryAfter) = await DispatchLineAsync(batch.Endpoint, line.Body!, context, steer, token);

                // D2: the fleet, or this client's own limits, saying "not now" — waited out until the window ends.
                if (status is StatusCodes.Status503ServiceUnavailable or StatusCodes.Status429TooManyRequests)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(retryAfter ?? 5, 1, 30)), clock, token);
                    continue;
                }

                if (status != StatusCodes.Status200OK && stopping.IsCancellationRequested)
                {
                    return; // 162 D2: the hub's own stop answered it, not the fleet — left for the resubmit.
                }

                Answer(batch, line, Output(line, requestId, status, body), status == StatusCodes.Status200OK);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Finish writes what the line is: cancelled or expired, never sent again.
        }
    }

    /// <summary>A line's answer. One that came back from the fleet is kept by the archive as it arrives (162 D2), so a restart keeps it.</summary>
    private void Answer(Batch batch, BatchLine line, string output, bool succeeded, bool answered = true)
    {
        line.Output = output;
        line.Succeeded = succeeded;
        line.Body = null;
        batch.LineEnded(succeeded);
        Interlocked.Increment(ref succeeded ? ref linesSucceeded : ref linesFailed);

        if (answered && archive.Enabled)
        {
            archive.SaveAnswer(batch.Id, new ArchivedBatchAnswer(line.Number, line.CustomId, output, succeeded));
        }
    }

    /// <summary>One line, sent: the status and the body an HTTP caller of that endpoint would have got.</summary>
    private async Task<(int Status, JsonNode? Body, int? RetryAfter)> DispatchLineAsync(
        string endpoint, string body, InferenceCore.ClientContext context, ProviderSteer steer, CancellationToken token)
    {
        try
        {
            if (endpoint == BatchVocabulary.Embeddings)
            {
                return await EmbedAsync(body, context, token);
            }

            var chat = endpoint == BatchVocabulary.ChatCompletions;
            var request = JsonNode.Parse(body)!.AsObject();

            // A line is answered whole: a stream has nobody reading it.
            request["stream"] = false;
            request.Remove("stream_options");

            string ollamaJson, model;

            if (chat)
            {
                var typed = request.Deserialize<ChatCompletionRequest>(OpenAiJson)!;
                ollamaJson = RequestTranslator.ToOllamaChat(typed);
                model = typed.Model!;
            }
            else
            {
                var typed = request.Deserialize<CompletionRequest>(OpenAiJson)!;
                ollamaJson = RequestTranslator.ToOllamaGenerate(typed);
                model = typed.Model!;
            }

            using var deadline = DispatchDeadlineScope.Enter(new DispatchDeadline(
                CapabilityKinds.ForJobKind(chat ? "chat" : "generate"),
                TimeSpan.FromSeconds(options.Value.LineDeadlineSeconds),
                $"{BatchesOptions.SectionName}:{nameof(BatchesOptions.LineDeadlineSeconds)}"));

            var outcome = await InferenceCore.DispatchAsync(
                chat ? "chat" : "generate", ollamaJson, model, stream: false, conversationKey: null, context,
                router, nodes, dispatcher, providers, metrics, logger, token, steer);

            if (outcome.IsError)
            {
                return (outcome.ErrorStatus!.Value, ErrorEnvelope(outcome.ErrorStatus.Value, outcome.ErrorMessage!), outcome.RetryAfterSeconds);
            }

            var created = Now.ToUnixTimeSeconds();
            var json = outcome.ResponseJson ?? "{}";

            object? answer = chat
                ? ResponseTranslator.ParseChat(json) is { } c ? ResponseTranslator.ToChatCompletion(c, ResponseTranslator.NewCompletionId(), created, model) : null
                : ResponseTranslator.ParseGenerate(json) is { } g ? ResponseTranslator.ToCompletion(g, ResponseTranslator.NewLegacyCompletionId(), created, model) : null;

            return answer is null
                ? (502, ErrorEnvelope(502, "node returned an unreadable response"), null)
                : (200, JsonSerializer.SerializeToNode(answer, OpenAiJson), null);
        }
        catch (OpenAiRequestException ex)
        {
            return (ex.StatusCode, JsonSerializer.SerializeToNode(OpenAiErrorEnvelope.Create(ex.Message, ex.Type, ex.Code, ex.Param), OpenAiJson), null);
        }
        catch (JsonException ex)
        {
            return (400, ErrorEnvelope(400, $"the line's body is not a request for {endpoint}: {ex.Message}"), null);
        }
        catch (TimeoutException ex)
        {
            return (504, ErrorEnvelope(504, ex.Message), null);
        }
        catch (NodeDisconnectedException ex)
        {
            return (502, ErrorEnvelope(502, ex.Message), null);
        }
    }

    private async Task<(int Status, JsonNode? Body, int? RetryAfter)> EmbedAsync(string body, InferenceCore.ClientContext context, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<OpenAiEmbeddingsRequest>(body, OpenAiJson)!;
        var ollamaJson = RequestTranslator.ToOllamaEmbed(request);
        var base64 = string.Equals(request.EncodingFormat, "base64", StringComparison.OrdinalIgnoreCase);

        // Phase 167: a line takes the door /v1/embeddings takes — its submitter's limits, the wait for a full fleet. A
        // 429 or a 503 is waited out by the line (161 D2); a 402 or a 404 is its answer.
        var outcome = await EmbedEdge.RunAsync(context, nodes, ollamaJson, request.Model, embeddings, logger, token);

        if (!outcome.Answered)
        {
            return outcome.Ending switch
            {
                EmbedEdge.Ending.NoModel => (404, JsonSerializer.SerializeToNode(
                    OpenAiErrorEnvelope.Create(outcome.Message!, OpenAiErrorTypes.NotFound, "model_not_found", "model"), OpenAiJson), null),
                EmbedEdge.Ending.Failed => (502, ErrorEnvelope(502, outcome.Message!), null),
                _ => (outcome.Status, ErrorEnvelope(outcome.Status, outcome.Message!), outcome.RetryAfterSeconds)
            };
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(outcome.ResponseJson!, OpenAiJson);

        return ollama is null || ollama.Embeddings.Count == 0
            ? (502, ErrorEnvelope(502, "embed response had no vectors"), null)
            : (200, JsonSerializer.SerializeToNode(ResponseTranslator.ToEmbeddings(ollama, request.Model!, base64), OpenAiJson), null);
    }

    private static JsonNode? ErrorEnvelope(int status, string message)
    {
        var (type, code) = status switch
        {
            404 => (OpenAiErrorTypes.NotFound, "model_not_found"),
            429 => (OpenAiErrorTypes.RateLimit, "rate_limit_exceeded"),
            402 => (OpenAiErrorTypes.RateLimit, "insufficient_quota"),
            < 500 => (OpenAiErrorTypes.InvalidRequest, (string?)null),
            _ => (OpenAiErrorTypes.ApiError, (string?)null)
        };

        return JsonSerializer.SerializeToNode(OpenAiErrorEnvelope.Create(message, type, code, null), OpenAiJson);
    }

    private static string Output(BatchLine line, string requestId, int status, JsonNode? body) => new JsonObject
    {
        ["id"] = NewId("batch_req_"),
        ["custom_id"] = line.CustomId,
        ["response"] = new JsonObject
        {
            ["status_code"] = status,
            ["request_id"] = requestId,
            ["body"] = body
        },
        ["error"] = null
    }.ToJsonString();

    private static string Unanswered(string customId, string code, string message) => new JsonObject
    {
        ["id"] = NewId("batch_req_"),
        ["custom_id"] = customId,
        ["response"] = null,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    }.ToJsonString();

    /// <summary>The output file holds the lines answered 200, the error file every other line, each in the input's order.</summary>
    private void Finish(Batch batch)
    {
        var now = Now;
        batch.Finalizing(now);

        var cancelled = batch.Status == BatchVocabulary.Cancelling;
        var expired = !cancelled && batch.Cancellation.IsCancellationRequested;

        foreach (var line in batch.Lines.Where(l => l.Output is null))
        {
            var (code, message) = cancelled
                ? ("batch_cancelled", "the batch was cancelled before this request ran")
                : expired
                    ? ("batch_expired", $"the batch's completion window ({BatchVocabulary.Window}, {BatchesOptions.SectionName}:{nameof(BatchesOptions.WindowSeconds)}) ended before this request ran")
                    : ("batch_error", "the hub stopped this batch before this request ran");

            Answer(batch, line, Unanswered(line.CustomId, code, message), succeeded: false, answered: false);
        }

        var output = Join(batch.Lines.Where(l => l.Succeeded));
        var errors = Join(batch.Lines.Where(l => !l.Succeeded));

        // The answers are kept whatever the storage cap says: they were paid for, and the cap refuses the next upload instead.
        // The files are written before the record that names them (162 D3), under ids made from the batch's.
        var outputFile = output.Length > 0 ? KeepOutput(new BatchFile(OutputFileId(batch.Id, "output"), batch.ClientId, BatchVocabulary.PurposeOutput, $"{batch.Id}_output.jsonl", output, now)) : null;
        var errorFile = errors.Length > 0 ? KeepOutput(new BatchFile(OutputFileId(batch.Id, "error"), batch.ClientId, BatchVocabulary.PurposeOutput, $"{batch.Id}_error.jsonl", errors, now)) : null;

        foreach (var line in batch.Lines)
        {
            line.Output = null;
            line.Body = null;
        }

        var status = cancelled ? BatchVocabulary.Cancelled : expired ? BatchVocabulary.Expired : BatchVocabulary.Completed;
        batch.End(status, outputFile?.Id, errorFile?.Id, Now);
        Ended(batch);
        batch.Cancellation.Dispose();

        logger.LogInformation(
            "Batch {BatchId} {Status} after {Seconds:F1} s: {Completed} answered, {Failed} failed, of {Total}",
            batch.Id, status, (Now - batch.CreatedAt).TotalSeconds, batch.CompletedCount, batch.FailedCount, batch.Total);

        static byte[] Join(IEnumerable<BatchLine> lines)
        {
            var text = new StringBuilder();

            foreach (var line in lines)
            {
                text.Append(line.Output).Append('\n');
            }

            return Encoding.UTF8.GetBytes(text.ToString());
        }
    }

    private static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N");
}

public sealed class BatchSweeper(BatchRegistry batches, IHostApplicationLifetime lifetime, ILogger<BatchSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 162 D2: ApplicationStopping fires before the server stops and closes the node connections.
        using var stop = lifetime.ApplicationStopping.Register(batches.HubStopping);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                batches.Sweep();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The batch sweep failed");
            }
        }
    }
}
