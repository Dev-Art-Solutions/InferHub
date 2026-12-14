using InferHub.Coordinator.Auth;
using InferHub.Shared.Ingestion;
using InferHub.Shared.Vector;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 174: the one reading of a key's <c>AllowedModels</c> for a model the hub runs <em>beside</em> a request rather than
/// for it — the embedding model of a vector upsert, an ingestion or a retrieval, and the model a search reranks with. The
/// rule is 25 D4's (trimmed, case ignored, an empty list allows everything); what is new is where it is asked.
/// </summary>
public static class ModelAllowlist
{
    /// <summary>Whether the key may make the fleet run <paramref name="model"/>. A name nobody gave is allowed: it is not a choice.</summary>
    public static bool Allows(ResolvedClient client, string? model) =>
        string.IsNullOrWhiteSpace(model)
        || client.Limits?.AllowedModels is not { Count: > 0 } list
        || list.Any(allowed => string.Equals(allowed?.Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 174 D2: an embedding model the operator chose for everyone — <c>VectorStore:DefaultEmbeddingModel</c> and
    /// <c>Ingestion:EmbeddingModel</c> — answers every key, named or not. A collection's vectors come from it whoever asked,
    /// and a key limited to its chat models must still be able to search the collections it was given (31).
    /// </summary>
    public static bool MayEmbed(ResolvedClient client, string? model, VectorStoreOptions vector, IngestionOptions? ingestion) =>
        Allows(client, model)
        || string.Equals(model!.Trim(), vector.DefaultEmbeddingModel, StringComparison.OrdinalIgnoreCase)
        || (ingestion is { EmbeddingModel: { Length: > 0 } chosen }
            && string.Equals(model.Trim(), chosen, StringComparison.OrdinalIgnoreCase));
}
