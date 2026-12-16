using System.Reflection;
using System.Collections.Concurrent;
using InferHub.Node.Backends;
using InferHub.Node.Backends.Supervision;
using InferHub.Node.Capabilities;
using InferHub.Node.Configuration;
using InferHub.Node.Profiles;
using InferHub.Node.Retrieval;
using InferHub.Node.Tools;
using InferHub.Node.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Vector;
using InferHub.Shared.Vector.Replication;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Options;

namespace InferHub.Node;

public sealed class CoordinatorConnection(
    IOptions<CoordinatorOptions> coordinatorOptions,
    IOptions<NodeOptions> nodeOptions,
    INodeIdentity nodeIdentity,
    IInferenceBackend backend,
    InferenceExecutor inferenceExecutor,
    ModelCommandExecutor modelCommandExecutor,
    ToolExecutor toolExecutor,
    IToolRuntime toolRuntime,
    IOptions<ToolOptions> toolOptionsAccessor,
    NodeProfileApplier profiles,
    RetrievalHost retrieval,
    ReplicaStore replicaStore,
    IBackendSupervisor supervisor,
    Resources.IResourceGovernor resourceGovernor,
    ILogger<CoordinatorConnection> logger,
    Resources.GpuArbiter? gpuArbiter = null,
    IEngineControl? engines = null,
    Backends.Colibri.IColibriControl? colibri = null,
    Backends.Strata.IStrataControl? strata = null,
    Update.UpdateManager? updates = null,
    Resources.Limits.IEngineLimiter? limiter = null,
    InferHub.Shared.Quota.QuotaTracker? quota = null,
    Control.NodeSharing? sharing = null,
    Fit.HubManagement? management = null,
    Identity.NodeCredential? credential = null,
    Configuration.EgressCheck? egress = null,
    Configuration.SealedEgress? sealedEgress = null,
    Backends.Shards.ShardWorker? shards = null,
    Control.NodeJobBoard? jobBoard = null,
    Backends.Shards.ShardTunnel? shardTunnel = null,
    Backends.Shards.ShardGroupHost? shardGroups = null,
    Backends.Shards.ShardSeeder? shardSeeds = null,
    Community.CommunityAccount? community = null,
    Community.CommunityReceipts? receipts = null) : IAsyncDisposable
{
    /// <summary>
    /// Phase 97's catalogue report, one per engine that has a catalogue (99): each has its own hub
    /// method, so a hub older than the engine drops only that report.
    /// </summary>
    private readonly (Backends.Catalog.ICatalogControl Control, string Method)[] catalogs =
        new (Backends.Catalog.ICatalogControl? Control, string Method)[] { (colibri, "ReportColibriState"), (strata, "ReportStrataState") }
            .Where(c => c.Control is not null)
            .Select(c => (c.Control!, c.Method))
            .ToArray();

    private readonly CoordinatorOptions coordinator = coordinatorOptions.Value;
    private readonly NodeOptions node = nodeOptions.Value;
    private readonly ToolOptions toolOptions = toolOptionsAccessor.Value;

    private readonly SemaphoreSlim reconnectLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly string nodeId = nodeIdentity.GetOrCreateNodeId();
    private readonly IReadOnlyList<string> endpoints = coordinatorOptions.Value.ResolvedEndpoints();
    private int endpointIndex;
    private HubConnection? connection;
    private Task? heartbeatTask;
    private Task? modelRefreshTask;
    // Phase 156: the backend's last listing and the connection it was reported on — repeated when the backend cannot
    // list, so the report (and the tools in it) still goes out. A new connection starts with none.
    private (HubConnection Connection, IReadOnlyList<ModelInfo> Models, DateTimeOffset At)? lastListing;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> activeJobs = new();
    private int inFlight;
    private int subscribedToEgress;

    /// <summary>Mesh jobs running on this node now — what an automatic update waits to reach zero (101 D4).</summary>
    public int InFlight => Volatile.Read(ref inFlight);

    /// <summary>Phase 112: <c>disabled</c>, or SignalR's own word for the connection (<c>connected</c>, <c>reconnecting</c>…).</summary>
    public string ConnectionState => !coordinator.Enabled
        ? "disabled"
        : connection?.State.ToString().ToLowerInvariant() ?? "disconnected";

    /// <summary>Phase 112: the coordinator address this node is using (or will try next).</summary>
    public string? CoordinatorUrl => coordinator.Enabled && endpoints.Count > 0 ? endpoints[Volatile.Read(ref endpointIndex) % endpoints.Count] : null;
    private bool subscribedToSupervisor;
    private bool subscribedToTools;
    private bool subscribedToArbiter;
    private bool subscribedToEngines;
    private bool subscribedToCatalogs;
    private bool subscribedToUpdates;
    private bool subscribedToLimits;
    private bool subscribedToSharing;
    private int hubHoldsSharing = -1;

    /// <summary>
    /// Phase 113: whether the hub this node is connected to took its last sharing report — null before one was sent.
    /// False is a hub older than 3.76, which cannot hold a pause: the node keeps sharing and says so (113 D1).
    /// </summary>
    public bool? HubHoldsSharing => Volatile.Read(ref hubHoldsSharing) switch { 1 => true, 0 => false, _ => null };
    private bool subscribedToQuota;
    private int quotaReportQueued;

    /// <summary>How long a change to the provider limits waits before it is reported, so a burst of responses is one report.</summary>
    internal TimeSpan QuotaReportDelay { get; set; } = TimeSpan.FromSeconds(10);
    private int onDemandBeatQueued;
    private LocalVectorStore? tailedStore;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        SubscribeToSupervisor();
        SubscribeToTools();
        SubscribeToArbiter();
        SubscribeToEngines();
        SubscribeToCatalogs();
        SubscribeToUpdates();
        SubscribeToLimits();
        SubscribeToShards();
        SubscribeToSharing();
        SubscribeToQuota();
        retrieval.CorpusChanged += OnCorpusChanged;
        return ConnectUntilSuccessfulAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeFromSupervisor();
        UnsubscribeFromTools();
        UnsubscribeFromArbiter();
        UnsubscribeFromEngines();
        UnsubscribeFromCatalogs();
        UnsubscribeFromUpdates();
        UnsubscribeFromLimits();
        UnsubscribeFromShards();
        if (subscribedToSharing && sharing is not null)
        {
            sharing.Changed -= OnSharingChanged;
            sharing.SharedModelsChanged -= OnBackendRecovered;
            subscribedToSharing = false;
        }
        UnsubscribeFromQuota();
        retrieval.CorpusChanged -= OnCorpusChanged;
        UnsubscribeFromTailedStore();
        await lifetime.CancelAsync();

        if (heartbeatTask is not null)
        {
            try
            {
                await heartbeatTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (modelRefreshTask is not null)
        {
            try
            {
                await modelRefreshTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (connection is not null)
        {
            await connection.StopAsync(cancellationToken);
            await connection.DisposeAsync();
            connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        UnsubscribeFromSupervisor();
        UnsubscribeFromTools();
        UnsubscribeFromArbiter();
        UnsubscribeFromEngines();
        UnsubscribeFromCatalogs();
        UnsubscribeFromUpdates();
        UnsubscribeFromLimits();
        UnsubscribeFromShards();
        if (subscribedToSharing && sharing is not null)
        {
            sharing.Changed -= OnSharingChanged;
            sharing.SharedModelsChanged -= OnBackendRecovered;
            subscribedToSharing = false;
        }
        retrieval.CorpusChanged -= OnCorpusChanged;
        UnsubscribeFromTailedStore();
        await lifetime.CancelAsync();
        reconnectLock.Dispose();
        lifetime.Dispose();

        if (connection is not null)
        {
            await connection.DisposeAsync();
        }
    }

    private void SubscribeToSupervisor()
    {
        if (!supervisor.IsSupervising || subscribedToSupervisor)
        {
            return;
        }

        subscribedToSupervisor = true;
        supervisor.Recovered += OnBackendRecovered;
        supervisor.Restarting += OnBackendRestarting;
    }

    private void UnsubscribeFromSupervisor()
    {
        if (!subscribedToSupervisor)
        {
            return;
        }

        subscribedToSupervisor = false;
        supervisor.Recovered -= OnBackendRecovered;
        supervisor.Restarting -= OnBackendRestarting;
    }

    private void SubscribeToTools()
    {
        if (!toolRuntime.Enabled || subscribedToTools)
        {
            return;
        }

        subscribedToTools = true;
        toolRuntime.CapabilitiesChanged += OnToolCapabilitiesChanged;
    }

    /// <summary>
    /// Phase 95. An engine came up, was stopped, or could not be launched: what this node serves
    /// changed, so the hub hears it now rather than a model refresh later — phase-36 D7's
    /// <c>Recovered</c> mechanism for the fourth reason.
    /// </summary>
    private void SubscribeToEngines()
    {
        if (engines is null || subscribedToEngines)
        {
            return;
        }

        subscribedToEngines = true;
        engines.Changed += OnEnginesChanged;
    }

    private void UnsubscribeFromEngines()
    {
        if (!subscribedToEngines || engines is null)
        {
            return;
        }

        subscribedToEngines = false;
        engines.Changed -= OnEnginesChanged;
    }

    private void OnEnginesChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportModelsAsync(lifetime.Token);
                await ReportBackendStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not re-report after an engine changed state");
            }
        });
    }

    /// <summary>
    /// Phase 97 (99 for Strata). A catalogue model started loading, loaded, failed or stopped — or a
    /// Strata install finished: the hub's panel hears it now. The model list itself goes out on the
    /// usual paths (a catalogue is listed loaded or not; an install is a pull, reported when it ends).
    /// </summary>
    private void SubscribeToCatalogs()
    {
        if (catalogs.Length == 0 || subscribedToCatalogs)
        {
            return;
        }

        subscribedToCatalogs = true;

        foreach (var (control, _) in catalogs)
        {
            control.Changed += OnCatalogChanged;
        }
    }

    private void UnsubscribeFromCatalogs()
    {
        if (!subscribedToCatalogs)
        {
            return;
        }

        subscribedToCatalogs = false;

        foreach (var (control, _) in catalogs)
        {
            control.Changed -= OnCatalogChanged;
        }
    }

    private void OnCatalogChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportCatalogStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not report a model catalogue after it changed");
            }
        });
    }

    /// <summary>
    /// Phase 101. A check found a release, a download started, a setup was launched: the console hears it
    /// now, because "applying" is exactly the state an admin who just pressed Update is watching for.
    /// </summary>
    private void SubscribeToSharing()
    {
        if (sharing is null || subscribedToSharing)
        {
            return;
        }

        subscribedToSharing = true;
        sharing.Changed += OnSharingChanged;
        // Phase 117: a model the owner keeps (or gives back) leaves (or joins) the hub's inventory now, not on the
        // next refresh — the same re-report a recovered backend sends.
        sharing.SharedModelsChanged += OnBackendRecovered;
    }

    /// <summary>
    /// Phase 128: a sealed node's egress check, to the hub on registration and whenever a check runs. A hub older than
    /// 3.88 has no such method; the node's own log and /api/control/egress still say it.
    /// </summary>
    private async Task ReportEgressStateAsync(CancellationToken cancellationToken)
    {
        if (egress?.Latest is not { } state || connection is not { State: HubConnectionState.Connected } activeConnection)
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportEgressState", state, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not report the egress check to the coordinator");
        }
    }

    private void OnEgressChecked(NodeEgressState state)
        => _ = Task.Run(() => ReportEgressStateAsync(lifetime.Token));

    private void OnSharingChanged(NodeSharingState state)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportSharingStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report the sharing state after it changed");
            }
        });
    }

    /// <summary>
    /// Phase 113: tells the hub whether this node takes new jobs — on registration and on every change. A hub older
    /// than 3.76 has no such method; the node then keeps sharing (it cannot make that hub hold a pause) and its status
    /// says so, once in the log and always in /api/control/status.
    /// </summary>
    private async Task ReportSharingStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (sharing is null || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportSharingState", sharing.State(nodeId), cancellationToken);
            Volatile.Write(ref hubHoldsSharing, 1);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref hubHoldsSharing, 0) != 0 && sharing.Paused)
            {
                logger.LogWarning("This coordinator cannot hold a sharing pause (it has no ReportSharingState: older than 3.76); this node keeps taking its jobs. {Message}", ex.Message);
            }
        }
    }

    private bool subscribedToShards;

    private void SubscribeToShards()
    {
        if (shards is not { Enabled: true } || subscribedToShards)
        {
            return;
        }

        subscribedToShards = true;
        shards.Changed += OnShardsChanged;
    }

    private void UnsubscribeFromShards()
    {
        if (!subscribedToShards || shards is null)
        {
            return;
        }

        subscribedToShards = false;
        shards.Changed -= OnShardsChanged;
    }

    private void OnShardsChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportShardStateAsync(lifetime.Token);

                // Phase 136 D4: a group that started or stopped answering is a model in or out of this node's list now,
                // not at the next model loop.
                if (shardGroups is { Enabled: true })
                {
                    await ReportModelsAsync(lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report the shard worker after it changed");
            }
        });
    }

    /// <summary>
    /// Phase 134 D5: what this node offers groups and whether its worker runs. Sent at registration and on every change —
    /// only when <c>Node:Shards:Enabled</c>, so a node that offers nothing sends what it always sent. A hub older than
    /// v3.94 has no such method: a debug line (40 D1).
    /// </summary>
    private async Task ReportShardStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (shards is not { Enabled: true } || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportShardState", shards.State(nodeId), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a shard report (older than 3.94)");
        }
    }

    private void SubscribeToLimits()
    {
        if (limiter is null || subscribedToLimits)
        {
            return;
        }

        subscribedToLimits = true;
        limiter.Changed += OnLimitsChanged;
    }

    private void UnsubscribeFromLimits()
    {
        if (!subscribedToLimits || limiter is null)
        {
            return;
        }

        subscribedToLimits = false;
        limiter.Changed -= OnLimitsChanged;
    }

    private void OnLimitsChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportLimitsStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report the runtime limits after they changed");
            }
        });
    }

    /// <summary>
    /// Tells the hub this node's runtime limits (phase 102): its own ceiling, what the profile asked for,
    /// what is in force, how each is held and what each runtime uses. Sent on registration, on the model
    /// loop and on every change. A hub older than v3.67 has no such method: a debug line (40 D1).
    /// </summary>
    private async Task ReportLimitsStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (limiter is null || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportLimitsState", limiter.State(nodeId), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a runtime limits report");
        }
    }

    /// <summary>
    /// Phase 106. Every vendor response can move a window, so a change is reported at most every ten
    /// seconds rather than once per request.
    /// </summary>
    private void SubscribeToQuota()
    {
        if (quota is null || subscribedToQuota)
        {
            return;
        }

        subscribedToQuota = true;
        quota.Changed += OnQuotaChanged;
    }

    private void UnsubscribeFromQuota()
    {
        if (!subscribedToQuota || quota is null)
        {
            return;
        }

        subscribedToQuota = false;
        quota.Changed -= OnQuotaChanged;
    }

    private void OnQuotaChanged()
    {
        if (Interlocked.Exchange(ref quotaReportQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(QuotaReportDelay, lifetime.Token);
                Volatile.Write(ref quotaReportQueued, 0);
                await ReportQuotaStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref quotaReportQueued, 0);
                logger.LogDebug(ex, "Could not report the provider limits after they changed");
            }
        });
    }

    /// <summary>
    /// Tells the hub how close this node's own providers are to a limit (phase 106). Sent on registration,
    /// on the model loop and (throttled) on every change, by a node that has any. A hub older than v3.70
    /// has no such method: a debug line (40 D1).
    /// </summary>
    private async Task ReportQuotaStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (quota is null || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        var providers = quota.Snapshot();

        if (providers.Count == 0)
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync(
                "ReportQuotaState",
                new InferHub.Shared.Quota.NodeQuotaState(nodeId, providers, DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a provider limits report");
        }
    }

    private void SubscribeToUpdates()
    {
        if (updates is null || subscribedToUpdates)
        {
            return;
        }

        subscribedToUpdates = true;
        updates.Changed += OnUpdateChanged;
    }

    private void UnsubscribeFromUpdates()
    {
        if (!subscribedToUpdates || updates is null)
        {
            return;
        }

        subscribedToUpdates = false;
        updates.Changed -= OnUpdateChanged;
    }

    private void OnUpdateChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportUpdateStateAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report the update state after it changed");
            }
        });
    }

    /// <summary>
    /// The hub asked this node to look for, or apply, a release (phase 101). Offloaded like a model command
    /// (98): a download is minutes, and every later hub call to this node would wait behind it. The node
    /// refuses for itself what its operator did not allow (43 D1); the refusal is reported as the state's
    /// <c>lastError</c>, which is where the console reads it.
    /// </summary>
    private async Task RunUpdateCommandAsync(NodeUpdateCommand command)
    {
        if (updates is null)
        {
            return;
        }

        var by = string.IsNullOrWhiteSpace(command.RequestedBy) ? "the coordinator" : command.RequestedBy!;
        Update.UpdateOutcome outcome;

        if (string.Equals(command.Kind, NodeUpdateCommand.KindApply, StringComparison.OrdinalIgnoreCase))
        {
            outcome = await updates.ApplyAsync(by, fromHub: true, lifetime.Token);
        }
        else if (string.Equals(command.Kind, NodeUpdateCommand.KindCheck, StringComparison.OrdinalIgnoreCase))
        {
            outcome = updates.Options.Check || updates.Options.AllowFromHub
                ? await updates.CheckAsync(lifetime.Token)
                : new Update.UpdateOutcome(false, "Update:Check and Update:AllowFromHub are both off on this node: it looks for no releases");
        }
        else
        {
            outcome = new Update.UpdateOutcome(false, $"'{command.Kind}' is not an update command");
        }

        if (outcome.Accepted)
        {
            logger.LogInformation("Update {Kind} from {By}: {Message}", command.Kind, by, outcome.Message);
        }
        else
        {
            logger.LogWarning("Update {Kind} from {By} refused: {Message}", command.Kind, by, outcome.Message);
            updates.Refused(outcome.Message);
        }
    }

    /// <summary>
    /// Tells the hub this node's version and the newest release it could move to (phase 101). Sent by every
    /// node, checking or not: "3.66.0, never checks, cannot apply" is an answer too. A hub older than v3.66
    /// has no such method: a debug line and a node that carries on (40 D1).
    /// </summary>
    private async Task ReportUpdateStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (updates is null || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportUpdateState", updates.State(nodeId), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept an update report");
        }
    }

    private void SubscribeToArbiter()
    {
        if (gpuArbiter is not { Enabled: true } || subscribedToArbiter)
        {
            return;
        }

        subscribedToArbiter = true;
        gpuArbiter.Changed += OnGpuHolderChanged;
    }

    private void UnsubscribeFromArbiter()
    {
        if (!subscribedToArbiter || gpuArbiter is null)
        {
            return;
        }

        subscribedToArbiter = false;
        gpuArbiter.Changed -= OnGpuHolderChanged;
    }

    /// <summary>
    /// Phase 86 D4. The card changed hands, so the hub hears it now rather than a heartbeat interval
    /// later. Coalesced: a burst of transitions (release, then the next tenant taking it) is one
    /// send, and that send reads the state as it is when it goes out, not as it was when queued.
    /// </summary>
    private void OnGpuHolderChanged()
    {
        if (Interlocked.Exchange(ref onDemandBeatQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), lifetime.Token);
                Volatile.Write(ref onDemandBeatQueued, 0);
                await SendHeartbeatAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref onDemandBeatQueued, 0);
                logger.LogDebug(ex, "On-demand heartbeat failed; the periodic one will carry it");
            }
        });
    }

    private void UnsubscribeFromTools()
    {
        if (!subscribedToTools)
        {
            return;
        }

        subscribedToTools = false;
        toolRuntime.CapabilitiesChanged -= OnToolCapabilitiesChanged;
    }

    /// <summary>
    /// A tool pool that has given up withdraws its capabilities, and a pool that recovers restores
    /// them. Either way the coordinator has to be told at once rather than on the next model
    /// refresh — phase-36 D7's <c>Recovered</c> event, for the same reason: up to a minute of the
    /// hub routing transcriptions at a node that stopped transcribing.
    /// </summary>
    private void OnToolCapabilitiesChanged()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportModelsAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not re-report capabilities after a tool changed state");
            }
        });
    }

    /// <summary>
    /// A broken backend reports zero models, which is what unroutes this node — so recovery has
    /// to push a fresh report rather than wait out <c>ModelRefreshInterval</c> (up to a minute of
    /// a healthy node sitting out of the fleet).
    /// </summary>
    private void OnBackendRecovered()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReportModelsAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not re-report models after the backend recovered");
            }
        });
    }

    /// <summary>
    /// The in-flight count lives here, so the cost of a restart is recorded by the thing that
    /// knows it. It is not <em>protected</em> — see the supervisor for why waiting to drain would
    /// be worse.
    /// </summary>
    private void OnBackendRestarting(BackendHealth health)
    {
        var running = Volatile.Read(ref inFlight);

        if (running == 0)
        {
            return;
        }

        logger.LogWarning(
            "The backend is {Health} and about to be restarted; {InFlight} in-flight job(s) will be lost.",
            health,
            running);
    }

    private HubConnection BuildConnection(string coordinatorUrl)
    {
        var hubUrl = BuildHubUrl(coordinatorUrl);
        var enrollmentSecret = coordinator.EnrollmentSecret;

        if (string.IsNullOrWhiteSpace(enrollmentSecret) && credential is not { HasCertificate: true })
        {
            logger.LogWarning(
                "Coordinator:EnrollmentSecret is not configured; the coordinator will refuse this node.");
        }

        var builder = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                if (!string.IsNullOrWhiteSpace(enrollmentSecret))
                {
                    options.Headers["X-Node-Enrollment-Secret"] = enrollmentSecret;
                }

                // Phase 127: a fresh proof on every request the client makes — the negotiate through the handler, the
                // WebSocket upgrade (the one the hub checks) through its own callback. An automatic reconnect makes new
                // ones too, so a nonce is never sent twice. No certificate: both add nothing.
                if (credential is not null)
                {
                    options.HttpMessageHandlerFactory = inner => new Identity.NodeProofHandler(credential) { InnerHandler = inner };
                    options.WebSocketConfiguration = socket =>
                    {
                        foreach (var (name, value) in credential.Proof())
                        {
                            socket.SetRequestHeader(name, value);
                        }
                    };
                }
            });

        // With a single coordinator, SignalR's automatic reconnect is exactly right and stays.
        // With an HA list it is not: it would spend its backoff schedule retrying the hub that
        // just lost the lease, while the node's own rotation is what actually finds the new
        // active one. Reconnect there is ours (phase 32).
        if (!coordinator.HasFailoverEndpoints())
        {
            builder = builder.WithAutomaticReconnect();
        }

        return builder.Build();
    }

    private Task Offload(Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                // Each handler reports its own failure to the hub; this is the backstop for a throw
                // that escaped one, which would otherwise vanish with the discarded task.
                logger.LogError(ex, "A coordinator call failed outside its own error handling");
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Phase 107. A hub job runs off SignalR's dispatch, so a node runs as many at once as the hub
    /// sends it (the hub holds them to <c>Node:MaxConcurrency</c>) and a <c>CancelJob</c> is no longer
    /// queued behind the job it cancels. The job is tracked <em>here</em>, before the hand-off: the
    /// next call SignalR dispatches may be that cancel, and a job not yet in <c>activeJobs</c> would
    /// miss it and run to the end.
    /// </summary>
    private Task RunOffDispatch(Guid jobId, Func<CancellationTokenSource, Task> run)
    {
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeJobs[jobId] = jobCts;

        return Offload(async () =>
        {
            try
            {
                // Phase 112, D4: the executors count this job as the hub's.
                using (Control.NodeActivity.FromMesh())
                {
                    await run(jobCts);
                }
            }
            finally
            {
                activeJobs.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(jobId, jobCts));
                jobCts.Dispose();
            }
        });
    }

    /// <summary>
    /// Phase 176 D4: the owner lent this machine to people who send requests, not to the coordinator's administrator. The calls
    /// that would manage it have no handler at all, so nothing later can forget to ask.
    /// </summary>
    private bool OnlyAnswers => community is { Enabled: true } && !node.Community.Managed;

    private void RegisterConnectionHandlers(HubConnection hubConnection)
    {
        hubConnection.On<InferenceJob>("RunJob", job => RunOffDispatch(job.JobId, jobCts => RunJobAsync(job, jobCts)));
        hubConnection.On<InferenceJob>("RunStreamingJob", job => RunOffDispatch(job.JobId, jobCts => RunStreamingJobAsync(job, jobCts)));

        // Phase 98, found on the published image: SignalR hands a client the hub's calls ONE AT A
        // TIME and waits for each handler, so a model command that awaited a whole pull or conversion
        // held every job sent to this node until it finished — a four-minute colibri convert, a
        // forty-minute Ollama pull. The command reports its outcome on its own progress stream, so it
        // runs off the dispatch — and since phase 107 so do the jobs above (RunOffDispatch).
        if (!OnlyAnswers)
        {
            hubConnection.On<ModelCommand>("ExecuteModelCommand", command => Offload(() => RunModelCommandAsync(command)));
            hubConnection.On<ToolJob>("ExecuteToolJob", job => RunOffDispatch(job.JobId, jobCts => RunToolJobAsync(job, jobCts)));
            hubConnection.On<ToolJob>("ExecuteStreamingToolJob", job => RunOffDispatch(job.JobId, jobCts => RunStreamingToolJobAsync(job, jobCts)));
            hubConnection.On<NodeProfile>("ApplyNodeProfile", OnApplyNodeProfile);
            hubConnection.On("ClearNodeProfile", () => OnApplyNodeProfile(null));
            hubConnection.On<VectorReplicaAssignment>("AssignVectorReplica", OnAssignVectorReplica);
            hubConnection.On<VectorReplicaOp>("ApplyVectorOp", OnApplyVectorOp);
            hubConnection.On<string>("DropVectorReplica", OnDropVectorReplica);
            hubConnection.On<string>("RequestCorpusSnapshot", OnRequestCorpusSnapshot);
            hubConnection.On<string>("PromoteCorpusReplica", collection => _ = OnPromoteCorpusReplicaAsync(collection));
            hubConnection.On<NodeUpdateCommand>("NodeUpdate", command => Offload(() => RunUpdateCommandAsync(command)));
        }

        hubConnection.On<Guid>("CancelJob", CancelJob);
        // Phase 135 D1: who this node may reach and accept through its shard tunnel, decided by the hub. Offloaded: opening
        // forwards is quick, but a SignalR client runs handlers one at a time (107).
        hubConnection.On<InferHub.Shared.Fit.ShardPeerList>("ShardPeers", list => Offload(() => { shardTunnel?.SetPeers(list); return Task.CompletedTask; }));
        // Phase 136 D1: the groups this node heads, whole, as the coordinator decided.
        hubConnection.On<InferHub.Shared.Fit.ShardGroupList>("ShardGroups", list => Offload(() => { shardGroups?.SetGroups(list); return Task.CompletedTask; }));
        // Phase 143 D1: the layers this node will hold in a group, so it can fill its cache from its own copy of the file first.
        hubConnection.On<InferHub.Shared.Fit.ShardSeedList>("ShardSeeds", list => Offload(() => { shardSeeds?.SetSeeds(list); return Task.CompletedTask; }));

        hubConnection.Reconnecting += error =>
        {
            logger.LogWarning(error, "Coordinator connection lost; reconnecting");
            return Task.CompletedTask;
        };

        hubConnection.Reconnected += async connectionId =>
        {
            logger.LogInformation("Coordinator connection reconnected as {ConnectionId}", connectionId);

            try
            {
                await RegisterAsync(lifetime.Token);
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested)
            {
                // Phase 176: refused now though not before (its account was blocked, the door is full). Started over with the
                // usual delay; offloaded, because SignalR waits for this handler before it can close the connection.
                logger.LogWarning(ex, "The coordinator did not register this node after a reconnect");
                _ = Offload(async () =>
                {
                    Interlocked.CompareExchange(ref connection, null, hubConnection);
                    await hubConnection.DisposeAsync();
                    await Task.Delay(coordinator.RetryDelay, lifetime.Token);
                    await ConnectUntilSuccessfulAsync(lifetime.Token);
                });
            }
        };

        hubConnection.Closed += async error =>
        {
            if (lifetime.IsCancellationRequested)
            {
                return;
            }

            // Rotation disposes the connection it replaced, which fires this. Only the *current*
            // connection closing is a reason to reconnect; otherwise a successful failover would
            // immediately kick off a second connect loop against the hub it just left.
            if (!ReferenceEquals(Volatile.Read(ref connection), hubConnection))
            {
                return;
            }

            logger.LogWarning(error, "Coordinator connection closed; retrying");
            await ConnectUntilSuccessfulAsync(lifetime.Token);
        };
    }

    private async Task ConnectUntilSuccessfulAsync(CancellationToken cancellationToken)
    {
        await reconnectLock.WaitAsync(cancellationToken);

        try
        {
            var attemptsSinceDelay = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (connection is { State: HubConnectionState.Connected })
                {
                    return;
                }

                var url = endpoints[endpointIndex];

                try
                {
                    logger.LogInformation("Connecting to coordinator {CoordinatorUrl}", url);

                    // Phase 127: enroll with a one-time token, or renew a certificate past two thirds of its life.
                    if (credential is not null)
                    {
                        await credential.EnsureAsync(url, cancellationToken);
                    }

                    var candidate = BuildConnection(url);
                    RegisterConnectionHandlers(candidate);

                    try
                    {
                        await candidate.StartAsync(cancellationToken);
                    }
                    catch
                    {
                        await candidate.DisposeAsync();
                        throw;
                    }

                    await ReplaceConnectionAsync(candidate);

                    try
                    {
                        await RegisterAsync(cancellationToken);
                    }
                    catch
                    {
                        // Phase 176: a connection the hub refused to register is not one. Left open, the next turn of this
                        // loop took it for success, and the node sat there without a job or a word.
                        Interlocked.CompareExchange(ref connection, null, candidate);
                        await candidate.DisposeAsync();
                        throw;
                    }

                    EnsureHeartbeatLoop();
                    EnsureModelRefreshLoop();
                    // Phase 131: a sealed node's relay downloads go to the coordinator it is connected to.
                    sealedEgress?.UseCoordinator(url);
                    logger.LogInformation("Connected to coordinator {CoordinatorUrl}", url);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A standby refuses the handshake, so a failure here is the normal way a node
                    // discovers which hub is leading — try the next one immediately, and only
                    // back off once the whole list has been tried (phase 32).
                    endpointIndex = (endpointIndex + 1) % endpoints.Count;
                    attemptsSinceDelay++;

                    if (attemptsSinceDelay < endpoints.Count)
                    {
                        logger.LogWarning(ex, "Coordinator {CoordinatorUrl} did not accept this node; trying the next one", url);
                        continue;
                    }

                    attemptsSinceDelay = 0;
                    logger.LogWarning(ex, "Could not connect to coordinator; retrying in {DelaySeconds}s", coordinator.RetryDelay.TotalSeconds);
                    await Task.Delay(coordinator.RetryDelay, cancellationToken);
                }
            }
        }
        finally
        {
            reconnectLock.Release();
        }
    }

    private async Task ReplaceConnectionAsync(HubConnection candidate)
    {
        var previous = Interlocked.Exchange(ref connection, candidate);

        if (previous is null || ReferenceEquals(previous, candidate))
        {
            return;
        }

        try
        {
            await previous.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not dispose the previous coordinator connection");
        }
    }

    private async Task RegisterAsync(CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            throw new InvalidOperationException("Coordinator connection has not been built.");
        }

        var inventory = OnlyAnswers ? [] : replicaStore.Inventory();
        var registration = new NodeRegistration(
            nodeId,
            node.Name,
            backend.Endpoint,
            GetVersion(),
            node.Labels.Count == 0 ? null : new Dictionary<string, string>(node.Labels),
            // The clamped cap, not the configured one: a node that reconnects while a profile has
            // lowered its concurrency must not spend one registration advertising the higher number.
            profiles.Effective.MaxConcurrency,
            inventory.Count == 0 ? null : inventory,
            modelCommandExecutor.ManagesModels && !OnlyAnswers,
            // Capabilities are declared on the model report, not here (phase-40 D1's note).
            Capabilities: null,
            // This one *is* declared here, because unlike a capability it does not follow from
            // asking the backend what it holds — it is one key on this box (phase-53 D5), and a
            // hub needs the answer before the first job, not after the first model refresh.
            SupportsStreamedAttachments: toolOptions.SupportsStreamedAttachments,
            // Constant, and that is the whole content of it (phase-70 D7): this build understands
            // a streamed synthesis. There is no key to turn it off, because a node that answered
            // one with a file would be telling the caller about attachments.
            SupportsStreamedSpeech: true,
            // The same Node:Vram figures NodeProfileClamp already gates image-recipe narrowing
            // against (phase-74), reported so the hub can precheck a model-enable request before
            // pushing it down. 0 means "no gate" on this box, same as everywhere else Vram.BudgetMiB
            // is read — reported as-is, not translated to null, so the coordinator sees the same
            // "not declared" the node itself sees.
            VramBudgetMiB: node.Vram.BudgetMiB,
            VramReserveMiB: node.Vram.ReserveMiB,
            // Phase 108 D2: the operator's number wins; otherwise what the engine declares, which is
            // nothing for every backend but Ollama.
            ModelSlots: node.ModelSlots ?? backend.ModelSlots,
            // Phase 120: the owner's terms, for the console to show; each request is decided live on this side.
            Management: OnlyAnswers ? null : management?.Terms(),
            // Phase 122: said, so the hub can show it and warn when its relay is off.
            Sealed: node.Sealed ? true : null,
            Organisation: string.IsNullOrWhiteSpace(node.Organisation) ? null : node.Organisation.Trim(),
            // Phase 175: the account and nothing else; its key stays on this machine.
            Community: community is { Enabled: true } ? new InferHub.Shared.Community.NodeCommunity(community.Account) : null);

        await connection.InvokeAsync("Register", registration, cancellationToken);
        nextStanding = default; // a coordinator that came back may be a newer one
        receiptDue = true;

        if (!OnlyAnswers)
        {
            await RequestProfileAsync(cancellationToken);
        }

        await ReportModelsAsync(cancellationToken);
        // Phase 101. Here as well as on the model loop, which returns early when the backend cannot list —
        // and a node whose engine is down is still a node an admin may want to update.
        await ReportUpdateStateAsync(cancellationToken);
        // Phase 102, for the same reason: limits hold whether or not the engine is up.
        await ReportLimitsStateAsync(cancellationToken);
        // Phase 134: the slice offered to groups, whether or not the engine is up.
        await ReportShardStateAsync(cancellationToken);
        // Phase 113: before any job can be routed here, whether this node takes them.
        await ReportSharingStateAsync(cancellationToken);

        if (egress is not null && Interlocked.Exchange(ref subscribedToEgress, 1) == 0)
        {
            egress.Changed += OnEgressChecked;
        }

        await ReportEgressStateAsync(cancellationToken);
        // Phase 106: a provider at its limit is exactly when the engine may look down.
        await ReportQuotaStateAsync(cancellationToken);

        logger.LogInformation(
            "Registered node {NodeId} ({NodeName}) with coordinator",
            registration.NodeId,
            registration.Name);
    }

    /// <summary>
    /// Phase 43, D2. The node <em>asks</em> at registration rather than waiting to be told, so a hub
    /// that never learned this node was away — a reboot, a network partition, a coordinator restart
    /// — does not have to track who has what. Desired state converges because whoever comes back
    /// asks the question again.
    /// </summary>
    private async Task RequestProfileAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        NodeProfileAssignment? assignment;

        try
        {
            assignment = await activeConnection.InvokeAsync<NodeProfileAssignment?>(
                "RequestNodeProfile",
                nodeId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            // A hub older than v3.11 has no such method, and a node that refused to register over
            // that would be exactly the mixed-fleet outage phase-40 D1 exists to avoid.
            logger.LogDebug(ex, "This coordinator did not answer a profile request; running local configuration");
            return;
        }

        if (assignment is null || assignment.IsConflict)
        {
            if (assignment?.IsConflict is true)
            {
                logger.LogWarning(
                    "The coordinator reports that {Count} profiles match this node ({Profiles}); it has sent none and this node keeps what it is running. Fix the selectors.",
                    assignment.Conflicts!.Count,
                    string.Join(", ", assignment.Conflicts!));
            }

            return;
        }

        await ApplyProfileAsync(assignment.Profile, cancellationToken);
    }

    /// <summary>A live push: an operator wrote or deleted a profile that matches this node.</summary>
    private void OnApplyNodeProfile(NodeProfile? profile)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ApplyProfileAsync(profile, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not apply the node profile the coordinator sent");
            }
        });
    }

    /// <summary>
    /// Clamp it, apply it, say what happened, and run whatever model commands survived. Refusals are
    /// per item and never all-or-nothing (D6): a profile that asks for one impossible thing and four
    /// possible ones applies the four.
    /// </summary>
    private async Task ApplyProfileAsync(NodeProfile? profile, CancellationToken cancellationToken)
    {
        var application = await profiles.ApplyAsync(nodeId, profile, cancellationToken);
        var activeConnection = connection;

        if (activeConnection is { State: HubConnectionState.Connected })
        {
            try
            {
                await activeConnection.InvokeAsync("ReportProfileState", application.State, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report profile state to the coordinator");
            }
        }

        // Phase 44, D6. Say what the corpus is doing right after a profile touched it, rather than
        // waiting for the periodic report: an operator who just switched retrieval on is looking at
        // the console now, and "pending" for thirty seconds reads as "it did not work".
        await ReportCorpusStateAsync(cancellationToken);

        // Phase 45, and a profile is the *most* likely thing to have just suspended a pool — so the
        // console shows `suspended` rather than `running` for the next refresh interval.
        await ReportToolStateAsync(cancellationToken);

        // Phase 95: a profile that stopped an engine is looked at right away, same as a tool.
        await ReportBackendStateAsync(cancellationToken);
        await ReportCatalogStateAsync(cancellationToken);

        if (application.Changed)
        {
            // The declaration is what unroutes this node for a capability the profile switched off,
            // so it has to go out at once rather than on the next refresh — the phase-36 D7
            // mechanism again, for the third reason.
            await ReportModelsAsync(cancellationToken);
        }

        if (application.Commands.Count == 0)
        {
            return;
        }

        // Model commands go down the one path that already exists for them (phase 26), progress
        // frames and all. A second pull path is a second set of bugs.
        //
        // Not awaited, and that is the point: a profile arrives during registration, and a pull is
        // minutes. Waiting for one here would hold up the connection that is meant to be carrying
        // its progress — the profile reports them as `pending` precisely so the answer can come
        // later.
        _ = Task.Run(async () =>
        {
            foreach (var command in application.Commands)
            {
                try
                {
                    await RunModelCommandAsync(command);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Profile-driven {Kind} of '{Model}' failed", command.Kind, command.ModelName);
                }
            }
        });
    }

    private void EnsureHeartbeatLoop()
    {
        if (heartbeatTask is { IsCompleted: false })
        {
            return;
        }

        heartbeatTask = Task.Run(SendHeartbeatsAsync);
    }

    private void EnsureModelRefreshLoop()
    {
        if (modelRefreshTask is { IsCompleted: false })
        {
            return;
        }

        modelRefreshTask = Task.Run(SendModelReportsAsync);
    }

    private async Task SendHeartbeatsAsync()
    {
        using var timer = new PeriodicTimer(coordinator.HeartbeatInterval);

        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                await SendHeartbeatAsync(lifetime.Token);
                await timer.WaitForNextTickAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Heartbeat failed");

                try
                {
                    await timer.WaitForNextTickAsync(lifetime.Token);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task SendHeartbeatAsync(CancellationToken cancellationToken)
    {
        if (connection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        // Phase 69. `Health` is null until the supervisor has made up its mind, and null on a node
        // that watches nothing — both travel as "no opinion", which the hub reads as routable.
        //
        // Phase 82: `ResourceThrottled` is null on a node with no Node:ResourceLimits cap configured
        // (NoResourceGovernor.IsThrottled is always false, never "no opinion" as a bool — so the
        // null is applied here, from whether a cap exists at all, not from the governor's verdict).
        var heartbeat = new Heartbeat(
            nodeId,
            DateTimeOffset.UtcNow,
            Volatile.Read(ref inFlight),
            supervisor.Health,
            node.ResourceLimits.IsConfigured ? resourceGovernor.IsThrottled : null,
            // Phase 86. Null unless Node:OnDemand is on, which the hub reads as "route as before".
            gpuArbiter?.Snapshot());

        await connection.InvokeAsync("Heartbeat", heartbeat, cancellationToken);
        await AskStandingAsync(connection, cancellationToken);
    }

    private DateTimeOffset nextStanding;

    /// <summary>Phase 175: what this node's account has earned, for its owner to see in <c>/api/control/status</c>.</summary>
    private async Task AskStandingAsync(HubConnection hub, CancellationToken cancellationToken)
    {
        if (community is not { Enabled: true } || DateTimeOffset.UtcNow < nextStanding)
        {
            return;
        }

        nextStanding = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(30, coordinator.HeartbeatInterval.TotalSeconds * 3));

        try
        {
            community.Standing = await hub.InvokeAsync<InferHub.Shared.Community.CommunityStanding>("CommunityStanding", cancellationToken);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException ex)
        {
            // A coordinator before 3.136 has no such method, and would also send this node anybody's request: said, once an hour.
            community.Standing = null;
            nextStanding = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
            logger.LogWarning("The coordinator does not keep community points ({Error}). Before 3.136 it does not ask senders' consent either", ex.Message);
            return;
        }

        await AskReceiptAsync(hub, community.Standing, cancellationToken);
    }

    private bool receiptDue;
    private DateTimeOffset noReceiptsUntil;

    /// <summary>
    /// Phase 176 D5: asked when the balance is another than the one signed for, and after every new connection — a coordinator
    /// that came back may have come back with another book.
    /// </summary>
    private async Task AskReceiptAsync(HubConnection hub, InferHub.Shared.Community.CommunityStanding? standing, CancellationToken cancellationToken)
    {
        if (receipts is null || community?.Account is not { } account)
        {
            return;
        }

        var coordinatorUrl = endpoints[endpointIndex];
        var held = receipts.Of(coordinatorUrl, account);
        community.Receipt = held;

        if (standing is not { Earning: true } || DateTimeOffset.UtcNow < noReceiptsUntil)
        {
            return;
        }

        if (standing.MicroPoints == (held?.Receipt.MicroPoints ?? 0) && !(receiptDue && held is not null))
        {
            return;
        }

        try
        {
            if (await hub.InvokeAsync<InferHub.Shared.Community.PointsReceipt?>("CommunityReceipt", held?.Receipt.Seq ?? 0, cancellationToken) is { } receipt)
            {
                receipts.Take(coordinatorUrl, account, receipt);
                community.Receipt = receipts.Of(coordinatorUrl, account);
            }
            else if (held is not null)
            {
                logger.LogWarning("The coordinator signed a receipt on {When:u} and signs none now; that one is kept", held.Receipt.At);
            }

            receiptDue = false;
        }
        catch (Microsoft.AspNetCore.SignalR.HubException ex)
        {
            noReceiptsUntil = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
            logger.LogInformation("The coordinator signs no receipts ({Error}); one before 3.137 does not", ex.Message);
        }
    }

    private async Task RunJobAsync(InferenceJob job, CancellationTokenSource jobCts)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            logger.LogWarning("Received job {JobId} while not connected to coordinator", job.JobId);
            return;
        }

        Interlocked.Increment(ref inFlight);

        try
        {
            logger.LogInformation("Running {JobKind} job {JobId}", job.Kind, job.JobId);
            var result = await inferenceExecutor.RunAsync(job, jobCts.Token);

            // A cancelled blocking job has nobody waiting for it: the hub dropped it when it sent the
            // cancel. Unlike a tool job (whose cancel is answered, 47 D3) there is nothing to return.
            if (activeConnection.State is HubConnectionState.Connected && !jobCts.IsCancellationRequested)
            {
                await activeConnection.InvokeAsync("JobResult", result, jobCts.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || jobCts.IsCancellationRequested)
        {
            logger.LogInformation("Job {JobId} was canceled", job.JobId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not return result for job {JobId}", job.JobId);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    private async Task RunStreamingJobAsync(InferenceJob job, CancellationTokenSource jobCts)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            logger.LogWarning("Received streaming job {JobId} while not connected to coordinator", job.JobId);
            return;
        }

        Interlocked.Increment(ref inFlight);

        try
        {
            logger.LogInformation("Running streaming {JobKind} job {JobId}", job.Kind, job.JobId);

            var chunks = inferenceExecutor.StreamAsync(job, jobCts.Token);

            await activeConnection.InvokeAsync(
                "StreamChunks",
                job.Watch is { } followedId ? FollowAsync(job, followedId, chunks, activeConnection, jobCts.Token) : chunks,
                jobCts.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || jobCts.IsCancellationRequested)
        {
            logger.LogInformation("Streaming job {JobId} was canceled", job.JobId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stream result for job {JobId}", job.JobId);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    private readonly Control.NodeJobBoard followed = jobBoard ?? new Control.NodeJobBoard();

    /// <summary>How often a followed job is reported on while nothing about it changes.</summary>
    internal static TimeSpan JobReportInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Phase 150: a job the hub says somebody follows. The pieces pass through untouched and are counted; beside
    /// them the node reports — at once, when the first piece arrives, and every <see cref="JobReportInterval"/> —
    /// so the hub can tell a model still loading from a node gone quiet.
    /// </summary>
    private async IAsyncEnumerable<InferenceChunk> FollowAsync(
        InferenceJob job,
        Guid followedId,
        IAsyncEnumerable<InferenceChunk> chunks,
        HubConnection hub,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var entry = followed.Begin(job.JobId, followedId, job.Kind, Control.NodeActivity.ModelOf(job.RequestJson));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reporting = ReportJobAsync(entry, hub, stop.Token);

        try
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                entry.Took();
                yield return chunk;
            }
        }
        finally
        {
            stop.Cancel();
            followed.End(job.JobId);
            await reporting;
        }
    }

    private async Task ReportJobAsync(Control.FollowedJob entry, HubConnection hub, CancellationToken cancellationToken)
    {
        string? saidStage = null;
        var saidAt = DateTimeOffset.MinValue;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;

                if (entry.Stage != saidStage || now - saidAt >= JobReportInterval)
                {
                    saidStage = entry.Stage;
                    saidAt = now;

                    // Not awaited for an answer: a hub before 3.103 has no such method, and a report is never
                    // worth failing a job for.
                    await hub.SendAsync(
                        "ReportJobProgress",
                        new InferenceJobProgress(
                            entry.JobId, nodeId, entry.Stage, entry.Pieces, (long)(now - entry.StartedAt).TotalMilliseconds,
                            entry.Pieces == 0 ? WhatAGroupIsDoing(entry.Model) : null),
                        cancellationToken);
                }

                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not report on job {JobId}", entry.JobId);
        }
    }

    /// <summary>For a job whose model is a shard group this node heads and that is not running yet: where its load is (142 D2).</summary>
    private string? WhatAGroupIsDoing(string? model)
    {
        if (model is null || shards is not { Enabled: true })
        {
            return null;
        }

        try
        {
            var group = shards.State(nodeId).Groups?.FirstOrDefault(g => string.Equals(g.Name, model, StringComparison.OrdinalIgnoreCase));

            if (group is null || group.State == InferHub.Shared.Fit.ShardGroupState.Running)
            {
                return null;
            }

            var expect = group.Layers?.Sum(l => l.ExpectMiB ?? 0) ?? 0;
            var sent = group.Layers?.Sum(l => Math.Min(l.SentMiB ?? 0, l.ExpectMiB ?? 0)) ?? 0;

            return expect > 0
                ? $"group {group.State}: {sent} of {expect} MiB sent to its members"
                : $"group {group.State}";
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task RunModelCommandAsync(ModelCommand command)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            logger.LogWarning("Received model command {CommandId} while not connected", command.CommandId);
            return;
        }

        using var commandCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);

        try
        {
            logger.LogInformation("Executing {Kind} model command {CommandId}", command.Kind, command.CommandId);

            // Upload the progress frames as a client-to-server stream, exactly like StreamChunks —
            // the same reason the hub method must not declare a CancellationToken parameter applies.
            await activeConnection.InvokeAsync(
                "StreamModelCommandProgress",
                modelCommandExecutor.ExecuteAsync(command, nodeId, commandCts.Token),
                commandCts.Token);

            // Found in phase 96's mesh test, true since 26: a pulled model was not routable until the
            // next refresh interval, and a deleted one stayed routable for as long. Say so now.
            // Phase 109: a warm or an unload too — a llama.cpp model's slot count is asked when it loads.
            if (!command.IsToolCommand
                && command.Kind is ModelCommand.KindPull or ModelCommand.KindDelete or ModelCommand.KindWarm or ModelCommand.KindUnload)
            {
                await ReportModelsAsync(commandCts.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not run model command {CommandId}", command.CommandId);
        }
    }

    /// <summary>
    /// A tool job arrives on the same outbound connection every other hub → node instruction uses
    /// (phase-26 D1). No inbound port appears on a GPU box because a node grew a second kind of
    /// engine.
    /// </summary>
    private async Task RunToolJobAsync(ToolJob job, CancellationTokenSource jobCts)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            logger.LogWarning("Received tool job {JobId} while not connected to coordinator", job.JobId);
            return;
        }

        Interlocked.Increment(ref inFlight);

        try
        {

            // The capability and the model, never the payload and never an attachment: a tool
            // request may be a recording of somebody's voice (rule 7).
            logger.LogInformation(
                "Running {Capability} tool job {JobId} for model {Model}",
                job.Capability,
                job.JobId,
                job.Model);

            // Per-step progress goes up the same connection as everything else (phase 47, D2).
            // Fire-and-forget on purpose: a progress frame the hub never sees costs a client one
            // stale number, while awaiting it would put the coordinator's round trip inside the
            // worker's read loop and make a slow hub slow the GPU down.
            var progress = new Progress<ToolChunk>(chunk =>
            {
                if (activeConnection.State is not HubConnectionState.Connected)
                {
                    return;
                }

                _ = activeConnection.InvokeAsync("ToolJobProgress", chunk, CancellationToken.None)
                    .ContinueWith(
                        task => logger.LogDebug(task.Exception, "Could not report progress for tool job {JobId}", job.JobId),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
            });

            // Phase 53: when the job says its bytes are still coming, pull them down the same
            // connection. Null for every other job, so nothing about the pre-v3.21 path changes.
            var attachments = job.HasStreamedAttachments
                ? new Tools.HubAttachmentSource(activeConnection)
                : null;

            // Phase 120: the hub's model management is answered here, not by a tool runtime — it is the owner's
            // terms and the estimate, not work, so the owner's activity list does not show it as a network job.
            var result = management is not null && string.Equals(job.Capability, InferHub.Shared.Fit.ManagementJob.Capability, StringComparison.Ordinal)
                ? await management.RunAsync(job, jobCts.Token)
                : await toolExecutor.RunAsync(job, progress, attachments, jobCts.Token);

            if (activeConnection.State is HubConnectionState.Connected)
            {
                // CancellationToken.None, not jobCts.Token: a cancelled job still has a result the
                // hub is waiting for, and sending it on the job's own token means every cancel is
                // followed by the hub timing out on a job the node already finished.
                await activeConnection.InvokeAsync("ToolJobResult", result, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not return result for tool job {JobId}", job.JobId);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    private async Task RunStreamingToolJobAsync(ToolJob job, CancellationTokenSource jobCts)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            logger.LogWarning("Received streaming tool job {JobId} while not connected", job.JobId);
            return;
        }

        Interlocked.Increment(ref inFlight);

        try
        {
            logger.LogInformation(
                "Running streaming {Capability} tool job {JobId} for model {Model}",
                job.Capability,
                job.JobId,
                job.Model);

            // Uploaded as a client-to-server stream, exactly like StreamChunks — which is why the
            // hub method must not declare a CancellationToken parameter.
            await activeConnection.InvokeAsync(
                "StreamToolChunks",
                toolExecutor.StreamAsync(job, jobCts.Token),
                jobCts.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || jobCts.IsCancellationRequested)
        {
            logger.LogInformation("Streaming tool job {JobId} was canceled", job.JobId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stream result for tool job {JobId}", job.JobId);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    private void CancelJob(Guid jobId)
    {
        if (activeJobs.TryGetValue(jobId, out var jobCts))
        {
            logger.LogInformation("Canceling job {JobId} at coordinator request", jobId);

            try
            {
                jobCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The job finished between the lookup and the cancel; there is nothing left to stop.
            }
        }
    }

    private void OnAssignVectorReplica(VectorReplicaAssignment assignment)
    {
        try
        {
            replicaStore.Apply(assignment);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to apply replica assignment for '{Collection}'", assignment.Collection);
        }
    }

    private void OnApplyVectorOp(VectorReplicaOp op)
    {
        try
        {
            replicaStore.Apply(op);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to apply vector op for '{Collection}'", op.Collection);
        }
    }

    private void OnDropVectorReplica(string collection)
    {
        try
        {
            replicaStore.Drop(collection);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to drop replica '{Collection}'", collection);
        }
    }

    /// <summary>
    /// Phase 77. Fires whenever <see cref="RetrievalHost.Current"/> changes. Re-points the tailing
    /// subscription at whatever store is running now — a restart replaces the <c>LocalVectorStore</c>
    /// instance entirely, so a subscription kept on the old one would silently stop forwarding
    /// anything the moment a profile touched retrieval.
    /// </summary>
    private void OnCorpusChanged(RunningCorpus? corpus)
    {
        UnsubscribeFromTailedStore();

        if (corpus?.Store is not LocalVectorStore store || !retrieval.ReplicationEnabled)
        {
            return;
        }

        tailedStore = store;
        store.RecordUpserted += OnLocalRecordUpserted;
        store.RecordDeleted += OnLocalRecordDeleted;
        store.CollectionDropped += OnLocalCollectionDropped;
    }

    private void UnsubscribeFromTailedStore()
    {
        if (tailedStore is not { } store)
        {
            return;
        }

        store.RecordUpserted -= OnLocalRecordUpserted;
        store.RecordDeleted -= OnLocalRecordDeleted;
        store.CollectionDropped -= OnLocalCollectionDropped;
        tailedStore = null;
    }

    /// <summary>
    /// Forwards one write on a collection this node owns up to the hub, for relay to a standby if one
    /// is assigned. Fire-and-forget by design (D1's whole point: the hub is a pass-through, and this
    /// node's own store write already completed by the time this runs) — a lost relay message is
    /// caught the same way a lost hub-owned replica op is: the next full snapshot resync, here driven
    /// by an admin re-assigning the standby or this node reconnecting (<c>OnPrimaryReconnectedAsync</c>
    /// on the hub side).
    /// </summary>
    private void OnLocalRecordUpserted(string collection, VectorRecord record)
    {
        var op = new VectorReplicaOp(collection, "upsert", record.Id, record.Vector, record.Payload, record.Metadata, record.SeqNo, record.TimestampUtc);
        ForwardCorpusOpAsync(op);
    }

    private void OnLocalRecordDeleted(string collection, string id, long seq, DateTimeOffset ts)
    {
        var op = new VectorReplicaOp(collection, "delete", id, null, null, null, seq, ts);
        ForwardCorpusOpAsync(op);
    }

    private void ForwardCorpusOpAsync(VectorReplicaOp op)
    {
        _ = Task.Run(async () =>
        {
            var activeConnection = connection;

            if (activeConnection is not { State: HubConnectionState.Connected })
            {
                return;
            }

            try
            {
                await activeConnection.InvokeAsync("ReportCorpusReplicaOp", nodeId, op, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not forward a corpus op for '{Collection}' to the coordinator", op.Collection);
            }
        });
    }

    private void OnLocalCollectionDropped(string collection)
    {
        _ = Task.Run(async () =>
        {
            var activeConnection = connection;

            if (activeConnection is not { State: HubConnectionState.Connected })
            {
                return;
            }

            try
            {
                await activeConnection.InvokeAsync("ReportCorpusReplicaDropped", nodeId, collection, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not report the drop of '{Collection}' to the coordinator", collection);
            }
        });
    }

    /// <summary>The hub asked for a full snapshot of a collection this node owns — an initial standby assignment, or a re-derivation after a hub restart. Reuses <see cref="LocalVectorStore.SnapshotForReplica"/> verbatim, the same call the hub's own <c>ReplicationCoordinator</c> makes against its local store.</summary>
    private void OnRequestCorpusSnapshot(string collection)
    {
        _ = Task.Run(async () =>
        {
            var activeConnection = connection;

            if (activeConnection is not { State: HubConnectionState.Connected })
            {
                return;
            }

            if (retrieval.Current?.Store is not LocalVectorStore store)
            {
                return;
            }

            var snapshot = store.SnapshotForReplica(collection);

            if (snapshot is null)
            {
                logger.LogDebug("Coordinator asked for a snapshot of '{Collection}', which this node does not hold", collection);
                return;
            }

            var assignment = new VectorReplicaAssignment(snapshot.Collection, snapshot.Dimension, snapshot.Distance, snapshot.Records, snapshot.LastSeq);

            try
            {
                await activeConnection.InvokeAsync("PushCorpusReplicaSnapshot", nodeId, assignment, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not push the corpus snapshot for '{Collection}'", collection);
            }
        });
    }

    /// <summary>
    /// The hub asked this node — a standby — to take over a collection because its primary has been
    /// unreachable past the failover grace period. Moves the replica's on-disk directory into this
    /// node's own retrieval data directory; the actual corpus (re)start happens separately, when the
    /// hub follows up with a profile that names this collection (<c>NodeCorpusReplicator.OnPromotedAsync</c>)
    /// — the same profile-driven path an ordinary <c>.../collections/{c}/assign</c> already takes, so
    /// promotion cannot bring a collection up any way an admin's own assignment couldn't.
    /// </summary>
    private async Task OnPromoteCorpusReplicaAsync(string collection)
    {
        string? error = null;
        var success = false;

        try
        {
            var sourceDirectory = replicaStore.DetachForPromotion(collection);

            if (sourceDirectory is null)
            {
                error = "no replica held for this collection";
            }
            else
            {
                var target = Path.Combine(retrieval.DataDirectory, collection);

                if (Directory.Exists(target))
                {
                    error = $"a local directory already exists for '{collection}'; refusing to overwrite it";
                }
                else
                {
                    Directory.CreateDirectory(retrieval.DataDirectory);
                    Directory.Move(sourceDirectory, target);
                    success = true;
                    logger.LogWarning("Promoted: '{Collection}' moved from the replica store into this node's own corpus directory", collection);
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "Failed to promote replica '{Collection}'", collection);
        }

        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("PromotedCorpusReplica", nodeId, collection, success, error, lifetime.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not report the outcome of promoting '{Collection}' to the coordinator", collection);
        }
    }

    private async Task SendModelReportsAsync()
    {
        using var timer = new PeriodicTimer(coordinator.ModelRefreshInterval);

        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(lifetime.Token);
                await ReportModelsAsync(lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Model refresh failed");
            }
        }
    }

    private async Task ReportModelsAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        var listed = await backend.ListModelsAsync(cancellationToken);

        // Phase 69, v3.36.2, and the reason the release before it only half worked. **"Could not
        // ask" is not "has none."** Reporting an empty list here sends the coordinator a *failure*
        // dressed as a measurement, and it cannot be told from a box whose weights were deleted —
        // so the model left the registry and v3.36's `503` naming the backend reverted to the
        // `404 model not found` the phase exists to remove. Measured on the published image: the
        // 503 held for six seconds, and on defaults it would usually not appear at all, because a
        // refresh normally lands before the probe threshold is crossed.
        //
        // So the inventory is left exactly as the hub already has it, and the heartbeat — which
        // carries the health verdict within a probe or two — is what unroutes this node.
        //
        // Phase 156, found in 121's lab: until v3.117 "left alone" meant *no report at all*, and the report is also what
        // carries the tools' capabilities. A `:diffusion` node with no Ollama never listed once, so it never told the hub
        // it draws pictures. Now the report still goes out, with the list this connection last sent (what the hub already
        // has, at the time it was true) — or none, which is also what the hub already has — and the tools as they are now.
        IReadOnlyList<ModelInfo> models;
        DateTimeOffset refreshedAt;

        if (listed is null)
        {
            var last = lastListing is { } held && ReferenceEquals(held.Connection, activeConnection) ? held : default;
            models = last.Models ?? [];
            refreshedAt = last.Models is null ? DateTimeOffset.UtcNow : last.At;

            logger.LogWarning(
                "Could not list models from the {Backend} backend; repeating the last list this node reported ({ModelCount} models) rather than reporting zero, with the tools as they are now. The heartbeat carries this backend's health.",
                backend.Name,
                models.Count);
        }
        else
        {
            models = listed;
            refreshedAt = DateTimeOffset.UtcNow;
        }

        var served = ModelFilter.Apply(models, node.Models);

        // Phase 117: the owner's Node:Sharing:Models narrows what the network is told, and nothing else. A model kept
        // for this machine is not reported — so no hub routes to it, whatever its version — and the local API still
        // serves it. Capabilities below are built from this list, so a kept model is named under none of them.
        var filtered = sharing?.Shared(served) ?? served;

        if (activeConnection.State is not HubConnectionState.Connected)
        {
            return;
        }

        // Capabilities ride the model report rather than the registration (phase 40): this is
        // where the model list is refreshed, and at registration the node has not asked its
        // backend what it holds. Asking first would mean a node with a dead backend never
        // registers at all — the opposite of phase-36 D7, which exists so a broken box is
        // visible and unrouted rather than invisible.
        // Phase 41 folds the tool runtime's *live* list in here. A pool that gave up has emptied
        // its own, so the very next report unroutes this node for that capability — the phase-36
        // D7 mechanism reused rather than a health field invented.
        // Phase 43 narrows it once more, with what a coordinator profile switched off — which can
        // only ever be a superset of Node:Capabilities:Disabled, because the clamp that produced it
        // refuses to remove anything from that list.
        // Phase 67 adds the backend's own declaration to the inputs: an Anthropic-backed node says
        // chat and not embed, so the hub answers an embedding request with 40 D1's 503 rather than
        // routing it here for a 501.
        // Phase 74 narrows it a fourth way, per model rather than per kind: a profile that disabled
        // 'llama3:70b' on this box means the node still declares 'chat', just not with that name.
        var capabilities = BackendCapabilities.Declare(
            filtered,
            backend.Kinds,
            node.Capabilities,
            toolExecutor.ToolCapabilities,
            profiles.Effective.DisabledCapabilities,
            profiles.Effective.DisabledModels,
            backend as IModelKinds);
        // Re-declared on every report as well as at registration (phase-53 D5): a hub that learned
        // it once would keep believing it after an operator turned the key off and restarted.
        var report = new NodeModels(
            nodeId,
            filtered,
            refreshedAt,
            capabilities,
            toolOptions.SupportsStreamedAttachments,
            SupportsStreamedSpeech: true);
        await activeConnection.InvokeAsync("ReportModels", report, cancellationToken);

        if (listed is not null)
        {
            // The raw listing, so a profile or sharing change while the backend is down is still applied to it.
            lastListing = (activeConnection, listed, refreshedAt);
        }

        // The empty report is the point, not an accident: the coordinator replaces this node's
        // list wholesale, so reporting nothing is what stops it routing inference at a backend
        // that cannot serve it. Preserving the last known good list instead would turn a
        // node-local fault into client-visible timeouts. What was missing was the *reason* —
        // "no models" read exactly like "this box has nothing installed".
        if (filtered.Count == 0 && supervisor.Health is { } health and not BackendHealth.Healthy)
        {
            logger.LogWarning(
                "Reported 0 models: the local backend is {Health}. This node stays unrouted until it recovers, and will re-report the moment it does.",
                health);

            return;
        }

        logger.LogInformation(
            "Reported {ModelCount} of {DiscoveredCount} models from {BackendName} backend as {Capabilities}{Kept}",
            filtered.Count,
            models.Count,
            backend.Name,
            capabilities.Count == 0 ? "no capability" : string.Join(", ", capabilities.Select(c => c.Kind)),
            served.Count > filtered.Count ? $"; {served.Count - filtered.Count} kept for this machine (Node:Sharing:Models)" : "");

        // Phase 44, D6. The corpus report rides the model loop rather than getting a timer of its
        // own: it is the same "what is this node doing now" refresh, and a second schedule is a
        // second thing to reason about when the two disagree.
        await ReportCorpusStateAsync(cancellationToken);

        // Phase 45, same loop for the same reason. The capability declaration above already says
        // *what* this node will serve; this says which manifest is behind it and which one is not
        // running, which is the difference between "nothing happened" and a reason.
        await ReportToolStateAsync(cancellationToken);

        // Phase 95, the same loop again: which engines are running and which could be.
        await ReportBackendStateAsync(cancellationToken);

        // Phase 97: which catalogue models are loaded, pinned, idle.
        await ReportCatalogStateAsync(cancellationToken);

        // Phase 101: which version, and whether a newer one is waiting.
        await ReportUpdateStateAsync(cancellationToken);

        // Phase 102: the runtime limits and what each runtime uses now.
        await ReportLimitsStateAsync(cancellationToken);

        // Phase 106: how close this node's own cloud providers are to a limit.
        await ReportQuotaStateAsync(cancellationToken);
    }

    /// <summary>
    /// Tells the hub what each catalogue holds (phase 97; Strata's since 99). Sent only by a node with
    /// one. A hub older than the method (v3.62 for colibri, v3.64 for Strata) has no such method: a debug
    /// line and a node that carries on (40 D1).
    /// </summary>
    private async Task ReportCatalogStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (catalogs.Length == 0 || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        foreach (var (control, method) in catalogs)
        {
            try
            {
                await activeConnection.InvokeAsync(method, control.State(nodeId), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "This coordinator did not accept a {Engine} report", control.Name);
            }
        }
    }

    /// <summary>
    /// Tells the hub what each engine is doing (phase 95). Sent only by a node that runs several —
    /// a single-backend node has no engines block and sends nothing. A hub older than v3.60 has no
    /// such method: a debug line and a node that carries on (40 D1's mixed-fleet rule, again).
    /// </summary>
    private async Task ReportBackendStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (engines is null || activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportBackendState", engines.State(nodeId), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a backend report");
        }
    }

    /// <summary>
    /// Tells the hub which tools this node loaded, started, suspended or gave up on (phase 45).
    /// <b>The hub never asks</b>, for phase-44 D6's reason — this is a mailbox, not a query.
    /// </summary>
    /// <remarks>
    /// A hub older than v3.13 has no such method, and that is a debug line and a node that carries
    /// on: phase-40 D1's mixed-fleet rule, for the fourth time.
    /// </remarks>
    private async Task ReportToolStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        if (activeConnection is not { State: HubConnectionState.Connected })
        {
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportToolState", toolRuntime.State(nodeId), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a tool report");
        }
    }

    /// <summary>
    /// Tells the hub what this node's corpus is doing (phase 44, D6). <b>The hub never asks</b> — it
    /// would be a synchronous dependency on a box that may be asleep, and <c>/api/status</c> has to
    /// answer when the fleet does not.
    /// </summary>
    /// <remarks>
    /// A hub older than v3.12 has no such method, and that is a debug line and a node that carries on
    /// (phase-40 D1's mixed-fleet rule, for the third time).
    /// </remarks>
    private async Task ReportCorpusStateAsync(CancellationToken cancellationToken)
    {
        var activeConnection = connection;

        // Phase 114, D1: the hub never learns a private corpus exists — not its collections, not its counts.
        if (activeConnection is not { State: HubConnectionState.Connected } || retrieval.IsPrivate)
        {
            return;
        }

        NodeCorpusState state;

        try
        {
            state = await retrieval.StateAsync(nodeId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not read the corpus state to report it");
            return;
        }

        try
        {
            await activeConnection.InvokeAsync("ReportCorpusState", state, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "This coordinator did not accept a corpus report");
        }
    }

    private static Uri BuildHubUrl(string coordinatorUrl)
    {
        var baseUri = new Uri(coordinatorUrl, UriKind.Absolute);
        return new Uri(baseUri, "/hubs/node");
    }

    private static string GetVersion()
    {
        return typeof(CoordinatorConnection).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            ?? typeof(CoordinatorConnection).Assembly.GetName().Version?.ToString()
            ?? "unknown";
    }
}
