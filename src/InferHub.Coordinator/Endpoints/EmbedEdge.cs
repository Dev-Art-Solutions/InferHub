using System.Text.Json;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;
using InferHub.Shared.Vector;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Phase 167. The door an embedding somebody asked for comes in by: the admission a chat takes (25 D4), the trail
/// (125), the class (126) — then the dispatcher, and one answer for every way it can end. Each surface that takes an
/// embed request — <c>/api/embed</c>, <c>/api/embeddings</c>, <c>/v1/embeddings</c>, a batch line, the MCP tool — calls
/// this and words the outcome in its own dialect. An embed the hub makes for itself inside another request (retrieval's
/// query, ingestion's chunks) does not come through here: that request was admitted once already (D1).
/// </summary>
internal static class EmbedEdge
{
    internal enum Ending
    {
        Answered,

        /// <summary>The client's own limits: 429, 402.</summary>
        Refused,

        /// <summary>Nobody holds the model for embedding, or it is outside the client's allowlist: one 404.</summary>
        NoModel,

        /// <summary>The fleet holds it and cannot take it now: 503 with Retry-After.</summary>
        Unavailable,

        /// <summary>504.</summary>
        TimedOut,

        /// <summary>The node left and no other could take it: 502.</summary>
        NodeLost,

        /// <summary>The request or the node's answer to it: each surface keeps the status it always gave.</summary>
        Failed
    }

    internal readonly record struct Outcome(Ending Ending, string? ResponseJson, int Status, string? Message, int? RetryAfterSeconds = null, string? Model = null)
    {
        public bool Answered => Ending == Ending.Answered;
    }

    public static async Task<Outcome> RunAsync(
        HttpContext httpContext,
        string rawJson,
        string? model,
        IEmbeddingDispatcher embeddings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var outcome = await RunAsync(
            InferenceCore.ClientContext.From(httpContext),
            httpContext.RequestServices.GetService<INodeRegistry>(),
            rawJson,
            model,
            embeddings,
            logger,
            cancellationToken);

        if (outcome.Answered)
        {
            InferenceCore.AnnounceModel(httpContext, outcome.Model);
        }

        return outcome;
    }

    /// <summary>Phase 171 D2, the embed half: an alias becomes its model here, and the answer carries the name that was asked.</summary>
    public static async Task<Outcome> RunAsync(
        InferenceCore.ClientContext context,
        INodeRegistry? registry,
        string rawJson,
        string? model,
        IEmbeddingDispatcher embeddings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        model = string.IsNullOrWhiteSpace(model) ? ModelOf(rawJson) : model;

        var served = string.IsNullOrWhiteSpace(model) || context.Names is null
            ? model
            : context.Names.Resolve(model, CapabilityKinds.Embed, context.Client);

        if (string.Equals(served, model, StringComparison.Ordinal))
        {
            return await RunModelAsync(context, registry, rawJson, model, embeddings, logger, cancellationToken);
        }

        var outcome = await RunModelAsync(context, registry, ModelNameJson.Set(rawJson, served!), served, embeddings, logger, cancellationToken);

        return outcome with
        {
            Model = served,
            ResponseJson = outcome.ResponseJson is { } json ? ModelNameJson.SetIfPresent(json, model!) : null
        };
    }

