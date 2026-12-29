using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using InferHub.Shared.Contracts;

namespace InferHub.Coordinator.Services;

public sealed class NodeRegistry : INodeRegistry
{
    private readonly ConcurrentDictionary<string, NodeRegistryEntry> nodes = new();
    private readonly ConcurrentDictionary<string, StrongBox<int>> localInFlight = new();

    // Phase 108 D3: keyed (connection, model key). Released with the node's own counter, so an
    // entry never outlives the connection that owns it.
    private readonly ConcurrentDictionary<(string ConnectionId, string Model), StrongBox<int>> modelInFlight = new();

    public event Action? Changed;

    /// <summary>
    /// Phase 136: whether a node serves this model on its own whatever its backend says — a group it heads and reports
    /// running answers through the group's llama-server, not the node's own engine (whose Ollama may be down). Null: none.
    /// </summary>
    public Func<string, string, bool>? ServesOnItsOwn { get; set; }

    /// <summary>Phase 178 D4: whether a community account failed a check and is sent nothing until its bench ends.</summary>
    public Func<string?, bool>? Benched { get; set; }

    /// <summary>Phase 137 D2: why a configured shard group answers nobody now (the 503's sentence), or null when it is not one.</summary>
    public Func<string, string?>? WhyGroupIsNotServing { get; set; }

    /// <summary>Phase 138 D4: whether a model is a community shard group — a client must accept before it is sent there.</summary>
    public Func<string, bool>? IsCommunityGroup { get; set; }

    /// <summary>Phase 145 D1/D2: how long a request for a shard group may wait at the hub for it to run again; null when it does not.</summary>
    public Func<string, TimeSpan?>? GroupRetryWindow { get; set; }

    /// <summary>Phase 145 D1: how many times a shard group has stopped serving — a retry waits to see it change.</summary>
    public Func<string, long>? GroupInterruptions { get; set; }

    private void RaiseChanged() => Changed?.Invoke();

    public void Upsert(string connectionId, NodeRegistration registration, DateTimeOffset now)
    {
        var normalized = registration with
        {
            NodeId = Normalize(registration.NodeId, "unknown"),
            Name = Normalize(registration.Name, "unnamed-node"),
            OllamaEndpoint = Normalize(registration.OllamaEndpoint, "unknown"),
            Version = Normalize(registration.Version, "unknown"),
            Labels = NormalizeLabels(registration.Labels),
            MaxConcurrency = NormalizeMaxConcurrency(registration.MaxConcurrency),
            ModelSlots = NormalizeMaxConcurrency(registration.ModelSlots)
        };

        nodes.AddOrUpdate(
            connectionId,
            _ => Resolved(new NodeRegistryEntry(
                normalized,
                now,
                0,
                Array.Empty<ModelInfo>(),
                null,
                false,
                normalized.Capabilities,
                Array.Empty<NodeCapability>(),
                StreamedAttachments: normalized.SupportsStreamedAttachments,
                StreamedSpeech: normalized.SupportsStreamedSpeech)),
            (_, existing) => Resolved(existing with
            {
                Registration = normalized,
                LastSeenUtc = now,
                // A message that does not carry a declaration does not erase one. The node
                // declares on the model report (see NodeRegistration.Capabilities), and a
                // reconnect re-registers before it re-reports.
                DeclaredCapabilities = normalized.Capabilities ?? existing.DeclaredCapabilities,
                StreamedAttachments = normalized.SupportsStreamedAttachments ?? existing.StreamedAttachments,
                StreamedSpeech = normalized.SupportsStreamedSpeech ?? existing.StreamedSpeech
            }));

        localInFlight.GetOrAdd(connectionId, _ => new StrongBox<int>(0));
        RaiseChanged();
    }

    public bool Touch(string connectionId, Heartbeat heartbeat, DateTimeOffset now)
    {
        if (!nodes.TryGetValue(connectionId, out var existing))
        {
            return false;
        }

        nodes[connectionId] = existing with
        {
            LastSeenUtc = now,
            InFlight = Math.Max(0, heartbeat.InFlight),
            Backend = heartbeat.Backend,
            ResourceThrottled = heartbeat.ResourceThrottled,
            OnDemand = heartbeat.OnDemand
        };

        // Phase 69 D6, phase 82 the same way. A heartbeat arrives every few seconds and
        // deliberately does not wake the console; a *transition* does, because that is the thing
        // somebody wants to see the moment it happens. Raising on every beat would re-render every
        // panel per node per interval to deliver a value that changes twice a week.
        if (existing.Backend != heartbeat.Backend
            || existing.ResourceThrottled != heartbeat.ResourceThrottled
            || OnDemandChanged(existing.OnDemand, heartbeat.OnDemand))
        {
            RaiseChanged();
        }

        return true;
    }

