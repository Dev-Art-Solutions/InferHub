using System.Collections.Concurrent;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using InferHub.Shared.Fit;

namespace InferHub.Coordinator.Services;

/// <summary>
/// Phase 172: <c>AutoScaling:Replicate</c>. When every node holding a model is busy, the auto-scaler puts the model's weights
/// on one more node — by asking that node the question its owner's app asks (120's install), so the owner's terms decide —
/// and, with <c>RemoveIdleCopies</c>, deletes a copy it placed itself once nobody uses it. Off unless configured.
/// </summary>
/// <remarks>
/// Decisions 172 D1–D7 in <c>src/InferHub.Coordinator/Services/CLAUDE.md</c>. What it placed is kept in memory only: a
/// restart turns every copy it made into an ordinary one, which it then never deletes (D6).
/// </remarks>
public sealed class ModelReplicator
{
    public const string Actor = "auto-scaler";

    private const int MaxDecisions = 50;
    private const int MaxNodesAskedPerModel = 3;

    private readonly INodeRegistry registry;
    private readonly Metrics metrics;
    private readonly ModelCommandCoordinator commands;
    private readonly NodeManagementControl control;
    private readonly IAuditLog audit;
    private readonly IConfiguration configuration;
    private readonly ILogger<ModelReplicator> logger;

    private readonly ConcurrentDictionary<Guid, Pull> pulls = new();
    private readonly ConcurrentDictionary<(string NodeId, string Model), Copy> copies = new(PairComparer.Instance);
    private readonly ConcurrentDictionary<(string NodeId, string Model), DateTimeOffset> cooldowns = new(PairComparer.Instance);
    private readonly ConcurrentDictionary<string, long> lastSaturated = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Decision> decisions = new();
    private readonly object decisionsLock = new();

    public ModelReplicator(
        INodeRegistry registry,
        Metrics metrics,
        ModelCommandCoordinator commands,
        NodeManagementControl control,
        IAuditLog audit,
        IConfiguration configuration,
        ILogger<ModelReplicator> logger)
    {
        this.registry = registry;
        this.metrics = metrics;
        this.commands = commands;
        this.control = control;
        this.audit = audit;
        this.configuration = configuration;
        this.logger = logger;
        commands.ProgressReceived += OnProgress;
    }

    /// <summary>A pull this scaler started and has not heard the end of.</summary>
    public sealed record Pull(Guid CommandId, string NodeId, string Model, string? Engine, DateTimeOffset StartedUtc);

    /// <summary>A copy this scaler placed (D6): only these are ever deleted by it.</summary>
    public sealed record Copy(string NodeId, string Model, string? Engine, DateTimeOffset PlacedUtc);

    /// <summary>One thing the scaler did or declined to do, and why — what <c>GET /api/admin/autoscaling</c> lists.</summary>
    public sealed record Decision(DateTimeOffset AtUtc, string Model, string? NodeId, string Action, string Why);

    /// <summary><c>AutoScaling:Replicate</c>, read on every tick so an edit applies without a restart.</summary>
    public sealed record ReplicateOptions(
        bool Enabled,
        IReadOnlyList<string> Models,
        int MaxReplicas,
        int MaxConcurrentPulls,
        string Engine,
        bool RemoveIdleCopies,
        TimeSpan PullTimeout)
    {
        public static ReplicateOptions Read(IConfiguration configuration)
        {
            var section = configuration.GetSection("AutoScaling:Replicate");
            var models = section.GetSection("Models").Get<string[]>() ?? [];

            return new ReplicateOptions(
                section.GetValue("Enabled", false),
                models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToArray(),
                Math.Max(1, section.GetValue("MaxReplicas", 3)),
                Math.Max(1, section.GetValue("MaxConcurrentPulls", 1)),
                string.IsNullOrWhiteSpace(section.GetValue<string>("Engine")) ? FitEngines.Ollama : section.GetValue<string>("Engine")!.Trim().ToLowerInvariant(),
                section.GetValue("RemoveIdleCopies", false),
                TimeSpan.FromMinutes(Math.Max(1, section.GetValue("PullTimeoutMinutes", 120.0))));
        }
    }

    /// <summary>D2: a model may be copied only if the operator named it — exactly, or by a prefix ending in <c>*</c>.</summary>
    internal static bool IsListed(IReadOnlyList<string> listed, string model) =>
        listed.Any(entry => entry.EndsWith('*')
            ? model.StartsWith(entry[..^1], StringComparison.OrdinalIgnoreCase)
            : SameModel(model, entry));

    /// <summary>One model by Ollama's resolution: case aside, and a bare name is its <c>:latest</c>.</summary>
    internal static bool SameModel(string a, string b) =>
        string.Equals(NodeRegistry.ModelKey(a), NodeRegistry.ModelKey(b), StringComparison.Ordinal);

