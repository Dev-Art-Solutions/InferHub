using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

// Phase 173 D1: the options, the vocabulary, Batch, the archive and the book itself live in InferHub.Shared/Batches, so a
// solo node runs the same book. What stays here is what only the hub has: the fleet a line is sent to, priority classes,
// organisations, providers, the cluster's liveness and the hub's metrics.

public sealed class BatchesOptionsValidator(IOptions<Cluster.ClusterOptions>? cluster = null) : IValidateOptions<BatchesOptions>
{
    public ValidateOptionsResult Validate(string? name, BatchesOptions options)
    {
        var failures = options.Problems(postgresAllowed: cluster?.Value.Enabled == true).ToList();

        // A batch only lowers a class (126 D2), so essential is not a value it may name.
        if (PriorityClasses.Normalize(options.Priority) is var priority
            && (!PriorityClasses.IsKnown(options.Priority) || priority == PriorityClasses.Essential))
        {
            failures.Add($"{BatchesOptions.SectionName}:{nameof(options.Priority)} must be 'background' or 'normal' (got '{options.Priority}').");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Phase 161: the hub's batches. A line is the blocking request <see cref="InferenceCore"/> already runs (chat, completions) or
/// the embed <see cref="IEmbeddingDispatcher"/> runs, sent by the hub on its submitter's behalf, so admission, limits, routing,
/// the queues, organisations, providers and metering are the route's own (161 D1). The book — files, batches, the window, the
/// output and error files, 162's archive — is <see cref="BatchBook"/>, shared with a solo node since 173.
/// </summary>
public sealed class BatchRegistry
{
    private static readonly JsonSerializerOptions OpenAiJson = BatchBook.OpenAiJson;

    private readonly BatchBook book;
    private readonly IRouter router;
    private readonly INodeRegistry nodes;
    private readonly IDispatcher dispatcher;
    private readonly IProviderDispatcher providers;
    private readonly IEmbeddingDispatcher embeddings;
    private readonly Metrics metrics;
    private readonly ILogger<BatchRegistry> logger;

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
        this.router = router;
        this.nodes = nodes;
        this.dispatcher = dispatcher;
        this.providers = providers;
        this.embeddings = embeddings;
        this.metrics = metrics;
        this.logger = logger;

        book = new BatchBook(options.Value, archive, time, "hub",
            message => logger.LogInformation("{Message}", message),
            (message, ex) => logger.LogWarning(ex, "{Message}", message));

        // 160 D3's liveness: a member of an active-active cluster is alive while it heartbeats.
        if (peers is not null)
        {
            book.OwnerAlive = owner => peers.Live.Any(peer => string.Equals(peer.Instance, owner, StringComparison.Ordinal));
        }
    }

    /// <summary>160 D3: whether a cluster member is alive — set from the peers; a test sets it.</summary>
    internal Func<string, bool>? OwnerAlive
    {
        get => book.OwnerAlive;
        set => book.OwnerAlive = value;
    }

    public BatchBook Book => book;

    public BatchesOptions Options => book.Options;

    /// <summary>162 D2: the hub is stopping — see <see cref="BatchBook.Stopping"/>.</summary>
    public void HubStopping() => book.Stopping();

    public string Persistence => book.Persistence;

    public BatchSnapshot Snapshot() => book.Snapshot();

    public bool Enabled => book.Enabled;

    public long StoredBytes => book.StoredBytes;

    public DateTimeOffset Now => book.Now;

    public (BatchFile? File, BatchRefusal? Refusal) Upload(string clientId, string purpose, string filename, byte[] bytes) =>
        book.Upload(clientId, purpose, filename, bytes);

    public BatchFile? FindFile(string id, string clientId) => book.FindFile(id, clientId);

    public bool HoldsFile(string id) => book.HoldsFile(id);

    public IReadOnlyList<BatchFile> FilesOf(string clientId, string? purpose = null) => book.FilesOf(clientId, purpose);

    public void DeleteFile(BatchFile file) => book.DeleteFile(file);

    public DateTimeOffset ExpiresAt(BatchFile file) => book.ExpiresAt(file);

    public Batch? Find(string id, string clientId) => book.Find(id, clientId);

    public (Batch? Batch, string? RunningOn) Lookup(string id, string clientId) => book.Lookup(id, clientId);

    internal (ArchivedBatch Record, IReadOnlyList<BatchFile> Files) Interrupted(ArchivedBatch record, IReadOnlyList<ArchivedBatchAnswer> answers, string? member) =>
        book.Interrupted(record, answers, member);

    internal static string OutputFileId(string batchId, string which) => BatchBook.OutputFileId(batchId, which);

    public bool HoldsBatch(string id) => book.HoldsBatch(id);

    public IReadOnlyList<Batch> BatchesOf(string clientId) => book.BatchesOf(clientId);

    public IReadOnlyList<Batch> All() => book.All();

    public bool Cancel(Batch batch) => book.Cancel(batch);

    public void Sweep() => book.Sweep();

    internal static (IReadOnlyList<BatchLine> Lines, IReadOnlyList<BatchValidationError> Errors) Parse(byte[] bytes, string endpoint, int maxRequests) =>
        BatchBook.Parse(bytes, endpoint, maxRequests);

    /// <summary>
    /// 161 D4 (the book's): a well-formed file starts at once. Each line is sent as its submitter, at the batch's class, in the
    /// organisation the create was routed in (130) — captured here because the batch outlives the request (150's reason).
    /// </summary>
    internal (Batch? Batch, BatchRefusal? Refusal) Create(
        InferenceCore.ClientContext context,
        string? inputFileId,
        string? endpoint,
        string? completionWindow,
        IReadOnlyDictionary<string, string>? metadata,
        ProviderSteer steer)
    {
        var line = LineContext(context, book.Options);
        var organisation = OrganisationScope.Current;

        return book.Create(context.Client.Id, inputFileId, endpoint, completionWindow, metadata,
            (lineEndpoint, body, token) => DispatchLineAsync(lineEndpoint, body, line, steer, organisation, token));
    }

    /// <summary>161 D2: a line runs at the batch's class, or the client's if that is lower — a batch only lowers (126 D2). With priority off, as asked.</summary>
    internal static InferenceCore.ClientContext LineContext(InferenceCore.ClientContext context, BatchesOptions settings) =>
        context.Priority is not null && PriorityClasses.Rank(settings.Priority) < PriorityClasses.Rank(context.PriorityClass)
            ? context with { PriorityClass = PriorityClasses.Normalize(settings.Priority) }
            : context;

    /// <summary>One line, sent: the status and the body an HTTP caller of that endpoint would have got.</summary>
    private async Task<BatchLineAnswer> DispatchLineAsync(
        string endpoint, string body, InferenceCore.ClientContext context, ProviderSteer steer, OrganisationScope? organisation, CancellationToken token)
    {
        // The batch's organisation (130) and its submitter's attribution, entered for this line's own flow.
        using var inOrganisation = OrganisationScope.Enter(organisation);
        // Phase 175 D1: what the batch's submitter accepted.
        using var consent = Community.CommunityConsent.Enter(context.CommunityAccepted, context.CommunityWord?.Payer, context.CommunityWord?.Unpaid == true);
        using var attributed = EmbeddingAttribution.Enter(context.Client, context.Priority is null ? null : context.PriorityClass);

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
                TimeSpan.FromSeconds(book.Options.LineDeadlineSeconds),
                $"{BatchesOptions.SectionName}:{nameof(BatchesOptions.LineDeadlineSeconds)}"));

            var outcome = await InferenceCore.DispatchAsync(
                chat ? "chat" : "generate", ollamaJson, model, stream: false, conversationKey: null, context,
                router, nodes, dispatcher, providers, metrics, logger, token, steer);

            if (outcome.IsError)
            {
                return new BatchLineAnswer(outcome.ErrorStatus!.Value, BatchWire.LineError(outcome.ErrorStatus.Value, outcome.ErrorMessage!), outcome.RetryAfterSeconds);
            }

            var created = book.Now.ToUnixTimeSeconds();
            var json = outcome.ResponseJson ?? "{}";

            object? answer = chat
                ? ResponseTranslator.ParseChat(json) is { } c ? ResponseTranslator.ToChatCompletion(c, ResponseTranslator.NewCompletionId(), created, model) : null
                : ResponseTranslator.ParseGenerate(json) is { } g ? ResponseTranslator.ToCompletion(g, ResponseTranslator.NewLegacyCompletionId(), created, model) : null;

            return answer is null
                ? new BatchLineAnswer(502, BatchWire.LineError(502, "node returned an unreadable response"))
                : new BatchLineAnswer(200, JsonSerializer.SerializeToNode(answer, OpenAiJson));
        }
        catch (OpenAiRequestException ex)
        {
            return new BatchLineAnswer(ex.StatusCode, BatchWire.LineError(ex), null);
        }
        catch (JsonException ex)
        {
            return new BatchLineAnswer(400, BatchWire.LineError(400, $"the line's body is not a request for {endpoint}: {ex.Message}"), null);
        }
        catch (TimeoutException ex)
        {
            return new BatchLineAnswer(504, BatchWire.LineError(504, ex.Message), null);
        }
        catch (NodeDisconnectedException ex)
        {
            return new BatchLineAnswer(502, BatchWire.LineError(502, ex.Message), null);
        }
    }

    private async Task<BatchLineAnswer> EmbedAsync(string body, InferenceCore.ClientContext context, CancellationToken token)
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
                EmbedEdge.Ending.NoModel => new BatchLineAnswer(404, JsonSerializer.SerializeToNode(
                    OpenAiErrorEnvelope.Create(outcome.Message!, OpenAiErrorTypes.NotFound, "model_not_found", "model"), OpenAiJson), null),
                EmbedEdge.Ending.Failed => new BatchLineAnswer(502, BatchWire.LineError(502, outcome.Message!), null),
                _ => new BatchLineAnswer(outcome.Status, BatchWire.LineError(outcome.Status, outcome.Message!), outcome.RetryAfterSeconds)
            };
        }

        var ollama = JsonSerializer.Deserialize<EmbedResponse>(outcome.ResponseJson!, OpenAiJson);

        return ollama is null || ollama.Embeddings.Count == 0
            ? new BatchLineAnswer(502, BatchWire.LineError(502, "embed response had no vectors"))
            : new BatchLineAnswer(200, JsonSerializer.SerializeToNode(ResponseTranslator.ToEmbeddings(ollama, request.Model!, base64), OpenAiJson));
    }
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