    /// <summary>
    /// Phase 113: records a node's own sharing state. A paused node keeps its models and stays visible, and is
    /// unserviceable for new placement exactly as an over-cap one is (82) — the owner's word, held here.
    /// </summary>
    public bool RecordSharing(string connectionId, NodeSharingState state)
    {
        if (!nodes.TryGetValue(connectionId, out var existing))
        {
            return false;
        }

        nodes[connectionId] = existing with { Sharing = state };

        if (existing.Sharing?.Paused != state.Paused || existing.Sharing?.Mode != state.Mode)
        {
            RaiseChanged();
        }

        return true;
    }

    public bool ReportModels(string connectionId, NodeModels models, DateTimeOffset now)
    {
        if (!nodes.TryGetValue(connectionId, out var existing))
        {
            return false;
        }

        var normalizedModels = (models.Models ?? Array.Empty<ModelInfo>())
            .Where(model => !string.IsNullOrWhiteSpace(model.Name))
            .Select(model => model with { Name = model.Name.Trim(), Slots = model.Slots is >= 1 ? model.Slots : null })
            .ToArray();

        // Phase 69, found by running the published 3.36.0 image rather than by any test. A node
        // whose backend is down reports **zero models** (36 D7), and until v3.36 that emptiness was
        // the only thing unrouting it. It still arrives — so the model left the registry one
        // refresh interval after the backend died, and the refusal went straight back to the
        // `404 model not found` this phase exists to remove. Measured: the 503 held for six
        // seconds and the 404 returned for good.
        //
        // The health field is what unroutes a sick node now, so an empty report from one that has
        // declared an unhealthy backend is **held** rather than applied: the fleet still will not
        // dispatch there, and the hub can still name the model it is refusing and say why. The
        // decision lives entirely here, so a node older than v3.36 — which never declares health —
        // behaves exactly as it always did.
        var holdStaleInventory =
            normalizedModels.Length == 0
            && existing.Models.Count > 0
            && existing.Backend is not null and not BackendHealth.Healthy;

        // Phase 136, found on the published 3.96.0 image: holding also kept a shard group the head had just stopped, so it
        // stayed in /v1/models for good. A head reports its groups exactly even while its own engine is down, so what is held
        // is the engine's models only — a group's model is known by its digest.
        var held = holdStaleInventory
            ? existing.Models.Where(model => model.Digest != InferHub.Shared.Fit.ShardGroupState.Digest).ToArray()
            : normalizedModels;

        nodes[connectionId] = Resolved(existing with
        {
            LastSeenUtc = now,
            Models = held,
            // The timestamp is deliberately not advanced while holding: it says when that list was
            // last true, which is the question somebody reading a stale inventory is asking.
            ModelsRefreshedAt = holdStaleInventory ? existing.ModelsRefreshedAt : models.RefreshedAt,
            DeclaredCapabilities = holdStaleInventory
                ? existing.DeclaredCapabilities
                : models.Capabilities ?? existing.DeclaredCapabilities,
            StreamedAttachments = models.SupportsStreamedAttachments ?? existing.StreamedAttachments,
            StreamedSpeech = models.SupportsStreamedSpeech ?? existing.StreamedSpeech
        });

        RaiseChanged();
        return true;
    }

    public bool Remove(string connectionId)
    {
        localInFlight.TryRemove(connectionId, out _);
        ForgetModels(connectionId);
        if (!nodes.TryRemove(connectionId, out _))
        {
            return false;
        }

        RaiseChanged();
        return true;
    }

    public bool SetEffectiveConcurrency(string connectionId, int? maxConcurrency)
    {
        if (!nodes.TryGetValue(connectionId, out var existing))
        {
            return false;
        }

        var effective = NormalizeMaxConcurrency(maxConcurrency);

        if (existing.EffectiveMaxConcurrency == effective)
        {
            return true;
        }

        nodes[connectionId] = existing with { EffectiveMaxConcurrency = effective };
        RaiseChanged();
        return true;
    }