    /// <summary>
    /// D1's signal: per model, the requests that found every holder busy since the last tick, at or over the threshold,
    /// busiest first. Every model's watermark moves on, so one that stays just under never builds up a delta.
    /// </summary>
    public IReadOnlyList<(string Model, long Delta)> Saturated(long threshold)
    {
        var counts = metrics.ModelSaturatedByModel();
        var pressured = counts
            .Select(pair => (Model: pair.Key, Delta: pair.Value - lastSaturated.GetOrAdd(pair.Key, 0)))
            .Where(row => row.Delta >= threshold)
            .OrderByDescending(row => row.Delta)
            .ToArray();

        foreach (var pair in counts)
        {
            lastSaturated[pair.Key] = pair.Value;
        }

        return pressured;
    }

    /// <summary>
    /// D3: the nodes that may be asked to take a copy, best first, and why each other node may not. Pure over the fleet's
    /// state, so the whole choice is testable without a hub.
    /// </summary>
    internal static (IReadOnlyList<NodeSnapshot> Candidates, IReadOnlyList<string> Skipped) ChooseNodes(
        string model,
        IReadOnlyCollection<NodeSnapshot> nodes,
        IReadOnlyCollection<NodeModelInventory> inventory,
        IReadOnlyCollection<Pull> inFlight,
        Func<string, bool> coolingDown)
    {
        var skipped = new List<string>();
        var candidates = new List<NodeSnapshot>();

        foreach (var node in nodes)
        {
            var holds = inventory.FirstOrDefault(entry => string.Equals(entry.NodeId, node.NodeId, StringComparison.OrdinalIgnoreCase))?
                .Models.Any(held => NodeRegistry.ModelNamesMatch(held.Name, model)) == true;

            var why = holds ? null
                : node.Cordoned ? "cordoned"
                : !node.SupportsModelManagement ? "its backend cannot pull models"
                : node.Management is null ? $"{node.Version} is older than 3.81 and cannot be asked for an install"
                : !node.Management.AllowFromHub ? "its owner has not let the coordinator install models (Node:Management:AllowFromHub)"
                : node.BackendHealth is { } health && health != BackendHealth.Healthy ? $"its backend is {health.ToString().ToLowerInvariant()}"
                : node.ResourceThrottled is true ? "it is over its own resource cap"
                : node.Sharing is { Paused: true } ? "its owner paused it"
                : inFlight.Any(pull => string.Equals(pull.NodeId, node.NodeId, StringComparison.OrdinalIgnoreCase)) ? "a pull is already running there"
                : coolingDown(node.NodeId) ? "it refused or failed this model recently (AutoScaling:CooldownMinutes)"
                : null;

            if (holds)
            {
                continue;
            }

            if (why is null)
            {
                candidates.Add(node);
            }
            else
            {
                skipped.Add($"{node.NodeId}: {why}");
            }
        }

        return (candidates
            .OrderBy(node => node.LocalInFlight)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToArray(), skipped);
    }

    /// <summary>How many nodes hold the model's weights, routable or not (a disabled copy is still a copy on disk).</summary>
    internal static int Holders(string model, IReadOnlyCollection<NodeModelInventory> inventory) =>
        inventory.Count(entry => !entry.Cordoned && entry.Models.Any(held => NodeRegistry.ModelNamesMatch(held.Name, model)));

