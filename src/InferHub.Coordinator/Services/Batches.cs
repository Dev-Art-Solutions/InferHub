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
}

public sealed class BatchesOptionsValidator : IValidateOptions<BatchesOptions>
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
}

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

    public int Total => Lines.Count;

    public int CompletedCount => Volatile.Read(ref completed);

    public int FailedCount => Volatile.Read(ref failed);

    internal IReadOnlyList<BatchLine> Lines { get; set; } = [];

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
/// the route's own (161 D1). Everything here is in memory (rule 4) and bounded: a restart loses every file and batch.
/// </summary>
public sealed class BatchRegistry(
    IOptions<BatchesOptions> options,
    IRouter router,
    INodeRegistry nodes,
    IDispatcher dispatcher,
    IProviderDispatcher providers,
    IEmbeddingDispatcher embeddings,
    Metrics metrics,
    ILogger<BatchRegistry> logger,
    TimeProvider? time = null)
{
    private static readonly JsonSerializerOptions OpenAiJson = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, BatchFile> files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Batch> batches = new(StringComparer.Ordinal);
    private readonly object admit = new();
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private long storedBytes;

    public BatchesOptions Options => options.Value;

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

            files[file.Id] = file;
            Interlocked.Add(ref storedBytes, file.Bytes.Length);
        }

        return (file, null);
    }

    /// <summary>The caller's file. Another client's id is the 404 of one that never existed (25 D4).</summary>
    public BatchFile? FindFile(string id, string clientId) =>
        files.TryGetValue(id, out var file) && file.ClientId == clientId ? file : null;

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
    }

    public DateTimeOffset ExpiresAt(BatchFile file) => file.CreatedAt.AddSeconds(options.Value.RetentionSeconds);

    // ---- batches ----------------------------------------------------------------------------------------------------

    public Batch? Find(string id, string clientId) =>
        batches.TryGetValue(id, out var batch) && batch.ClientId == clientId ? batch : null;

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
            logger.LogInformation("Batch {BatchId} for client {ClientId} failed validation with {Errors} error(s)", batch.Id, context.Client.Id, errors.Count);
            return (batch, null);
        }

        batch.Lines = lines;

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

        try
        {
            batch.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return true;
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
            batches.TryRemove(batch.Id, out _);
        }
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
        var token = cancellation.Token;

        context = LineContext(context, settings);

        using var inOrganisation = OrganisationScope.Enter(organisation);
        using var attributed = EmbeddingAttribution.Enter(context.Client);
        batch.Start(Now);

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

                Answer(batch, line, Output(line, requestId, status, body), status == StatusCodes.Status200OK);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Finish writes what the line is: cancelled or expired, never sent again.
        }
    }

    private static void Answer(Batch batch, BatchLine line, string output, bool succeeded)
    {
        line.Output = output;
        line.Succeeded = succeeded;
        line.Body = null;
        batch.LineEnded(succeeded);
    }

    /// <summary>One line, sent: the status and the body an HTTP caller of that endpoint would have got.</summary>
    private async Task<(int Status, JsonNode? Body, int? RetryAfter)> DispatchLineAsync(
        string endpoint, string body, InferenceCore.ClientContext context, ProviderSteer steer, CancellationToken token)
    {
        try
        {
            if (endpoint == BatchVocabulary.Embeddings)
            {
                return await EmbedAsync(body, token);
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

    private async Task<(int Status, JsonNode? Body, int? RetryAfter)> EmbedAsync(string body, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<OpenAiEmbeddingsRequest>(body, OpenAiJson)!;
        var ollamaJson = RequestTranslator.ToOllamaEmbed(request);
        var base64 = string.Equals(request.EncodingFormat, "base64", StringComparison.OrdinalIgnoreCase);

        try
        {
            var responseJson = await embeddings.DispatchEmbedAsync(ollamaJson, request.Model, token);
            var ollama = JsonSerializer.Deserialize<EmbedResponse>(responseJson, OpenAiJson);

            return ollama is null || ollama.Embeddings.Count == 0
                ? (502, ErrorEnvelope(502, "embed response had no vectors"), null)
                : (200, JsonSerializer.SerializeToNode(ResponseTranslator.ToEmbeddings(ollama, request.Model!, base64), OpenAiJson), null);
        }
        catch (NoEmbeddingNodeException ex)
        {
            return (404, JsonSerializer.SerializeToNode(
                OpenAiErrorEnvelope.Create(ex.Message, OpenAiErrorTypes.NotFound, "model_not_found", "model"), OpenAiJson), null);
        }
        catch (InvalidOperationException ex)
        {
            return (502, ErrorEnvelope(502, ex.Message), null);
        }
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

    private static string Unanswered(BatchLine line, string code, string message) => new JsonObject
    {
        ["id"] = NewId("batch_req_"),
        ["custom_id"] = line.CustomId,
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

            Answer(batch, line, Unanswered(line, code, message), succeeded: false);
        }

        var output = Join(batch.Lines.Where(l => l.Succeeded));
        var errors = Join(batch.Lines.Where(l => !l.Succeeded));

        // The answers are kept whatever the storage cap says: they were paid for, and the cap refuses the next upload instead.
        var outputFile = output.Length > 0 ? Keep(new BatchFile(NewId("file-"), batch.ClientId, BatchVocabulary.PurposeOutput, $"{batch.Id}_output.jsonl", output, now), force: true).File : null;
        var errorFile = errors.Length > 0 ? Keep(new BatchFile(NewId("file-"), batch.ClientId, BatchVocabulary.PurposeOutput, $"{batch.Id}_error.jsonl", errors, now), force: true).File : null;

        foreach (var line in batch.Lines)
        {
            line.Output = null;
            line.Body = null;
        }

        var status = cancelled ? BatchVocabulary.Cancelled : expired ? BatchVocabulary.Expired : BatchVocabulary.Completed;
        batch.End(status, outputFile?.Id, errorFile?.Id, Now);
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

public sealed class BatchSweeper(BatchRegistry batches, ILogger<BatchSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