    public bool Cordon(string nodeId)
    {
        return SetCordoned(nodeId, true);
    }

    public bool Uncordon(string nodeId)
    {
        return SetCordoned(nodeId, false);
    }

    public string? FindConnectionIdByNodeId(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return null;
        }

        var trimmed = nodeId.Trim();

        foreach (var pair in nodes)
        {
            if (string.Equals(pair.Value.Registration.NodeId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Key;
            }
        }

        return null;
    }

    private bool SetCordoned(string nodeId, bool cordoned)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return false;
        }

        var trimmed = nodeId.Trim();
        var matched = false;
        var transitioned = false;

        foreach (var pair in nodes)
        {
            if (!string.Equals(pair.Value.Registration.NodeId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var existing = pair.Value;

            if (existing.Cordoned == cordoned)
            {
                matched = true;
                continue;
            }

            if (nodes.TryUpdate(pair.Key, existing with { Cordoned = cordoned }, existing))
            {
                matched = true;
                transitioned = true;
            }
        }

        if (transitioned)
        {
            RaiseChanged();
        }

        return matched;
    }

    public IReadOnlyCollection<NodeSnapshot> Snapshot(DateTimeOffset now)
    {
        return nodes
            .Select(pair => ToSnapshot(pair.Key, pair.Value, now))
            .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyCollection<ModelInfo> DistinctModels()
    {
        // Phase 130: a client sees only the models of the nodes its organisation may use.
        var scope = OrganisationScope.Current;

        return nodes
            .Values
            .SelectMany(entry => entry.Models.Select(model => new { entry.Registration, model }))
            .Where(item => scope is null || scope.Allows(item.Registration.Organisation, item.model.Name, null))
            .OrderBy(item => item.model.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Registration.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Registration.NodeId, StringComparer.OrdinalIgnoreCase)
            .GroupBy(item => item.model.Name, StringComparer.OrdinalIgnoreCase)
            // Phase 109: one node's slot count is not the fleet's, and /api/tags keeps its v3.72 shape.
            .Select(group => group.First().model with { Slots = null })
            .ToArray();
    }

    public IReadOnlyCollection<InferHub.Coordinator.Cluster.PeerModel> AdvertisedModels()
    {
        // The same serving question FindNodesWithModel asks (69 D2, 82, 113): a member must not send work here for a model
        // whose only holder is down, over its cap, paused by its owner, or cordoned.
        return nodes
            .Values
            .Where(entry => !entry.Cordoned
                // Phase 175 D1: a member forwards a request without knowing what its sender accepted, so it is not told of these.
                && entry.Registration.Community is null
                && entry.Backend is null or BackendHealth.Healthy
                && entry.ResourceThrottled is not true
                && entry.Sharing is not { Paused: true })
            .SelectMany(entry => entry.Models.Select(model => new InferHub.Coordinator.Cluster.PeerModel(
                model with { Slots = null },
                entry.Registration.Organisation)))
            .GroupBy(held => (held.Model.Name.ToLowerInvariant(), held.Organisation))
            .Select(group => group.First())
            .OrderBy(held => held.Model.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyCollection<NodeModelInventory> ModelInventory()
    {
        return nodes
            .Select(pair => new NodeModelInventory(
                pair.Key,
                pair.Value.Registration.NodeId,
                pair.Value.Registration.Name,
                pair.Value.Cordoned,
                pair.Value.Registration.SupportsModelManagement,
                pair.Value.Models))
            .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyCollection<CapabilitySummary> CapabilitySummary()
    {
        return nodes
            .Values
            .Where(entry => !entry.Cordoned)
            .SelectMany(entry => entry.Capabilities)
            .GroupBy(capability => capability.Kind, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CapabilitySummary(
                group.Key,
                group.Count(),
                group
                    .SelectMany(capability => capability.Models)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
                    .ToArray()))
            .OrderBy(summary => summary.Capability, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyCollection<RoutableNode> FindNodesWithModel(
        string model,
        string? capability = null,
        bool requireStreamedAttachments = false,
        bool includeUnserviceable = false,
        bool requireStreamedSpeech = false)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return Array.Empty<RoutableNode>();
        }

        // Phase 179 D1: the part of a scattered work this flow is sending, if it is one.
        var scatter = includeUnserviceable ? null : Community.CommunityScatter.Current;

        // Phase 179 D3: every member of a community group works on every token, so one group would be sent the whole.
        if (scatter is not null && IsCommunityGroup?.Invoke(model) == true)
        {
            return Array.Empty<RoutableNode>();
        }

        return nodes
            .Where(pair => !pair.Value.Cordoned
                // Phase 69 D2. "Who holds this model" and "who can serve it" were the same question
                // until a node could be up and unable to answer. This is the serving question; a
                // caller asking about possession — placement, discovery, a diagnosis — opts back in.
                //
                // Phase 82 widens the same question rather than adding a second one: a node over
                // its own resource cap still HAS the model, exactly like an unhealthy-backend node
                // (69 D2's own distinction), so it is unserviceable for NEW placement the same way.
                && (includeUnserviceable
                    // Phase 156, found on the published 3.117.0-rc.1: the backend's health is the *language engine's*, so it
                    // gates that engine's models only. A tool (speak, transcribe, image) runs its own worker and was refused
                    // with every chat model — a `:tools` node with no Ollama declared `speak` and was never sent one.
                    || ((pair.Value.Backend is null or BackendHealth.Healthy
                            || ServesOnItsOwn?.Invoke(pair.Value.Registration.NodeId, model) == true
                            || (capability is not null && !pair.Value.Models.Any(candidate => ModelNamesMatch(candidate.Name, model))))
                        && pair.Value.ResourceThrottled is not true
                        // Phase 113: a node its owner paused still has the model, and takes nothing new.
                        && pair.Value.Sharing is not { Paused: true }))
                && (!requireStreamedAttachments || pair.Value.StreamedAttachments is true)
                // Phase 70 D7. A pre-v3.37 node still serves buffered speech to the whole fleet;
                // it is only a streaming request that cannot see it.
                && (!requireStreamedSpeech || pair.Value.StreamedSpeech is true)
                && (capability is null
                    ? pair.Value.Models.Any(candidate => ModelNamesMatch(candidate.Name, model))
                    : NodeCapabilityResolver.Provides(pair.Value.Capabilities, capability, model))
                // Phase 175 D1, load-bearing: a community node answers only a request whose sender accepted that, and only work that
                // has a rate. Asking who HOLDS a model (includeUnserviceable) sends nobody anything, so it still sees them.
                && (includeUnserviceable
                    || pair.Value.Registration.Community is null
                    || (Community.CommunityConsent.Accepted && Community.CommunityMeter.Pays(capability)
                        // Phase 178 D4: an account that failed a check has lost its turn.
                        && Benched?.Invoke(pair.Value.Registration.Community.Account) != true
                        // Phase 179 D1: nor does one that was sent its share of the work this part belongs to.
                        && (scatter is null || scatter.Plan.HasRoom(
                            Community.CommunityScatter.OwnerOf(pair.Value.Registration.Community, pair.Value.Registration.NodeId)!, scatter.Index))))
                // Phase 130 D3: last, so a refusal is counted only for a node that could otherwise have served.
                && (OrganisationScope.Current is not { } organisation
                    || organisation.Allows(pair.Value.Registration.Organisation, model, capability)))
            .Select(pair => new RoutableNode(
                pair.Key,
                pair.Value.Registration.NodeId,
                pair.Value.Registration.Name,
                pair.Value.OnDemand))
            .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.NodeId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Phase 175 D1: some node holds this model and every one that does is a community node.</summary>
    public bool HeldOnlyByCommunity(string model)
    {
        var holders = nodes.Values.Where(entry => !entry.Cordoned && entry.Models.Any(held => ModelNamesMatch(held.Name, model))).ToArray();
        return holders.Length > 0 && holders.All(entry => entry.Registration.Community is not null);
    }

    public int IncrementInFlight(string connectionId)
    {
        var box = localInFlight.GetOrAdd(connectionId, _ => new StrongBox<int>(0));
        return Interlocked.Increment(ref box.Value);
    }

    public int DecrementInFlight(string connectionId)
    {
        if (!localInFlight.TryGetValue(connectionId, out var box))
        {
            return 0;
        }

        var value = Interlocked.Decrement(ref box.Value);

        if (value < 0)
        {
            Interlocked.Exchange(ref box.Value, 0);
            return 0;
        }

        return value;
    }

    public int IncrementInFlight(string connectionId, string? model)
    {
        if (ModelKey(model) is { } key)
        {
            var box = modelInFlight.GetOrAdd((connectionId, key), _ => new StrongBox<int>(0));
            Interlocked.Increment(ref box.Value);
        }

        return IncrementInFlight(connectionId);
    }

    public int DecrementInFlight(string connectionId, string? model)
    {
        if (ModelKey(model) is { } key && modelInFlight.TryGetValue((connectionId, key), out var box)
            && Interlocked.Decrement(ref box.Value) < 0)
        {
            Interlocked.Exchange(ref box.Value, 0);
        }

        return DecrementInFlight(connectionId);
    }

    public int GetModelInFlight(string connectionId, string model) =>
        ModelKey(model) is { } key && modelInFlight.TryGetValue((connectionId, key), out var box)
            ? Math.Max(0, Volatile.Read(ref box.Value))
            : 0;

    public int? GetModelSlots(string connectionId) =>
        nodes.TryGetValue(connectionId, out var entry) ? entry.Registration.ModelSlots : null;

    public int? GetModelSlots(string connectionId, string model)
    {
        if (!nodes.TryGetValue(connectionId, out var entry))
        {
            return null;
        }

        var key = ModelKey(model);
        var reported = entry.Models.FirstOrDefault(m => m.Slots is not null && ModelKey(m.Name) == key);
        return reported?.Slots ?? entry.Registration.ModelSlots;
    }

    private static IReadOnlyDictionary<string, int>? SlotsByModel(NodeRegistryEntry entry)
    {
        var reported = entry.Models.Where(m => m.Slots is not null).ToArray();

        return reported.Length == 0
            ? null
            : reported
                .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Slots!.Value, StringComparer.OrdinalIgnoreCase);
    }

    private IReadOnlyDictionary<string, int> ModelsInFlight(string connectionId) =>
        modelInFlight
            .Where(pair => pair.Key.ConnectionId == connectionId && Volatile.Read(ref pair.Value.Value) > 0)
            .ToDictionary(pair => pair.Key.Model, pair => Volatile.Read(ref pair.Value.Value), StringComparer.Ordinal);

    private void ForgetModels(string connectionId)
    {
        foreach (var key in modelInFlight.Keys.Where(key => key.ConnectionId == connectionId))
        {
            modelInFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The name Ollama would resolve: case-insensitive, and a bare name is its <c>:latest</c>.
    /// Null for a job that names no model, which then counts against the node only.
    /// </summary>
    internal static string? ModelKey(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var key = model.Trim().ToLowerInvariant();
        return key.EndsWith(":latest", StringComparison.Ordinal) ? key[..^":latest".Length] : key;
    }

    public int GetLocalInFlight(string connectionId)
    {
        if (!localInFlight.TryGetValue(connectionId, out var box))
        {
            return 0;
        }

        return Math.Max(0, Volatile.Read(ref box.Value));
    }

    public IReadOnlyCollection<NodeSnapshot> EvictStale(DateTimeOffset cutoffUtc, DateTimeOffset now)
    {
        var evicted = new List<NodeSnapshot>();

        foreach (var pair in nodes)
        {
            if (pair.Value.LastSeenUtc >= cutoffUtc)
            {
                continue;
            }

            if (nodes.TryRemove(pair.Key, out var removed))
            {
                localInFlight.TryRemove(pair.Key, out _);
                ForgetModels(pair.Key);
                evicted.Add(ToSnapshot(pair.Key, removed, now));
            }
        }

        if (evicted.Count > 0)
        {
            RaiseChanged();
        }

        return evicted;
    }

    private NodeSnapshot ToSnapshot(string connectionId, NodeRegistryEntry entry, DateTimeOffset now)
    {
        var ageSeconds = Math.Max(0, (now - entry.LastSeenUtc).TotalSeconds);

        return new NodeSnapshot(
            connectionId,
            entry.Registration.NodeId,
            entry.Registration.Name,
            entry.Registration.OllamaEndpoint,
            entry.Registration.Version,
            entry.LastSeenUtc,
            ageSeconds,
            entry.InFlight,
            GetLocalInFlight(connectionId),
            entry.Models.Count,
            entry.Registration.Labels ?? EmptyLabels,
            // A profile can only ever have lowered it (phase-43 D1), so this is the number the
            // saturation check and the console should both be reading.
            entry.EffectiveMaxConcurrency ?? entry.Registration.MaxConcurrency,
            entry.Cordoned,
            entry.Registration.SupportsModelManagement,
            entry.Capabilities,
            entry.Backend,
            entry.Registration.VramBudgetMiB,
            entry.Registration.VramReserveMiB,
            entry.ResourceThrottled,
            entry.OnDemand,
            entry.Registration.ModelSlots,
            ModelsInFlight(connectionId),
            SlotsByModel(entry),
            entry.Sharing,
            entry.Registration.Management,
            entry.Registration.Sealed,
            entry.Registration.Organisation,
            entry.Registration.Community);
    }

    /// <summary>
    /// Recomputes the resolved capability set. Called on every write that can change either half
    /// of the input — the declaration or the model list — so the resolved set is never stale and
    /// nothing downstream resolves it a second time (phase-40 D1).
    /// </summary>
    private static NodeRegistryEntry Resolved(NodeRegistryEntry entry) => entry with
    {
        Capabilities = NodeCapabilityResolver.Resolve(entry.DeclaredCapabilities, entry.Models)
    };

    private static readonly IReadOnlyDictionary<string, string> EmptyLabels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static string Normalize(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static IReadOnlyDictionary<string, string> NormalizeLabels(
        IReadOnlyDictionary<string, string>? labels)
    {
        if (labels is null || labels.Count == 0)
        {
            return EmptyLabels;
        }

        var copy = new Dictionary<string, string>(labels.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var pair in labels)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }

            copy[pair.Key.Trim()] = pair.Value ?? string.Empty;
        }

        return copy;
    }

    private static int? NormalizeMaxConcurrency(int? maxConcurrency)
    {
        return maxConcurrency is { } cap && cap >= 1 ? cap : null;
    }

    /// <summary>
    /// Phase 86 D4's hub half: the card changing hands or a switch starting is a transition worth
    /// waking the console for; the waiter count moving by one is not.
    /// </summary>
    private static bool OnDemandChanged(OnDemandState? before, OnDemandState? after)
    {
        if (before is null || after is null)
        {
            return before is not null || after is not null;
        }

        // Phase 187: on a budgeted card a tenant can arrive beside the holder, which is a transition
        // even though the most recently used one did not change.
        return !string.Equals(before.Holder, after.Holder, StringComparison.Ordinal)
            || before.Switching != after.Switching
            || !(before.Holders ?? []).SequenceEqual(after.Holders ?? [], StringComparer.Ordinal);
    }

    internal static bool ModelNamesMatch(string candidate, string requested)
    {
        return string.Equals(candidate.Trim(), requested.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed record NodeRegistryEntry(
        NodeRegistration Registration,
        DateTimeOffset LastSeenUtc,
        int InFlight,
        IReadOnlyList<ModelInfo> Models,
        DateTimeOffset? ModelsRefreshedAt,
        bool Cordoned,
        /// What the node said, verbatim — null when it said nothing (phase 40).
        IReadOnlyList<NodeCapability>? DeclaredCapabilities,
        /// What the router asks. Derived from the two fields above by <see cref="Resolved"/>.
        IReadOnlyList<NodeCapability> Capabilities,
        /// The cap after a profile clamped it (phase 43). Null = the registered value stands.
        int? EffectiveMaxConcurrency = null,
        /// Whether the node can pull a streamed attachment (phase 53). Null is what every node
        /// before v3.21 says, and it is read as "no" — the same null-is-not-a-declaration shape as
        /// <see cref="DeclaredCapabilities"/>, so a message carrying nothing erases nothing.
        bool? StreamedAttachments = null,
        /// What the node last said about its inference backend (phase 69). Null is **no opinion**
        /// — an older node, one that watches nothing, or a vendor-typed one — and is never read as
        /// unhealthy, because an upgrade that emptied a fleet of pre-v3.36 nodes would be the one
        /// unforgivable way to ship this.
        BackendHealth? Backend = null,
        /// Whether the node speaks the streamed-speech contract (phase 70). Same null-is-not-a-
        /// declaration shape as the field above it, for the same reason.
        bool? StreamedSpeech = null,
        /// Whether the node's own Node:ResourceLimits cap is tripped (phase 82). Same null-is-no-
        /// opinion shape as Backend, for the same reason — an older node, or one with no cap set.
        bool? ResourceThrottled = null,
        /// Who holds the node's card (phase 86). Null = the node does not run on demand.
        OnDemandState? OnDemand = null,
        /// Phase 113: whether the node takes new jobs, as its owner set it. Null = no opinion (an older node).
        NodeSharingState? Sharing = null);
}
