using System.Runtime.CompilerServices;
using InferHub.Node.Backends;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 171 on a solo node: the hub's <c>Models:Aliases</c>, read by the same table, over the one backend this node has. It
/// sits at the local API's edge, so a job a hub sends this node is never renamed here.
/// </summary>
public sealed class LocalModelNames
{
    private readonly IInferenceBackend backend;
    private readonly ILogger<LocalModelNames> logger;
    private volatile ModelAliasTable table;

    public LocalModelNames(IOptionsMonitor<ModelAliasOptions> options, IInferenceBackend backend, ILogger<LocalModelNames> logger)
    {
        this.backend = backend;
        this.logger = logger;
        table = ModelAliasTable.From(options.CurrentValue);

        options.OnChange(changed =>
        {
            if (changed.Problems().Count == 0)
            {
                table = ModelAliasTable.From(changed);
            }
        });
    }

    /// <summary>The model to run <paramref name="asked"/> on — itself, unless it is an alias.</summary>
    public async Task<string> ResolveAsync(string asked, string kind, CancellationToken cancellationToken)
    {
        if (table.Match(asked) is not { } targets)
        {
            return asked;
        }

        var held = await backend.ListModelsAsync(cancellationToken);

        if (held is not null && Holds(held, asked))
        {
            return asked;
        }

        // 171 D4: an embedding has one model; vectors from a second choice cannot be compared with the first's.
        var model = kind == "embed" || held is null
            ? targets[0]
            : targets.FirstOrDefault(target => Holds(held, target)) ?? targets[0];

        logger.LogInformation("Model name '{Asked}' is answered by '{Model}'", asked, model);
        return model;
    }

    /// <summary>The job for a local request, on the model that answers the name it asked for; the header says which, when they differ.</summary>
    internal static async Task<LocalJob> JobAsync(HttpContext httpContext, string kind, string rawJson, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();

        if (httpContext.RequestServices.GetService<LocalModelNames>() is not { table.IsEmpty: false } names
            || Control.NodeActivity.ModelOf(rawJson) is not { Length: > 0 } asked)
        {
            return new LocalJob(new InferenceJob(id, kind, rawJson), null);
        }

        var model = await names.ResolveAsync(asked, kind, cancellationToken);

        if (string.Equals(model, asked, StringComparison.Ordinal))
        {
            return new LocalJob(new InferenceJob(id, kind, rawJson), null);
        }

        httpContext.Response.Headers[ModelNameJson.Header] = Uri.EscapeDataString(model).Replace("%3A", ":").Replace("%2F", "/");
        return new LocalJob(new InferenceJob(id, kind, ModelNameJson.Set(rawJson, model)), asked);
    }

    /// <summary>The list a client sees, with the exact aliases a held model answers now.</summary>
    internal IReadOnlyList<ModelInfo> WithAliases(IReadOnlyList<ModelInfo> models) =>
        table.IsEmpty
            ? models
            : models
                .Concat(table.Names
                    .Where(name => !Holds(models, name) && table.Match(name)!.Any(target => Holds(models, target)))
                    .Select(name => new ModelInfo(name, Digest: null, SizeBytes: null)))
                .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

    internal static async IAsyncEnumerable<InferenceChunk> Renamed(
        IAsyncEnumerable<InferenceChunk> chunks,
        string asked,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in chunks.WithCancellation(cancellationToken))
        {
            yield return chunk with { ResponseJson = ModelNameJson.SetIfPresent(chunk.ResponseJson, asked) };
        }
    }

    /// <summary>
    /// Phase 185: the name a model answers a lookup under — as listed, or as asked when it is listed as its <c>:latest</c> (an
    /// alias is not a model and has none). Null when it is not here.
    /// </summary>
    internal static string? Find(IReadOnlyList<ModelInfo> listed, string asked) =>
        listed.FirstOrDefault(model => string.Equals(model.Name, asked, StringComparison.OrdinalIgnoreCase))?.Name
        ?? (Holds(listed, asked) ? asked : null);

    /// <summary>Ollama lists <c>name:latest</c> and answers to <c>name</c>.</summary>
    internal static bool Holds(IReadOnlyList<ModelInfo> held, string model) =>
        held.Any(candidate => string.Equals(candidate.Name, model, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.Name, model + ":latest", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A local request's job. Run through here, its answer carries the name the caller used, whatever model gave it.</summary>
internal sealed record LocalJob(InferenceJob Job, string? Asked)
{
    public IAsyncEnumerable<InferenceChunk> StreamAsync(InferenceExecutor executor, CancellationToken cancellationToken)
    {
        var chunks = executor.StreamAsync(Job, cancellationToken);
        return Asked is null ? chunks : LocalModelNames.Renamed(chunks, Asked, cancellationToken);
    }

    public async Task<InferenceResult> RunAsync(InferenceExecutor executor, CancellationToken cancellationToken)
    {
        var result = await executor.RunAsync(Job, cancellationToken);

        return Asked is null || result.ResponseJson is null
            ? result
            : result with { ResponseJson = ModelNameJson.SetIfPresent(result.ResponseJson, Asked) };
    }
}

public sealed class LocalModelAliasOptionsValidator : IValidateOptions<ModelAliasOptions>
{
    public ValidateOptionsResult Validate(string? name, ModelAliasOptions options) =>
        options.Problems() is { Count: > 0 } failures ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
}
