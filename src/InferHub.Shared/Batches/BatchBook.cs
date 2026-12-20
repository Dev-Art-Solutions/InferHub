using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InferHub.Shared.Batches;

/// <summary>What one line came back as: the status and the body an HTTP caller of its endpoint would have got.</summary>
/// <param name="RetryAfterSeconds">Set with a 429 or a 503: how long the line waits before it is sent again (161 D2).</param>
public readonly record struct BatchLineAnswer(int Status, JsonNode? Body, int? RetryAfterSeconds = null);

/// <summary>Sends one line of a batch to the endpoint the batch runs, on the host's own path.</summary>
/// <param name="index">Which of the batch's lines this is, from 0 (phase 179): the same for every attempt at it.</param>
public delegate Task<BatchLineAnswer> BatchLineSender(string endpoint, string body, int index, CancellationToken cancellationToken);

/// <summary>
/// Phase 161, moved here by 173 (D1): a host's batches and the files they read and write — the coordinator's and, since 173, a
/// solo node's — with the caps, the window, the cancel, the output and error files and 162's archive, written once. What
/// sends a line is each host's own (a <see cref="BatchLineSender"/>): the hub's <c>InferenceCore</c>, a node's own engine. So
/// "which lines go in the error file, in which order" cannot have two answers (159 D1's reason, for batches).
/// </summary>
/// <remarks>
/// Everything is in memory (rule 4) and bounded; unless (162) <c>Batches:Persistence</c> keeps a batch's record, its answers
/// and its output files, a restart loses every file and batch. The input file is never kept. A plain class (rule 2): it logs
/// through the delegates the host passes.
/// </remarks>
public sealed class BatchBook
{
    public static readonly JsonSerializerOptions OpenAiJson = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, BatchFile> files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Batch> batches = new(StringComparer.Ordinal);
    private readonly object admit = new();
    private readonly TimeProvider clock;
    private readonly IBatchArchive archive;
    private readonly string host;
    private readonly Action<string>? info;
    private readonly Action<string, Exception>? warn;
    private long storedBytes;
    private long linesSucceeded;
    private long linesFailed;
    private readonly ConcurrentDictionary<string, long> ended = new(StringComparer.Ordinal);
    private DateTimeOffset lastExpired = DateTimeOffset.MinValue;
    /// <summary>162 D2: set when the host begins to stop — before its node connections (or its engine) go.</summary>
    private readonly CancellationTokenSource stopping = new();

    /// <param name="host">What this host calls itself in a sentence ("hub", "node").</param>
    public BatchBook(
        BatchesOptions options,
        IBatchArchive? archive,
        TimeProvider? time,
        string host,
        Action<string>? info = null,
        Action<string, Exception>? warn = null)
    {
        Options = options;
        this.archive = archive ?? NoBatchArchive.Instance;
        clock = time ?? TimeProvider.System;
        this.host = host;
        this.info = info;
        this.warn = warn;

        if (this.archive.Enabled)
        {
            Restore();
        }
    }

    public BatchesOptions Options { get; }

    /// <summary>160 D3's liveness: whether a cluster member is alive. Unset (a lone host): nobody else is.</summary>
    public Func<string, bool>? OwnerAlive { get; set; }

    /// <summary>
    /// 162 D2: the host is stopping. What sends a line goes next, and a line sent then would come back <c>404</c> or
    /// <c>502</c> — the host's own stop, not the line's answer. So no batch starts another line, a line that fails from here on
    /// is left unanswered, and a batch with lines left is not ended: the next start ends it <c>hub_restarted</c>, naming those
    /// lines for a resubmit. A 200 that arrives meanwhile is kept.
    /// </summary>
    public void Stopping()
    {
        try
        {
            stopping.Cancel();
        }
        catch (AggregateException ex)
        {
            warn?.Invoke("A batch line did not take the stop cleanly", ex);
        }
    }

    /// <summary><c>none</c>, <c>file</c> or <c>postgres</c>, as a listing reports it.</summary>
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

    public bool Enabled => Options.Enabled;

