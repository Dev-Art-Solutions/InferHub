using System.Text.Json;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;
using InferHub.Shared.Ollama;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

public sealed class EmbeddingDispatcher(
    IRouter router,
    IDispatcher dispatcher,
    IOptions<VectorStoreOptions> options,
    UsageMeter usage,
    IHttpContextAccessor httpContextAccessor,
    ILogger<EmbeddingDispatcher> logger,
    IRequestQueue? queue = null,
    PriorityGate? priority = null,
    Metrics? metrics = null,
    IOptions<InferHub.Shared.Ingestion.IngestionOptions>? ingestion = null,
    INodeRegistry? registry = null) : IEmbeddingDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<string> DispatchEmbedAsync(string rawJson, string? modelOverride, CancellationToken cancellationToken)
    {
        var model = ResolveModel(rawJson, modelOverride)
            ?? throw new InvalidOperationException("embed request is missing 'model'");

        var client = Caller();

        // Phase 174 D1: every embed the hub makes passes here — a vector upsert's text, an ingestion's chunks, the query of a
        // search or of a chat's retrieval — so the key's allowlist is asked here, once, for all of them. Outside it is the
        // exception of a model nobody holds, so each route answers with the bytes it gives for one (25 D4). The operator's
        // defaults answer every key (D2). The edge (167) has already admitted the routes that take embeds themselves.
        if (!ModelAllowlist.MayEmbed(client, model, options.Value, ingestion?.Value))
        {
            logger.LogInformation("Embed for model {Model} refused: outside the allowlist of client {ClientId}", model, client.Id);
            throw new NoEmbeddingNodeException(model);
        }

        // Phase 185 D2: retrieval and ingestion come here without the edge that resolves a name, and their default,
        // nomic-embed-text, is listed by every Ollama node as nomic-embed-text:latest. The node is sent the name it lists.
        if (registry is not null && ModelNames.AsListed(registry, model) is var listed && !string.Equals(listed, model, StringComparison.Ordinal))
        {
            model = listed;
            rawJson = ModelNameJson.Set(rawJson, listed);
        }

        var node = Route(model) ?? throw new NoEmbeddingNodeException(model);

        // Phase 167 D2: what a chat waits for, an embed waits for too — here, so retrieval's query, ingestion's batches
        // and a batch line get it without each asking. The class is the caller's (D4); work with no caller is normal.
        var priorityClass = EmbeddingAttribution.Priority ?? PriorityClasses.Normal;

        if (priority is { Enabled: true } gate
            && priorityClass == PriorityClasses.Background
            && await gate.HoldBackgroundAsync(model, CapabilityKinds.Embed, cancellationToken) is PriorityOutcome.TimedOut)
        {
            throw new EmbeddingUnavailableException(
                $"background work for '{model}' waited {gate.Options.BackgroundMaxWaitSeconds}s and every free place stayed within the "
                + $"{gate.Options.ReserveSlots} kept for essential and normal work (Priority:ReserveSlots)",
                Math.Max(1, Math.Min(gate.Options.BackgroundMaxWaitSeconds, 60)));
        }

        if (queue is not null && queue.IsSaturated(model))
        {
            var waited = await queue.WaitForCapacityAsync(model, priorityClass, cancellationToken);

            if (waited is not QueueOutcome.Admitted)
            {
                throw new EmbeddingUnavailableException(
                    waited == QueueOutcome.QueueFull
                        ? "the request queue is full"
                        : $"every node serving '{model}' stayed at capacity for {queue.MaxWaitSeconds}s",
                    Math.Max(1, queue.MaxWaitSeconds));
            }
        }

        // A place freed somewhere while this waited: send it to the node that has it.
        node = Route(model) ?? node;

        var job = new InferenceJob(Guid.NewGuid(), "embed", rawJson);
        logger.LogInformation("Dispatching embed job {JobId} for model {Model} to {NodeId}", job.JobId, model, node.NodeId);

        // Phase 78's signal, which an embed never gave: a model used only for embeddings looked idle to scale-in.
        metrics?.RecordModelServed(node.NodeId, model);

        InferenceResult result;

        try
        {
            result = await dispatcher.DispatchAsync(node, job, cancellationToken);
        }
        catch (NodeDisconnectedException ex)
        {
            // Phase 167 D3: an embed has no state on its node and sends nothing back before it ends, so it is sent again
            // whole — once, to a node that is not the one that left.
            metrics?.RecordFailoverAttempted();
            var other = Route(model, ex.ConnectionId);

            if (other is null)
            {
                logger.LogWarning("No other node can take embed job {JobId} for model {Model}", job.JobId, model);
                throw;
            }

            var again = job with { JobId = Guid.NewGuid() };
            logger.LogInformation(
                "Node {NodeId} left with embed job {JobId}; sending it again as {NewJobId} to {OtherNodeId}",
                node.NodeId,
                job.JobId,
                again.JobId,
                other.NodeId);
            metrics?.RecordModelServed(other.NodeId, model);
            result = await dispatcher.DispatchAsync(other, again, cancellationToken);
            metrics?.RecordFailoverSucceeded();
        }

        if (!result.Success)
        {
            throw new InvalidOperationException(result.Error ?? "embed job failed");
        }

        var responseJson = result.ResponseJson ?? "{}";

        // Every embed path funnels through here — the direct endpoints, retrieval's query
        // embedding, ingestion's chunk batches, the vector endpoints. Metering once at the
        // funnel is what makes "a client that ingests a 500-page manual has consumed the
        // fleet" true without threading a client id through four call chains. Attribution
        // comes from the request that triggered the work; fleet work with no request behind
        // it (none exists today) would meter as anonymous.
        usage.RecordEmbedResponse(client, model, responseJson);

        return responseJson;
    }

    /// <summary>Whose embed this is. Phase 161: a batch line has no request behind it; the batch says whose it is.</summary>
    private Auth.ResolvedClient Caller() =>
        EmbeddingAttribution.Client
            ?? (httpContextAccessor.HttpContext is { } httpContext
                ? Auth.BearerApiKeyMiddleware.ClientOf(httpContext)
                : Auth.ResolvedClient.Anonymous);

    public async Task<float[]> EmbedSingleAsync(string text, string? model, CancellationToken cancellationToken)
    {
        var resolved = !string.IsNullOrWhiteSpace(model) ? model! : options.Value.DefaultEmbeddingModel;
        var request = new EmbedRequest
        {
            Model = resolved,
            Input = JsonSerializer.SerializeToElement(text)
        };
        var rawJson = JsonSerializer.Serialize(request, JsonOptions);

        var responseJson = await DispatchEmbedAsync(rawJson, modelOverride: resolved, cancellationToken);

        var response = JsonSerializer.Deserialize<EmbedResponse>(responseJson, JsonOptions)
            ?? throw new InvalidOperationException("embed response could not be parsed");

        if (response.Embeddings.Count == 0)
        {
            throw new InvalidOperationException("embed response had no vectors");
        }

        return response.Embeddings[0].ToArray();
    }

    private RoutableNode? Route(string model, string? excludeConnectionId = null) =>
        router.Route(model, conversationKey: null, excludeConnectionId: excludeConnectionId, capability: CapabilityKinds.Embed);

    private static string? ResolveModel(string rawJson, string? modelOverride)
    {
        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            return modelOverride;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String)
            {
                return model.GetString();
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }
}

/// <summary>
/// Phase 167: the fleet holds the model and cannot take this embed now — every holder at its cap for the whole wait, or
/// background work kept out of the last places. A 503 with <c>Retry-After</c> at the edge; to the pipelines it is a
/// failure like any other, which ingestion already sends again.
/// </summary>
public sealed class EmbeddingUnavailableException(string message, int retryAfterSeconds) : InvalidOperationException(message)
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>
/// Phase 161: whose usage an embed is when no HTTP request is behind it — a batch line the hub sends on its submitter's
/// behalf. Rides the flow as <c>AuditScope</c> does (125 D2). Phase 167: the class it runs at rides with it.
/// </summary>
public static class EmbeddingAttribution
{
    private static readonly AsyncLocal<(Auth.ResolvedClient? Client, string? Priority)> current = new();

    public static Auth.ResolvedClient? Client => current.Value.Client;

    public static string? Priority => current.Value.Priority;

    public static IDisposable Enter(Auth.ResolvedClient client, string? priority = null)
    {
        var previous = current.Value;
        current.Value = (client, priority ?? previous.Priority);
        return new Restore(previous);
    }

    private sealed class Restore((Auth.ResolvedClient? Client, string? Priority) previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}
