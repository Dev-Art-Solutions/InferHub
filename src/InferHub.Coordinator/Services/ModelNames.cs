using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Cluster;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 171: which model answers a name a client asked for. A name the fleet or a provider really has is that model, always;
/// otherwise the operator's <c>Models:Aliases</c> may name models to answer it, and the first one that can serve now is taken.
/// </summary>
/// <remarks>
/// It decides a name and nothing else: admission, the allowlist, routing, the provider's policy and metering all run on the
/// name it returns (171 D2). Read through <see cref="IOptionsMonitor{T}"/>, so an edited <c>appsettings.json</c> takes effect
/// without a restart; an edit that does not validate keeps the last table that did, and says so.
/// </remarks>
public sealed class ModelNames
{
    private readonly INodeRegistry registry;
    private readonly IProviderRegistry? providers;
    private readonly ILogger<ModelNames> logger;
    private volatile ModelAliasTable table;

    public ModelNames(
        IOptionsMonitor<ModelAliasOptions> options,
        INodeRegistry registry,
        ILogger<ModelNames> logger,
        IProviderRegistry? providers = null)
    {
        this.registry = registry;
        this.providers = providers;
        this.logger = logger;
        table = ModelAliasTable.From(options.CurrentValue);

        options.OnChange(changed =>
        {
            // With the validator registered the monitor throws before this on a bad edit; a host without it gets the same end.
            if (changed.Problems() is { Count: > 0 } problems)
            {
                logger.LogWarning("The edited model aliases were not taken: {Problems}", string.Join(" ", problems));
                return;
            }

            table = ModelAliasTable.From(changed);
            logger.LogInformation("Model aliases reloaded: {Count}", table.All.Count);
        });
    }

    public ModelAliasTable Table => table;

    /// <summary>The model to serve <paramref name="asked"/> with — itself, unless it is an alias.</summary>
    public string Resolve(string asked, string? capability, ResolvedClient client, bool nodeOnly = false, ClusterPeers? peers = null)
    {
        var model = Pick(asked, capability, client, nodeOnly, peers);

        if (!string.Equals(model, asked, StringComparison.Ordinal))
        {
            logger.LogInformation("Model name '{Asked}' is answered by '{Model}'", asked, model);
        }

        return model;
    }

    /// <summary>The model an alias stands for now, for a list; any other name is itself.</summary>
    public string StandsFor(string name) => Pick(name, null, ResolvedClient.Anonymous);

    /// <summary><see cref="Resolve"/> without the log line, for asking rather than serving.</summary>
    internal string Pick(string asked, string? capability, ResolvedClient client, bool nodeOnly = false, ClusterPeers? peers = null)
    {
        if (table.Match(asked) is not { } targets || IsReal(asked, peers))
        {
            return asked;
        }

        // D4: vectors from two embedding models cannot be compared, so a second choice would put numbers that mean nothing
        // into somebody's index, silently. An embedding has one model, or it fails.
        if (string.Equals(capability, CapabilityKinds.Embed, StringComparison.OrdinalIgnoreCase))
        {
            targets = [targets[0]];
        }

        // D3: the key's allowlist is about models, not about the names for them. A target outside it is passed over; with none
        // inside, the name is not an alias for this caller, and it gets the 404 of a name nobody has.
        var allowed = targets.Where(target => Allows(client, target)).ToArray();

        if (allowed.Length == 0)
        {
            return asked;
        }

        return allowed.FirstOrDefault(target => CanServe(target, capability, nodeOnly, peers))
            // Nobody can now: the one that is on the fleet gives the true reason (a 503), and none on it the first one's 404.
            ?? allowed.FirstOrDefault(Holds)
            ?? allowed[0];
    }

    /// <summary>The exact alias names a list of models should show, with the model each stands for now; a name that is really a model is not one.</summary>
    public IReadOnlyList<(string Name, string Model)> Listed(ClusterPeers? peers = null) =>
        table.IsEmpty
            ? []
            : table.Names
                .Where(name => !IsReal(name, peers))
                .Select(name => (Name: name, Model: table.Match(name)!.FirstOrDefault(target => CanServe(target, null, false, peers))))
                .Where(entry => entry.Model is not null)
                .Select(entry => (entry.Name, entry.Model!))
                .ToArray();

    /// <summary>For the console: what each alias is now.</summary>
    public IReadOnlyList<AliasState> States(ClusterPeers? peers = null) =>
        table.All
            .Select(alias =>
            {
                var models = alias.Models.Select(model => new TargetState(model, SourceOf(model, peers))).ToArray();
                var shadowed = !alias.Name.EndsWith('*') && IsReal(alias.Name, peers);
                return new AliasState(alias.Name, models, shadowed ? null : models.FirstOrDefault(m => m.Source is not (null or "unavailable"))?.Model, shadowed);
            })
            .ToArray();

    public sealed record TargetState(string Model, string? Source);

    public sealed record AliasState(string Name, IReadOnlyList<TargetState> Models, string? AnsweredBy, bool IsAModel);

    /// <summary>"node", "provider:id", "cluster", "unavailable" (held by a node that cannot take it now) — or null: nobody has it.</summary>
    private string? SourceOf(string model, ClusterPeers? peers) =>
        registry.FindNodesWithModel(model).Count > 0 ? "node"
        : providers?.Resolve(model) is { } route ? $"provider:{route.Id}"
        : peers?.FindFor(model) is not null ? "cluster"
        : Holds(model) ? "unavailable"
        : null;

    /// <summary>D1: a real model is never redirected, not even while its node cannot take it.</summary>
    private bool IsReal(string name, ClusterPeers? peers) =>
        Holds(name) || providers?.Resolve(name) is not null || peers?.FindFor(name) is not null;

    private bool Holds(string name) =>
        registry.FindNodesWithModel(name, includeUnserviceable: true).Count > 0
        || (registry as NodeRegistry)?.WhyGroupIsNotServing?.Invoke(name) is not null;

    private bool CanServe(string model, string? capability, bool nodeOnly, ClusterPeers? peers) =>
        registry.FindNodesWithModel(model, capability).Count > 0
        // EmbeddingDispatcher has no provider arm (65 D5), so a provider is no answer to an embed.
        || (!nodeOnly
            && !string.Equals(capability, CapabilityKinds.Embed, StringComparison.OrdinalIgnoreCase)
            && providers?.Resolve(model) is not null)
        || peers?.FindFor(model) is not null;

    private static bool Allows(ResolvedClient client, string model) =>
        client.Limits?.AllowedModels is not { Count: > 0 } list
        || list.Any(allowed => string.Equals(allowed?.Trim(), model, StringComparison.OrdinalIgnoreCase));
}

public sealed class ModelAliasOptionsValidator : IValidateOptions<ModelAliasOptions>
{
    public ValidateOptionsResult Validate(string? name, ModelAliasOptions options) =>
        options.Problems() is { Count: > 0 } failures ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
}

/// <summary>A stream whose chunks name the model the caller asked for.</summary>
internal sealed class RenamedReader(ChannelReader<InferenceChunk> inner, string asked) : ChannelReader<InferenceChunk>
{
    public override Task Completion => inner.Completion;

    public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out InferenceChunk item)
    {
        if (!inner.TryRead(out var chunk))
        {
            item = null;
            return false;
        }

        item = chunk with { ResponseJson = ModelNameJson.SetIfPresent(chunk.ResponseJson, asked) };
        return true;
    }

    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);
}
