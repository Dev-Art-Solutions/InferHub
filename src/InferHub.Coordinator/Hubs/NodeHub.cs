using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Community;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace InferHub.Coordinator.Hubs;

public sealed class NodeHub(
    INodeRegistry registry,
    IDispatcher dispatcher,
    INodeConnectionTracker connections,
    NodeAuthFilter nodeAuth,
    IClusterMembership membership,
    IServiceProvider services,
    ILogger<NodeHub> logger) : Hub
{
    public override Task OnConnectedAsync()
    {
        if (!nodeAuth.IsAuthorized(Context))
        {
            Audit(AuditRecord.NodeRefused, nodeId: null, name: null);
            Context.Abort();
            throw new HubException("unauthorized node");
        }

        // A standby must not accumulate a fleet it cannot dispatch to (phase 32). Refusing the
        // handshake is what makes node failover work at all: the node's retry loop rotates to the
        // next configured endpoint instead of sitting on a hub that will never send it a job.
        if (!membership.IsActive)
        {
            logger.LogInformation(
                "Refusing node connection {ConnectionId}: this coordinator is a standby",
                Context.ConnectionId);

            // Deliberately no Context.Abort() here, unlike the auth refusal above: aborting
            // terminates the connection before SignalR can deliver the reason, so the node sees a
            // bare close and cannot tell "this hub is a standby, try the next one" from "this hub
            // is broken". Throwing alone fails the client's StartAsync with this message, which is
            // what makes rotation immediate instead of a retry-delay away.
            throw new HubException("coordinator is a standby");
        }

        if (NodeAuthFilter.IsGuest(Context))
        {
            var refusal = Door is { } door ? door.Enter(Context.ConnectionId) : "this coordinator takes no community nodes";

            if (refusal is not null)
            {
                logger.LogWarning("Refusing community node on connection {ConnectionId}: {Reason}", Context.ConnectionId, refusal);
                Audit(AuditRecord.NodeRefused, nodeId: null, name: null);
                throw new HubException(refusal);
            }

            CloseUnlessRegistered(Context.ConnectionId, CommunityDoor.RegisterWithin);
        }

        connections.Track(Context.ConnectionId, Context);
        return base.OnConnectedAsync();
    }

    public Task Register(NodeRegistration registration)
    {
        // Phase 127 D2: a certificate names one node; it cannot register as another.
        if (Context.Items.TryGetValue(NodeAuthFilter.CertifiedNodeKey, out var certified)
            && certified is string certifiedId
            && !string.Equals(certifiedId, registration.NodeId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Refusing registration on connection {ConnectionId}: its certificate is node {Certified}'s, and it registered as {Claimed}",
                Context.ConnectionId,
                certifiedId,
                registration.NodeId);
            Audit(AuditRecord.NodeRefused, registration.NodeId, registration.Name);
            Context.Abort();
            throw new HubException("this certificate belongs to another node");
        }

        if (NodeAuthFilter.IsGuest(Context))
        {
            // Phase 176 D2. The reason has to reach the machine's owner, so the connection is closed a moment after the answer.
            if (Door!.Admit(Context.ConnectionId, registration, out var kept, out var replaced) is { } refusal)
            {
                logger.LogWarning("Refusing community node {Name} on connection {ConnectionId}: {Reason}", registration.Name, Context.ConnectionId, refusal);
                Audit(AuditRecord.NodeRefused, registration.NodeId, registration.Name);
                CloseUnlessRegistered(Context.ConnectionId, TimeSpan.FromSeconds(2));
                throw new HubException(refusal);
            }

            registration = kept;

            if (replaced is not null)
            {
                connections.Abort(replaced);
            }
        }
        else if (registration.Community is { Guest: true } claimed)
        {
            registration = registration with { Community = claimed with { Guest = false } };
        }

        // Recognise any on-disk replicas the node reports BEFORE the registry fires its
        // Changed event, so the placement loop sees the existing holder and doesn't
        // schedule a full re-push for a replica the node already has on disk.
        var replication = services.GetService(typeof(ReplicationCoordinator)) as ReplicationCoordinator;

        // Phase 175 D2: a community node holds no replica this hub counts on or keeps up to date, whatever is left on its disk.
        if (registration.Community is null)
        {
            replication?.ApplyInventory(Context.ConnectionId, registration.Replicas);
        }

        // Phase 130 D4: a certified node's organisation is the one its certificate was issued for; its own word counts only
        // when it holds none.
        if (services.GetService(typeof(OrganisationPolicy)) is OrganisationPolicy { Enabled: true } organisations)
        {
            // Only a certificate THIS connection proved counts: a node on the shared secret that names a certified node's id
            // must not inherit that node's organisation.
            var proved = Context.Items.TryGetValue(NodeAuthFilter.CertifiedNodeKey, out var provedId)
                && provedId is string id
                && string.Equals(id, registration.NodeId, StringComparison.Ordinal);
            var (hasCertificate, recorded) = proved && services.GetService(typeof(NodeCertificateAuthority)) is NodeCertificateAuthority { Enabled: true } authority
                ? authority.OrganisationOf(registration.NodeId)
                : (false, null);
            registration = registration with
            {
                Organisation = hasCertificate ? recorded : (string.IsNullOrWhiteSpace(registration.Organisation) ? null : registration.Organisation.Trim().ToLowerInvariant())
            };
            organisations.RecordSource(registration.NodeId, hasCertificate ? "certificate" : "declared");
        }

        registry.Upsert(Context.ConnectionId, registration, DateTimeOffset.UtcNow);
        Audit(AuditRecord.NodeRegistered, registration.NodeId, registration.Name);

        logger.LogInformation(
            "Node {NodeId} ({NodeName}) registered on connection {ConnectionId}",
            registration.NodeId,
            registration.Name,
            Context.ConnectionId);

        // Phase 122: a sealed node downloads only through this hub; with the relay off, every pull it is sent will fail.
        if (registration.Sealed == true
            && services.GetService(typeof(Microsoft.Extensions.Options.IOptionsMonitor<RelayOptions>)) is Microsoft.Extensions.Options.IOptionsMonitor<RelayOptions> { CurrentValue.Enabled: false })
        {
            logger.LogWarning(
                "Node {NodeId} ({NodeName}) is sealed and this coordinator does not relay (Relay:Enabled=false): it can run what it has, and download nothing",
                registration.NodeId,
                registration.Name);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Phase 175: what the account this connection registered with has earned. Asked by the node, about itself only: the account is
    /// the registration's, never an argument.
    /// </summary>
    public InferHub.Shared.Community.CommunityStanding CommunityStanding()
    {
        var node = registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(n => n.ConnectionId == Context.ConnectionId);
        var account = InferHub.Shared.Community.AccountId.Normalize(node?.Community?.Account);

        if (account is null || services.GetService(typeof(PointsBook)) is not PointsBook { Enabled: true } book)
        {
            return new InferHub.Shared.Community.CommunityStanding(account, Earning: false, 0, 0);
        }

        var balance = book.BalanceOf(account);
        var bench = book.BenchOf(account);
        return new InferHub.Shared.Community.CommunityStanding(account, Earning: true, balance.MicroPoints, balance.PendingMicroPoints,
            balance.UncheckedMicroPoints, bench?.Until, bench?.Reason);
    }

    /// <summary>
    /// Phase 176 D5: a signed receipt for this connection's own account, with what the book has at the entry of the receipt the node
    /// holds (0: none). Null when there is nothing to sign, or the book is not kept in a file.
    /// </summary>
    public InferHub.Shared.Community.PointsReceipt? CommunityReceipt(long knownSeq)
    {
        var node = registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(n => n.ConnectionId == Context.ConnectionId);

        return InferHub.Shared.Community.AccountId.Normalize(node?.Community?.Account) is { } account
            && services.GetService(typeof(PointsBook)) is PointsBook { Enabled: true } book
            ? book.Receipt(account, knownSeq)
            : null;
    }

    /// <summary>
    /// A node asking what it should be doing (phase 43, D2). The pull direction: the hub does not
    /// track who has which revision, because whoever comes back asks the question again and the
    /// answer is the same document.
    /// </summary>
    /// <remarks>
    /// It returns a value, which is fine — the binder trap on <c>StreamChunks</c> is specific to
    /// client-to-server <em>streams</em>, and this is an ordinary invocation with a result.
    /// </remarks>
    public async Task<NodeProfileAssignment> RequestNodeProfile(string nodeId)
    {
        if (services.GetService(typeof(IProfileRegistry)) is not IProfileRegistry profiles)
        {
            return NodeProfileAssignment.None;
        }

        var node = registry.Snapshot(DateTimeOffset.UtcNow)
            .FirstOrDefault(n => string.Equals(n.ConnectionId, Context.ConnectionId, StringComparison.Ordinal));

        var assignment = profiles.MatchFor(nodeId, node?.Labels);

        if (assignment.IsConflict)
        {
            logger.LogWarning(
                "Node {NodeId} asked for its profile and matches {Count} of them ({Profiles}); sending none",
                nodeId,
                assignment.Conflicts!.Count,
                string.Join(", ", assignment.Conflicts!));
        }

        // Phase 44, D1. Ownership is recorded on the pull as well as on the push, so a hub that
        // restarted knows which names belong to which box the moment that box comes back — before
        // any replication pass could target one of them.
        if (services.GetService(typeof(CollectionOwnership)) is CollectionOwnership ownership)
        {
            if (!assignment.IsConflict && assignment.Profile?.Retrieval is { Enabled: true } retrieval)
            {
                ownership.Assign(nodeId, retrieval.Collections);
            }
            else
            {
                ownership.Release(nodeId);
            }
        }

        // Phase 77. A reconnecting primary re-derives its standby relay the same way ownership
        // re-derives itself above: in-memory relay wiring does not survive a hub restart (rule 4),
        // so asking again on every pull is the whole recovery story rather than a special case of it.
        if (services.GetService(typeof(NodeCorpusReplicator)) is NodeCorpusReplicator replicator)
        {
            await replicator.OnPrimaryReconnectedAsync(nodeId, Context.ConnectionId);
        }

        return assignment;
    }

    /// <summary>
    /// What a node says about the corpus it hosts (phase 44, D6). The hub records it and never asks
    /// for it: querying a node's corpus to build a status page would make <c>/api/status</c> a
    /// synchronous dependency on a box that may be asleep.
    /// </summary>
    public Task ReportCorpusState(NodeCorpusState state)
    {
        if (services.GetService(typeof(NodeCorpusRegistry)) is NodeCorpusRegistry corpora)
        {
            corpora.Report(state);
        }

        if (state is { Status: NodeCorpusState.Failed, Error: { Length: > 0 } error })
        {
            logger.LogWarning(
                "Node {NodeId} reports its corpus is not running: {Error}",
                state.NodeId,
                error);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What a node's tool runtime is doing (phase 45). Recorded, never asked for — the same mailbox
    /// as <see cref="ReportCorpusState"/>, and for the same reason.
    /// </summary>
    public Task ReportToolState(NodeToolState state)
    {
        if (services.GetService(typeof(NodeToolRegistry)) is NodeToolRegistry tools)
        {
            tools.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What a node's engines are doing (phase 95). Recorded, never asked for — the mailbox again. Only
    /// a node running <c>Backend:Engines</c> sends one.
    /// </summary>
    /// <summary>
    /// Phase 113: whether a node takes new jobs, as its owner set it — the mailbox again, and the hub holds it: the
    /// router skips a paused node as it skips an over-cap one. A node that said nothing is never read as paused.
    /// </summary>
    /// <summary>Phase 128: a sealed node's check that its machine reaches nothing outside, kept under the id it registered as.</summary>
    public Task ReportEgressState(NodeEgressState state)
    {
        if (services.GetService(typeof(NodeEgressRegistry)) is NodeEgressRegistry egress
            && registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(node => node.ConnectionId == Context.ConnectionId) is { } node)
        {
            egress.Report(node.NodeId, node.Name, state);
        }

        return Task.CompletedTask;
    }

    public Task ReportSharingState(NodeSharingState state)
    {
        registry.RecordSharing(Context.ConnectionId, state);
        return Task.CompletedTask;
    }

    public Task ReportBackendState(NodeBackendState state)
    {
        if (services.GetService(typeof(NodeBackendRegistry)) is NodeBackendRegistry backends)
        {
            backends.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What a node's colibri catalogue holds (phase 97): which models are loaded, pinned, idle. The
    /// mailbox again; only a node with a catalogue sends one.
    /// </summary>
    public Task ReportColibriState(NodeCatalogState state)
    {
        if (services.GetService(typeof(NodeColibriRegistry)) is NodeColibriRegistry colibri)
        {
            colibri.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What a node's Strata catalogue holds (phase 99): the same mailbox as colibri's, plus what the
    /// node could install from Hugging Face. Only a node serving a Strata install sends one.
    /// </summary>
    public Task ReportStrataState(NodeCatalogState state)
    {
        if (services.GetService(typeof(NodeStrataRegistry)) is NodeStrataRegistry strata)
        {
            strata.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What a node said about its version and the newest release it could move to (phase 101). The
    /// mailbox again; a node before v3.66 sends none.
    /// </summary>
    public Task ReportLimitsState(NodeLimitsState state)
    {
        // Phase 102: the node's runtime limits and what each runtime uses. The mailbox once more.
        if (services.GetService(typeof(NodeLimitsRegistry)) is NodeLimitsRegistry limits)
        {
            limits.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>What a node offers groups and whether its worker runs (phase 134). The mailbox again; a node before v3.94 sends none.</summary>
    public Task ReportShardState(InferHub.Shared.Fit.NodeShardState state)
    {
        // Filed under the caller's own node, as egress is (128): a group plan in 136 trusts this row, so a node cannot
        // offer on another's behalf.
        if (services.GetService(typeof(NodeShardRegistry)) is NodeShardRegistry shards
            && registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(node => node.ConnectionId == Context.ConnectionId) is { } node)
        {
            shards.Report(state with { NodeId = node.NodeId }, Context.GetHttpContext()?.Connection.RemoteIpAddress);

            // Phase 135: a worker that came up, a tunnel that opened, may change who can reach whom.
            return services.GetService(typeof(ShardPeerPublisher)) is ShardPeerPublisher publisher
                ? publisher.PublishAsync(Context.ConnectionAborted)
                : Task.CompletedTask;
        }

        return Task.CompletedTask;
    }

    /// <summary>What a node said about its own cloud providers' limits (phase 106). The mailbox again; a node before v3.70 sends none.</summary>
    public Task ReportQuotaState(InferHub.Shared.Quota.NodeQuotaState state)
    {
        if (services.GetService(typeof(NodeQuotaRegistry)) is NodeQuotaRegistry quotas)
        {
            quotas.Report(state);
        }

        return Task.CompletedTask;
    }

    public Task ReportUpdateState(NodeUpdateState state)
    {
        if (services.GetService(typeof(NodeUpdateRegistry)) is NodeUpdateRegistry updates)
        {
            updates.Report(state);
        }

        return Task.CompletedTask;
    }

    /// <summary>What a node did with its profile, including everything it refused and why (D6).</summary>
    public Task ReportProfileState(NodeProfileState state)
    {
        if (services.GetService(typeof(IProfileRegistry)) is IProfileRegistry profiles)
        {
            profiles.ReportState(state);
        }

        // The clamped concurrency cap lands on the registry entry, so lowering a node's cap does not
        // need it to re-register — the router reads the effective number on the next dispatch.
        registry.SetEffectiveConcurrency(Context.ConnectionId, state.MaxConcurrency);

        if (state.Refusals.Count > 0
            && services.GetService(typeof(IAuditLog)) is IAuditLog audit)
        {
            // The audit log is the per-node last-admin-action store, and a profile application is
            // exactly that category (D5) — unlike phase-22 D5's cloud-burst events, which were kept
            // out of it precisely because they were not per-node admin actions.
            audit.Record(
                state.NodeId,
                $"profile.refused:{state.ProfileName}@{state.Revision} ({state.Refusals.Count})",
                "node",
                state.AtUtc);
        }

        logger.LogInformation(
            "Node {NodeId} reports profile '{Profile}' revision {Revision}: {Status}, {Applied} applied, {Refused} refused, {Pending} pending",
            state.NodeId,
            state.ProfileName ?? "(none)",
            state.Revision,
            state.Status(),
            state.Applied.Count,
            state.Refusals.Count,
            state.Pending.Count);

        return Task.CompletedTask;
    }

    /// <summary>
    /// A primary's full snapshot of a node-owned collection, sent in response to
    /// <c>RequestCorpusSnapshot</c> (phase 77). Relayed to the assigned standby, never stored here —
    /// see <see cref="NodeCorpusReplicator"/>'s own remarks on why.
    /// </summary>
    public Task PushCorpusReplicaSnapshot(string nodeId, InferHub.Shared.Vector.Replication.VectorReplicaAssignment snapshot)
    {
        if (services.GetService(typeof(NodeCorpusReplicator)) is NodeCorpusReplicator replicator)
        {
            return replicator.HandleSnapshotAsync(nodeId, snapshot);
        }

        return Task.CompletedTask;
    }

    /// <summary>One live write on a node-owned collection with a standby assigned (phase 77). Relayed, not stored.</summary>
    public Task ReportCorpusReplicaOp(string nodeId, InferHub.Shared.Vector.Replication.VectorReplicaOp op)
    {
        if (services.GetService(typeof(NodeCorpusReplicator)) is NodeCorpusReplicator replicator)
        {
            return replicator.HandleOpAsync(nodeId, op);
        }

        return Task.CompletedTask;
    }

    /// <summary>A node-owned collection with a standby was dropped on its primary (phase 77).</summary>
    public Task ReportCorpusReplicaDropped(string nodeId, string collection)
    {
        if (services.GetService(typeof(NodeCorpusReplicator)) is NodeCorpusReplicator replicator)
        {
            return replicator.HandleDropAsync(nodeId, collection);
        }

        return Task.CompletedTask;
    }

    /// <summary>A standby reports the outcome of a promotion <see cref="NodeCorpusReplicator.PromoteAsync"/> asked it to attempt (phase 77).</summary>
    public Task PromotedCorpusReplica(string nodeId, string collection, bool success, string? error)
    {
        if (services.GetService(typeof(NodeCorpusReplicator)) is NodeCorpusReplicator replicator)
        {
            return replicator.OnPromotedAsync(nodeId, collection, success, error, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public Task Heartbeat(Heartbeat heartbeat)
    {
        if (!registry.Touch(Context.ConnectionId, heartbeat, DateTimeOffset.UtcNow))
        {
            logger.LogWarning(
                "Heartbeat received for unknown connection {ConnectionId} from node {NodeId}",
                Context.ConnectionId,
                heartbeat.NodeId);
        }

        return Task.CompletedTask;
    }

    public Task ReportModels(NodeModels models)
    {
        if (NodeAuthFilter.IsGuest(Context))
        {
            models = Door!.Trim(models);
        }

        if (!registry.ReportModels(Context.ConnectionId, models, DateTimeOffset.UtcNow))
        {
            logger.LogWarning(
                "Model report received for unknown connection {ConnectionId} from node {NodeId}",
                Context.ConnectionId,
                models.NodeId);

            return Task.CompletedTask;
        }

        logger.LogInformation(
            "Node {NodeId} reported {ModelCount} models on connection {ConnectionId}",
            models.NodeId,
            models.Models.Count,
            Context.ConnectionId);

        return Task.CompletedTask;
    }

    /// <summary>Phase 150: a node reports on a job somebody follows — a stage and a count, never the text.</summary>
    public Task ReportJobProgress(InferenceJobProgress progress)
    {
        dispatcher.ReportProgress(Context.ConnectionId, progress);
        return Task.CompletedTask;
    }

    public Task JobResult(InferenceResult result)
    {
        if (!dispatcher.Complete(result))
        {
            logger.LogWarning(
                "Node connection {ConnectionId} returned result for unknown job {JobId}",
                Context.ConnectionId,
                result.JobId);
        }

        return Task.CompletedTask;
    }

    // Do NOT add a CancellationToken parameter here. SignalR only treats a CancellationToken
    // as a synthetic (server-supplied) argument on methods that *return* a stream. This one
    // returns Task — it is a client-to-server upload — so the token would be counted as a
    // real argument the caller must send, and every invocation would die in the binder with
    // "Invocation provides 0 argument(s) but target expects 1", leaving the stream unbound
    // and the client hanging. Context.ConnectionAborted is the right token regardless.
    public async Task StreamChunks(IAsyncEnumerable<InferenceChunk> chunks)
    {
        // The node owns token production, so it uploads chunks to the hub as a
        // client-to-server stream; the dispatcher exposes them through a per-job channel.
        await foreach (var chunk in chunks.WithCancellation(Context.ConnectionAborted))
        {
            if (!dispatcher.WriteChunk(chunk))
            {
                logger.LogWarning(
                    "Node connection {ConnectionId} streamed chunk for unknown job {JobId}",
                    Context.ConnectionId,
                    chunk.JobId);
            }
        }
    }

    public Task ToolJobResult(ToolResult result)
    {
        var tools = services.GetService(typeof(IToolDispatcher)) as IToolDispatcher;

        if (tools?.CompleteTool(result) is not true)
        {
            logger.LogWarning(
                "Node connection {ConnectionId} returned result for unknown tool job {JobId}",
                Context.ConnectionId,
                result.JobId);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// One progress frame for a tool job that is <em>not</em> streaming (phase 47, D2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// An ordinary invocation carrying a <see cref="ToolChunk"/>, not a stream — so the binder trap
    /// that has bitten <c>StreamChunks</c>, <c>StreamToolChunks</c> and
    /// <c>StreamModelCommandProgress</c> does not apply, and this method deliberately declares no
    /// <c>CancellationToken</c> either, because the next reader should not have to work out which
    /// of those two rules they are looking at.
    /// </para>
    /// <para>
    /// It is not a new transport: it is the connection the node already opened, carrying the
    /// contract the tool runtime already had. What it is <b>not</b> is <c>/api/admin/stream</c> —
    /// image progress is client-facing, and an admin channel carrying tenants' job ids is an
    /// authorization mistake waiting for somebody to notice.
    /// </para>
    /// </remarks>
    public Task ToolJobProgress(ToolChunk chunk)
    {
        var tools = services.GetService(typeof(IToolDispatcher)) as IToolDispatcher;

        // Deliberately quiet when nobody is listening: a job whose watcher has gone away, or one
        // that finished a beat before its last progress frame arrived, is the ordinary case.
        tools?.WriteToolChunk(chunk);
        return Task.CompletedTask;
    }

    // Node → hub upload of tool chunks (phase 41). The THIRD method to hit the binder trap, so it
    // is written out once more rather than left to the reader: this must NOT declare a
    // CancellationToken parameter — see StreamChunks above. Use Context.ConnectionAborted.
    public async Task StreamToolChunks(IAsyncEnumerable<ToolChunk> chunks)
    {
        var tools = services.GetService(typeof(IToolDispatcher)) as IToolDispatcher;

        await foreach (var chunk in chunks.WithCancellation(Context.ConnectionAborted))
        {
            if (tools?.WriteToolChunk(chunk) is not true)
            {
                logger.LogWarning(
                    "Node connection {ConnectionId} streamed a chunk for unknown tool job {JobId}",
                    Context.ConnectionId,
                    chunk.JobId);
            }
        }
    }

    /// <summary>
    /// The bytes of a job the node was told carries a streamed attachment (phase 53, D1). The node
    /// invokes this and writes what comes back straight into its scratch directory; the hub reads
    /// them off the client's live request body one window at a time and never holds the body.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is a server-to-client stream, and it is the first hub method here where a
    /// <c>CancellationToken</c> parameter is correct.</b> The binder trap written out three times
    /// above applies to client-to-server streams — methods that return <c>Task</c> and take an
    /// <c>IAsyncEnumerable</c> argument — where SignalR counts a token as a real argument the caller
    /// never sends. A method that <em>returns</em> a stream is the shape SignalR supplies the token
    /// for synthetically, so this one is bound correctly and the token really does fire when the
    /// node walks away. Do not delete it on the strength of the other three comments.
    /// </para>
    /// <para>
    /// The node pulls rather than the hub pushing, so phase-26 D1 is untouched: the stream is
    /// established by the node's own invocation on the connection it opened, exactly as
    /// <c>RequestNodeProfile</c> is, and the hub still never dials a node.
    /// </para>
    /// </remarks>
    public IAsyncEnumerable<AttachmentChunk> StreamAttachments(Guid jobId, CancellationToken cancellationToken)
    {
        if (services.GetService(typeof(IToolDispatcher)) is not IToolDispatcher tools)
        {
            return AsyncEnumerable.Empty<AttachmentChunk>();
        }

        return tools.ReadUploadAsync(jobId, cancellationToken);
    }

    // Node → hub upload of model-command progress (phase 26). Like StreamChunks this is a
    // client-to-server stream, so it must NOT declare a CancellationToken parameter — see the
    // StreamChunks comment above for why. Use Context.ConnectionAborted instead.
    public async Task StreamModelCommandProgress(IAsyncEnumerable<ModelCommandProgress> frames)
    {
        var commands = services.GetService(typeof(ModelCommandCoordinator)) as ModelCommandCoordinator;

        await foreach (var frame in frames.WithCancellation(Context.ConnectionAborted))
        {
            commands?.ReportProgress(frame);
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Forget(Context.ConnectionId);
        Door?.Leave(Context.ConnectionId);

        // Phase 125: who is leaving has to be asked before the registry forgets the connection.
        var leaving = Trail is not null
            ? registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(node => node.ConnectionId == Context.ConnectionId)
            : null;

        if (registry.Remove(Context.ConnectionId))
        {
            logger.LogInformation("Node connection {ConnectionId} disconnected", Context.ConnectionId);

            if (leaving is not null)
            {
                Audit(AuditRecord.NodeDisconnected, leaving.NodeId, leaving.Name);
            }
        }

        dispatcher.FailForConnection(Context.ConnectionId, exception);

        // Phase 135 D1: a node gone (a revoke aborts it — 127 D5) is nobody's peer any more; the others' doors close now.
        if (services.GetService(typeof(ShardPeerPublisher)) is ShardPeerPublisher publisher)
        {
            try
            {
                await publisher.PublishAsync();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not republish shard peers after a disconnect");
            }
        }

        // Deliberately do NOT forget affinity here (phase 30). A disconnect is often a reconnect in
        // progress: the node comes back with a *new* connection id but the same stable node id, and
        // its warm conversations must survive that. Affinity now keys on the node id, so a hint for a
        // momentarily-absent node is a clean miss until the node returns or the sliding window lapses.
        await base.OnDisconnectedAsync(exception);
    }

    private CommunityDoor? Door => services.GetService(typeof(CommunityDoor)) as CommunityDoor;

    private void CloseUnlessRegistered(string connectionId, TimeSpan after)
    {
        // Not `this`: a hub object lives for one call, and both of these for the process.
        var (door, open) = (Door, connections);
        _ = Task.Delay(after).ContinueWith(
            _ =>
            {
                if (door?.IsWaitingToRegister(connectionId) == true)
                {
                    open.Abort(connectionId);
                }
            },
            TaskScheduler.Default);
    }

    // Phase 125. Resolved, not injected, like every optional service here: a fixture that predates the trail keeps working.
    private AuditTrail? Trail => services.GetService(typeof(AuditTrail)) is AuditTrail { Enabled: true } trail ? trail : null;

    /// <summary>The fleet's door on the trail (125 D6): who came in, who was turned away, who left — by node id, from where.</summary>
    private void Audit(string @event, string? nodeId, string? name)
    {
        if (Trail is not { } trail)
        {
            return;
        }

        trail.Write(new AuditRecord(
            trail.Now,
            @event,
            @event == AuditRecord.NodeRefused ? "-" : "node",
            Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString(),
            Id: Context.ConnectionId,
            Node: nodeId,
            NodeName: name));
    }
}