    public long StoredBytes => Interlocked.Read(ref storedBytes);

    public DateTimeOffset Now => clock.GetUtcNow();

    public TimeProvider Clock => clock;

    // ---- files ------------------------------------------------------------------------------------------------------

    /// <summary>Keeps an upload. Refused past <see cref="BatchesOptions.MaxStoredBytes"/>, never past it by eviction: nothing a caller still needs is dropped to make room.</summary>
    public (BatchFile? File, BatchRefusal? Refusal) Upload(string clientId, string purpose, string filename, byte[] bytes)
    {
        if (!string.Equals(purpose, BatchVocabulary.PurposeBatch, StringComparison.Ordinal))
        {
            return (null, new BatchRefusal(400, $"purpose '{purpose}' is not one this {host} keeps files for; it is 'batch'", "purpose", "invalid_purpose"));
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
            if (!force && StoredBytes + file.Bytes.Length > Options.MaxStoredBytes)
            {
                return (null, new BatchRefusal(503,
                    $"the {host} holds {StoredBytes} bytes of batch files and this one would pass {BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxStoredBytes)} "
                    + $"({Options.MaxStoredBytes}); delete files you have read, or wait for them to expire",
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

        if (found.File.CreatedAt < Now.AddSeconds(-Options.RetentionSeconds))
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

    public DateTimeOffset ExpiresAt(BatchFile file) => file.CreatedAt.AddSeconds(Options.RetentionSeconds);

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
                if (record.EndedAt is { } at && at < Now.AddSeconds(-Options.RetentionSeconds))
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
                info?.Invoke($"Batch {id} was {record.Status} on '{found.Owner}', which is gone; failed it here with the answers it had");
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
    public (ArchivedBatch Record, IReadOnlyList<BatchFile> Files) Interrupted(ArchivedBatch record, IReadOnlyList<ArchivedBatchAnswer> answers, string? member)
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
                    $"the {host} restarted before this request was answered, and it does not keep requests; submit it again")).Append('\n');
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
                $"the {host} restarted while this batch ran{where}: {succeeded} of {record.Total} requests were answered and are in the output file; "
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
    public static string OutputFileId(string batchId, string which) =>
        "file-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(batchId + ":" + which)))[..32];

    public bool HoldsBatch(string id) => batches.ContainsKey(id);

    public IReadOnlyList<Batch> BatchesOf(string clientId) =>
        batches.Values.Where(b => b.ClientId == clientId).OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<Batch> All() => batches.Values.OrderByDescending(b => b.CreatedAt).ToArray();

    /// <summary>
    /// 161 D4: the create call validates the file, and a file that is not a batch is a batch created <c>failed</c> with its errors
    /// by line — OpenAI's answer — never one half-run. A well-formed one starts at once, its lines sent by <paramref name="send"/>.
    /// </summary>
    public (Batch? Batch, BatchRefusal? Refusal) Create(
        string clientId,
        string? inputFileId,
        string? endpoint,
        string? completionWindow,
        IReadOnlyDictionary<string, string>? metadata,
        BatchLineSender send)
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

        if (FindFile(inputFileId, clientId) is not { } file)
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
            var mine = batches.Values.Count(b => b.IsActive && b.ClientId == clientId);

            if (mine >= Options.MaxActivePerClient)
            {
                return (null, new BatchRefusal(429,
                    $"this client already has {mine} unfinished batches ({BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxActivePerClient)}); "
                    + "wait for one to finish or cancel one", Code: "batch_limit", RetryAfterSeconds: 30));
            }

            batch = new Batch(NewId("batch_"), clientId, endpoint, file.Id, metadata, now, now.AddSeconds(Options.WindowSeconds));
            batches[batch.Id] = batch;
        }

        var (lines, errors) = Parse(file.Bytes, endpoint, Options.MaxRequestsPerBatch);

        if (errors.Count > 0)
        {
            batch.Fail(errors, now);
            Ended(batch);
            info?.Invoke($"Batch {batch.Id} for client {clientId} failed validation with {errors.Count} error(s)");
            return (batch, null);
        }

        batch.Lines = lines;
        Save(batch);

        // Counts and names — never a line (rule 7).
        info?.Invoke($"Accepted batch {batch.Id}: {lines.Count} line(s) for {endpoint} from client {clientId}");

        // The batch outlives the request that created it, so it takes nothing of that request's flow with it (150's reason);
        // what a host's line needs of the caller it captured in send.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => RunAsync(batch, send));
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
        var cutoff = Now.AddSeconds(-Options.RetentionSeconds);

        foreach (var file in files.Values.Where(f => f.CreatedAt < cutoff))
        {
            DeleteFile(file);
        }

        foreach (var batch in batches.Values.Where(b => b.EndedAt is { } at && at < cutoff))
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
            archive.Expire(cutoff, cutoff.AddSeconds(-(Options.WindowSeconds + Options.LineDeadlineSeconds)));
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
        var cutoff = Now.AddSeconds(-Options.RetentionSeconds);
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
            info?.Invoke($"Restored {restored} ended batch(es) and ended {interrupted} the restart interrupted "
                + $"({BatchesOptions.SectionName}:{nameof(BatchesOptions.Persistence)}={Persistence})");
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

    public static (IReadOnlyList<BatchLine> Lines, IReadOnlyList<BatchValidationError> Errors) Parse(byte[] bytes, string endpoint, int maxRequests)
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

    private async Task RunAsync(Batch batch, BatchLineSender send)
    {
        var cancellation = batch.Cancellation;
        var window = batch.ExpiresAt - Now;
        cancellation.CancelAfter(window > TimeSpan.Zero ? window : TimeSpan.Zero);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, stopping.Token);
        var token = linked.Token;

        batch.Start(Now);
        Save(batch);

        try
        {
            using var gate = new SemaphoreSlim(Options.Parallel);
            var running = new List<Task>(batch.Lines.Count);

            foreach (var (index, line) in batch.Lines.Index())
            {
                try
                {
                    await gate.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                running.Add(RunOneAsync(line, index));
            }

            await Task.WhenAll(running);

            async Task RunOneAsync(BatchLine line, int index)
            {
                try
                {
                    await RunLineAsync(batch, line, index, send, token);
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            warn?.Invoke($"Batch {batch.Id} stopped on an error of the {host}'s own", ex);
        }

        if (stopping.IsCancellationRequested && batch.Lines.Any(l => l.Output is null))
        {
            // 162 D2: left as it is; the next start ends it hub_restarted with the answers it has.
            info?.Invoke($"Batch {batch.Id} left for the restart: {batch.CompletedCount} answered, {batch.FailedCount} failed, of {batch.Total}");
            return;
        }

        Finish(batch);
    }

    private async Task RunLineAsync(Batch batch, BatchLine line, int index, BatchLineSender send, CancellationToken token)
    {
        var requestId = NewId("req_");

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var answer = await send(batch.Endpoint, line.Body!, index, token);

                // 161 D2: the fleet (173 D2: or the node), or this client's own limits, saying "not now" — waited out until the window ends.
                if (answer.Status is 503 or 429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(answer.RetryAfterSeconds ?? 5, 1, 30)), clock, token);
                    continue;
                }

                if (answer.Status != 200 && stopping.IsCancellationRequested)
                {
                    return; // 162 D2: the host's own stop answered it, not the fleet — left for the resubmit.
                }

                Answer(batch, line, Output(line, requestId, answer.Status, answer.Body), answer.Status == 200);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Finish writes what the line is: cancelled or expired, never sent again.
        }
    }

    /// <summary>A line's answer. One that came back is kept by the archive as it arrives (162 D2), so a restart keeps it.</summary>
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
                    : ("batch_error", $"the {host} stopped this batch before this request ran");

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

        info?.Invoke($"Batch {batch.Id} {status} after {(Now - batch.CreatedAt).TotalSeconds:F1} s: "
            + $"{batch.CompletedCount} answered, {batch.FailedCount} failed, of {batch.Total}");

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