    /// <summary>
    /// D3–D5: put one more copy of <paramref name="model"/> on the best node that agrees, within the operator's bounds.
    /// Returns whether a pull was started (or, dry, would have been asked for).
    /// </summary>
    public async Task<bool> TryPlaceAsync(string model, long delta, bool dryRun, TimeSpan cooldown, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var options = ReplicateOptions.Read(configuration);
        ForgetStalePulls(options, now);

        if (!IsListed(options.Models, model))
        {
            Decide(now, model, null, "not-listed", $"{delta} requests found every holder busy, and '{model}' is not in AutoScaling:Replicate:Models");
            return false;
        }

        var inventory = registry.ModelInventory();
        var inFlight = pulls.Values.ToArray();
        var copiesNow = Holders(model, inventory) + inFlight.Count(pull => NodeRegistry.ModelNamesMatch(pull.Model, model));

        if (copiesNow >= options.MaxReplicas)
        {
            Decide(now, model, null, "at-max", $"{copiesNow} copies already (AutoScaling:Replicate:MaxReplicas {options.MaxReplicas})");
            return false;
        }

        if (inFlight.Length >= options.MaxConcurrentPulls)
        {
            Decide(now, model, null, "waiting", $"{inFlight.Length} pull(s) already running (AutoScaling:Replicate:MaxConcurrentPulls {options.MaxConcurrentPulls})");
            return false;
        }

        var (candidates, skipped) = ChooseNodes(model, registry.Snapshot(now), inventory, inFlight,
            nodeId => cooldowns.TryGetValue((nodeId, model), out var until) && until > now);

        if (candidates.Count == 0)
        {
            Decide(now, model, null, "no-node", skipped.Count == 0 ? "every node already holds it" : string.Join("; ", skipped));
            return false;
        }

        foreach (var node in candidates.Take(MaxNodesAskedPerModel))
        {
            if (dryRun)
            {
                Decide(now, model, node.NodeId, "would-install", $"{delta} requests found every holder busy (dry run: AutoScaling:DryRun)");
                logger.LogInformation("Auto-scaler (dry-run): would ask node {NodeId} to install '{Model}' ({Delta} requests found every holder busy)", node.NodeId, model, delta);
                return true;
            }

            // D4: the node's own answer, by its owner's terms and its own estimate; never force.
            var answer = await control.AskAsync(node.NodeId, ManagementJob.Install, new ManagementRequest(Link: model, Engine: options.Engine), cancellationToken);

            if (!answer.Ok)
            {
                cooldowns[(node.NodeId, model)] = now + cooldown;
                Decide(now, model, node.NodeId, "refused", answer.Error ?? $"the node answered {answer.Status}");
                continue;
            }

            if (NodeManagementControl.ReadInstall(answer.Payload) is not { } install
                || !SameModel(install.Command.ModelName, model))
            {
                // D5: a copy under another name is not a copy of this model — the fleet would route nothing new to it.
                cooldowns[(node.NodeId, model)] = now + cooldown;
                Decide(now, model, node.NodeId, "refused", "the node would install it under another name, which adds no copy of this model");
                continue;
            }

            var pull = install.Command;
            var started = await commands.SendAsync(node.NodeId, pull.Kind, pull.ModelName, cancellationToken, tool: pull.Tool, engine: pull.Engine, context: pull.Context);

            if (started is null)
            {
                Decide(now, model, node.NodeId, "refused", "the node disconnected before the pull was sent");
                continue;
            }

            pulls[started.CommandId] = new Pull(started.CommandId, node.NodeId, model, pull.Engine, now);
            cooldowns[(node.NodeId, model)] = now + cooldown;
            audit.Record(node.NodeId, $"model.replicate:{model}", Actor, now);
            Decide(now, model, node.NodeId, "installing", $"{delta} requests found every holder busy; {install.Variant} for {install.Engine}, {install.DiskMiB} MiB on disk");
            logger.LogWarning(
                "Auto-scaler asked node {NodeId} to install '{Model}' ({Delta} requests found every holder busy) → command {CommandId}",
                node.NodeId, model, delta, started.CommandId);
            return true;
        }

        return false;
    }

    /// <summary>
    /// D6: delete a copy this scaler placed once it has served nothing for <paramref name="idleAfter"/>, while another node
    /// still serves the model. Never a copy it did not place.
    /// </summary>
    public async Task TickRemovalAsync(bool dryRun, TimeSpan idleAfter, TimeSpan cooldown, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var options = ReplicateOptions.Read(configuration);

        if (!options.RemoveIdleCopies)
        {
            return;
        }

        var inventory = registry.ModelInventory();

        foreach (var copy in copies.Values.ToArray())
        {
            var held = inventory.FirstOrDefault(entry => string.Equals(entry.NodeId, copy.NodeId, StringComparison.OrdinalIgnoreCase));

            if (held is null || !held.Models.Any(model => NodeRegistry.ModelNamesMatch(model.Name, copy.Model)))
            {
                // Gone, or removed by somebody else: nothing of ours is left to remove.
                if (held is not null)
                {
                    copies.TryRemove((copy.NodeId, copy.Model), out _);
                }

                continue;
            }

            var lastServed = metrics.LastServedUtc(copy.NodeId, copy.Model);
            var idleSince = lastServed is { } served && served > copy.PlacedUtc ? served : copy.PlacedUtc;

            if (now - idleSince < idleAfter
                || cooldowns.TryGetValue((copy.NodeId, copy.Model), out var until) && until > now)
            {
                continue;
            }

            var others = registry.FindNodesWithModel(copy.Model)
                .Count(node => !string.Equals(node.NodeId, copy.NodeId, StringComparison.OrdinalIgnoreCase));

            if (others == 0)
            {
                continue; // 78 D2 for weights: never the last copy that serves.
            }

            var why = $"placed {copy.PlacedUtc:u}, served nothing for {(now - idleSince).TotalMinutes:F0} min; {others} other node(s) serve it";

            if (dryRun)
            {
                Decide(now, copy.Model, copy.NodeId, "would-remove", why);
                continue;
            }

            var started = await commands.SendAsync(copy.NodeId, ModelCommand.KindDelete, copy.Model, cancellationToken, engine: copy.Engine);

            if (started is null)
            {
                continue;
            }

            copies.TryRemove((copy.NodeId, copy.Model), out _);
            cooldowns[(copy.NodeId, copy.Model)] = now + cooldown;
            audit.Record(copy.NodeId, $"model.remove-copy:{copy.Model}", Actor, now);
            Decide(now, copy.Model, copy.NodeId, "removing", why);
            logger.LogWarning("Auto-scaler deleted the copy of '{Model}' it placed on node {NodeId}: {Why}", copy.Model, copy.NodeId, why);
        }
    }