    private static async Task<Outcome> RunModelAsync(
        InferenceCore.ClientContext context,
        INodeRegistry? registry,
        string rawJson,
        string? model,
        IEmbeddingDispatcher embeddings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        IDisposable? lease = null;

        if (!string.IsNullOrWhiteSpace(model))
        {
            AuditScope.Asked(model, CapabilityKinds.Embed);

            if (context.Priority is { } gate)
            {
                AuditScope.Prioritised(context.PriorityClass);
                gate.Counted(context.PriorityClass);
            }

            var admission = context.Admission.TryAdmit(context.Client, model);

            if (!admission.Allowed)
            {
                logger.LogInformation(
                    "Rejected embed for client {ClientId}: {Status} {Message}",
                    context.Client.Id,
                    admission.Status,
                    admission.Message);

                // 25 D4: outside the allowlist is the 404 of a model nobody holds, to the letter — and on these routes
                // that 404 has its own sentence.
                return admission.Status == StatusCodes.Status404NotFound
                    ? new Outcome(Ending.NoModel, null, admission.Status, new NoEmbeddingNodeException(model).Message)
                    : new Outcome(Ending.Refused, null, admission.Status, admission.Message, admission.RetryAfterSeconds);
            }

            lease = admission.Lease;
        }

        try
        {
            using var attributed = EmbeddingAttribution.Enter(context.Client, context.Priority is null ? null : context.PriorityClass);
            var responseJson = await embeddings.DispatchEmbedAsync(rawJson, model, cancellationToken);
            return new Outcome(Ending.Answered, responseJson, StatusCodes.Status200OK, null);
        }
        catch (NoEmbeddingNodeException ex)
        {
            // 69 D3, which the embed routes never got: holders that cannot answer now are a 503 naming why, not the 404
            // that sends somebody to pull a model already on the box.
            if (registry is not null
                && registry.FindNodesWithModel(ex.Model, includeUnserviceable: true) is { Count: > 0 } holders
                && registry.FindNodesWithModel(ex.Model).Count == 0)
            {
                // Phase 175 D1, found on a live hub: this door answered 503 for a model whose holders are all up and waiting for a yes.
                if (!context.CommunityAccepted && (registry as NodeRegistry)?.HeldOnlyByCommunity(ex.Model) == true)
                {
                    return new Outcome(Ending.Refused, null, Community.CommunityConsent.RefusalStatus, Community.CommunityConsent.Refusal(ex.Model));
                }

                var (message, retryAfter) = InferenceCore.WhyNoHolderServes(ex.Model, holders, registry);
                logger.LogWarning("Embedding model {Model} is held only by nodes that cannot take it now: {Why}", ex.Model, message);
                return new Outcome(Ending.Unavailable, null, StatusCodes.Status503ServiceUnavailable, message, retryAfter);
            }

            logger.LogWarning("No embedding node available for model {Model}", ex.Model);
            return new Outcome(Ending.NoModel, null, StatusCodes.Status404NotFound, ex.Message);
        }
        catch (Community.PointsShortException ex)
        {
            // Phase 177 D2: the account cannot hold what this embedding would cost on a community node; nothing ran.
            return new Outcome(Ending.Refused, null, StatusCodes.Status402PaymentRequired, ex.Message);
        }
        catch (Community.ScatterFullException ex)
        {
            return new Outcome(Ending.Unavailable, null, StatusCodes.Status503ServiceUnavailable, ex.Message, 1);
        }
        catch (EmbeddingUnavailableException ex)
        {
            logger.LogInformation("Embed for model {Model} was not sent: {Why}", model, ex.Message);
            return new Outcome(Ending.Unavailable, null, StatusCodes.Status503ServiceUnavailable, ex.Message, ex.RetryAfterSeconds);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Embed request failed: {Why}", ex.Message);
            return new Outcome(Ending.Failed, null, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Embed for model {Model} timed out", model);
            return new Outcome(Ending.TimedOut, null, StatusCodes.Status504GatewayTimeout, "embedding request timed out");
        }
        catch (NodeDisconnectedException ex)
        {
            logger.LogWarning("Embedding node disconnected mid-flight: {Why}", ex.Message);
            return new Outcome(Ending.NodeLost, null, StatusCodes.Status502BadGateway, ex.Message);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    /// <summary>The body's top-level <c>model</c>, or null — a body that is not JSON is the dispatcher's to refuse.</summary>
    internal static string? ModelOf(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("model", out var model)
                && model.ValueKind == JsonValueKind.String
                    ? model.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