    /// <summary>When this scaler placed the model on the node, if it did — scale-in counts idleness from then (D7).</summary>
    public DateTimeOffset? PlacedUtc(string nodeId, string model) =>
        copies.TryGetValue((nodeId, model), out var copy) ? copy.PlacedUtc : null;

    public object Snapshot(bool autoScalingEnabled, bool dryRun)
    {
        var options = ReplicateOptions.Read(configuration);
        Decision[] recent;

        lock (decisionsLock)
        {
            recent = decisions.ToArray();
        }

        return new
        {
            enabled = autoScalingEnabled,
            dryRun,
            replicate = new
            {
                enabled = options.Enabled,
                models = options.Models,
                maxReplicas = options.MaxReplicas,
                maxConcurrentPulls = options.MaxConcurrentPulls,
                engine = options.Engine,
                removeIdleCopies = options.RemoveIdleCopies
            },
            pulls = pulls.Values.OrderBy(pull => pull.StartedUtc).Select(pull => new { commandId = pull.CommandId, nodeId = pull.NodeId, model = pull.Model, startedUtc = pull.StartedUtc }),
            copies = copies.Values.OrderBy(copy => copy.PlacedUtc).Select(copy => new { nodeId = copy.NodeId, model = copy.Model, placedUtc = copy.PlacedUtc }),
            decisions = recent.Select(decision => new { atUtc = decision.AtUtc, model = decision.Model, nodeId = decision.NodeId, action = decision.Action, why = decision.Why })
        };
    }

    internal IReadOnlyCollection<Pull> Pulls => pulls.Values.ToArray();

    internal IReadOnlyCollection<Copy> Copies => copies.Values.ToArray();

    internal IReadOnlyList<Decision> Decisions
    {
        get
        {
            lock (decisionsLock)
            {
                return decisions.ToArray();
            }
        }
    }

    private void OnProgress(ModelCommandProgress progress)
    {
        if (!progress.Done || !pulls.TryRemove(progress.CommandId, out var pull))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        if (progress.Error is null)
        {
            copies[(pull.NodeId, pull.Model)] = new Copy(pull.NodeId, pull.Model, pull.Engine, now);
            Decide(now, pull.Model, pull.NodeId, "installed", $"the pull finished in {(now - pull.StartedUtc).TotalSeconds:F0} s");
            logger.LogWarning("Auto-scaler placed '{Model}' on node {NodeId}", pull.Model, pull.NodeId);
        }
        else
        {
            Decide(now, pull.Model, pull.NodeId, "failed", progress.Error);
            logger.LogWarning("Auto-scaler's pull of '{Model}' on node {NodeId} failed: {Error}", pull.Model, pull.NodeId, progress.Error);
        }
    }

    /// <summary>A pull whose node left, or that outlived <c>PullTimeoutMinutes</c>, stops holding a place (D5).</summary>
    private void ForgetStalePulls(ReplicateOptions options, DateTimeOffset now)
    {
        foreach (var pull in pulls.Values.ToArray())
        {
            var why = registry.FindConnectionIdByNodeId(pull.NodeId) is null ? "the node disconnected during the pull"
                : now - pull.StartedUtc > options.PullTimeout ? $"no end heard in {options.PullTimeout.TotalMinutes:F0} min (AutoScaling:Replicate:PullTimeoutMinutes)"
                : null;

            if (why is not null && pulls.TryRemove(pull.CommandId, out _))
            {
                Decide(now, pull.Model, pull.NodeId, "abandoned", why);
            }
        }
    }

    private void Decide(DateTimeOffset at, string model, string? nodeId, string action, string why)
    {
        lock (decisionsLock)
        {
            decisions.AddFirst(new Decision(at, model, nodeId, action, why));

            while (decisions.Count > MaxDecisions)
            {
                decisions.RemoveLast();
            }
        }
    }

    private sealed class PairComparer : IEqualityComparer<(string NodeId, string Model)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((string NodeId, string Model) x, (string NodeId, string Model) y) =>
            string.Equals(x.NodeId, y.NodeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(NodeRegistry.ModelKey(x.Model) ?? x.Model, NodeRegistry.ModelKey(y.Model) ?? y.Model, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string NodeId, string Model) pair) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(pair.NodeId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(NodeRegistry.ModelKey(pair.Model) ?? pair.Model));
    }
}
