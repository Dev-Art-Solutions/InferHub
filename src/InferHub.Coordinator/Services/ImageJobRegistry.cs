using System.Collections.Concurrent;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

/// <summary>
/// The hub's async image-job surface (phase 47): a bounded queue, one dispatch per capable
/// node, per-step progress, cooperative cancel, and results that live in memory for five minutes.
/// </summary>
/// <remarks>
/// <para>
/// The <em>store</em> — what a job is, when its bytes go away — is
/// <see cref="ImageJobStore"/> in <c>InferHub.Shared</c>, because solo mode serves the same five
/// routes and two answers to "when do the bytes go away" is one answer too many. What lives here is
/// everything that needs a fleet: routing, dispatch, metering and the ledger.
/// </para>
/// <para>
/// <b>The queue is in order of arrival, and it is not clever</b> (D5). Shortest-job-first would let a stream of
/// four-step requests starve a fifty-step one indefinitely, and the starvation would be invisible;
/// fair-share-by-client needs a notion of tenant weight phase 25's client model does not have. Two things
/// changed in phase 186: a job that no free node can take no longer stops the ones behind it, and with
/// <c>Priority:Enabled</c> a higher class goes first. A node still runs one media job at a time.
/// </para>
/// <para>
/// <b>A running job is never retried</b> (D7). Phase-21 D3's pre-stream failover retries a request
/// that has not produced output, and an image job that died at step 22 has produced none — so it is
/// <em>technically</em> retryable, and retrying it would silently double the GPU-minutes and the
/// ledger units for one request. It fails with <c>node_lost</c> and the client decides. A job still
/// <c>queued</c> when its node disappears has spent nothing and is simply routed again on the next
/// pass.
/// </para>
/// </remarks>
public sealed class ImageJobRegistry
{
    private readonly ImageJobStore store;
    private readonly IRouter router;
    private readonly INodeRegistry nodes;
    private readonly IToolDispatcher tools;
    private readonly UsageMeter usage;
    private readonly Metrics metrics;
    private readonly ILogger<ImageJobRegistry> logger;
    private readonly MediaProviders? media;

    private readonly ConcurrentDictionary<Guid, PendingImageJob> pending = new();

    /// <summary>Node ids currently running an image job. The "exactly one of" the queue is fair about.</summary>
    private readonly ConcurrentDictionary<string, Guid> busyNodes = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim pump = new(1, 1);

    /// <summary>Counts what asked for a pump, so one asked for during a pump is not lost (186 D2).</summary>
    private int asked;

    /// <summary>Phase 186. Null while <c>Priority:Enabled</c> is off: every job is then one class.</summary>
    private readonly PriorityGate? priority;

    /// <summary>Phase 190. <c>Images:Video:Segments</c>; off, no clip is ever planned.</summary>
    private readonly VideoSegmentOptions segments;

    public ImageJobRegistry(
        IOptions<ImageEdgeOptions> options,
        IRouter router,
        INodeRegistry nodes,
        IToolDispatcher tools,
        UsageMeter usage,
        Metrics metrics,
        IImageJobArchive archive,
        ILogger<ImageJobRegistry> logger,
        MediaProviders? media = null,
        PriorityGate? priority = null,
        IOptions<VideoSegmentOptions>? segments = null)
    {
        this.priority = priority is { Enabled: true } ? priority : null;
        this.segments = segments?.Value ?? new VideoSegmentOptions();

        // Phase 56. The archive is `NoImageJobArchive` unless Images:Jobs:Persistence=file, in which
        // case constructing the store is also what reads the last run's jobs back — see
        // ImageJobStore.Restore for why the window is applied there rather than by the sweeper.
        store = new ImageJobStore(
            options.Value.Jobs,
            archive: archive,
            maxOvertaken: this.priority is { } gate ? TimeSpan.FromSeconds(gate.Options.MediaMaxOvertakenSeconds) : null);
        this.router = router;
        this.nodes = nodes;
        this.tools = tools;
        this.usage = usage;
        this.metrics = metrics;
        this.logger = logger;
        this.media = media;
    }

    public ImageJobStore Store => store;

    /// <summary>
    /// Accepts a job, or refuses because the queue is full. The refusal is a <c>503</c> +
    /// <c>Retry-After</c> at the edge — the same status and header as every other limit here.
    /// </summary>
    /// <param name="priorityClass">Phase 186: the class the edge resolved (126 D2). Ignored while priorities are off.</param>
    public ImageJobRecord? TrySubmit(
        ResolvedClient client,
        IImageRequest request,
        IDisposable? admissionLease,
        string? priorityClass = null)
    {
        var id = Guid.NewGuid();

        var waitsAs = priority is null ? null : PriorityClasses.Normalize(priorityClass);

        if (!store.TryCreate(id, client.Id, request, out var record, PriorityClasses.Rank(waitsAs), waitsAs))
        {
            admissionLease?.Dispose();
            return null;
        }

        pending[id] = new PendingImageJob(client, request, admissionLease, new CancellationTokenSource(), OrganisationScope.Current)
        {
            Clip = Segmentable(request)
        };

        // The capability, the model, the count and the client — never the prompt, and never
        // anything about an uploaded picture. A prompt is content in exactly the sense rule 7
        // means: it is what somebody wanted, and the picture is the answer.
        logger.LogInformation(
            "Accepted {Capability} job {JobId} ({Model}, n={Count}) for client {ClientId}",
            request.Capability,
            id,
            request.Model,
            request.Count,
            client.Id);

        Pump();
        return record;
    }

    /// <summary>
    /// Phase 190 D1: a restyle or an inpaint of the whole clip, with segments on. An explicit <c>seconds</c> edits the start of
    /// a clip and an extension is a chain, so neither is cut. One seed for every segment: the caller's, or one drawn here.
    /// </summary>
    /// <remarks>Phase 191 D6: a lip sync is always planned with segments on — every frame is its own, so it cuts with no overlap.</remarks>
    private SegmentedClip? Segmentable(IImageRequest request) =>
        segments.Enabled
        && request is ISegmentableClip clip
        && clip is VideoEditRequest { Operation: VideoEditOperations.Restyle or VideoEditOperations.Inpaint, AskedSeconds: null } or LipSyncRequest
            ? new SegmentedClip(clip, clip.Seed ?? Random.Shared.NextInt64(0, int.MaxValue), segments.MaxSegments, segments.MaxAttempts)
            : null;

    public ImageJobRecord? Find(Guid id, string clientId) => store.Find(id, clientId);

    public int? QueuePosition(Guid id) => store.QueuePosition(id);

    public ImageJobImage? TryTakeContent(Guid id, string clientId, int index) =>
        store.TryTakeContent(id, clientId, index);

    /// <summary>
    /// Asks for a cancel. Best effort, and the API says so: a job cancelled at step 27 of 28 may
    /// still succeed, and a client that gets <c>succeeded</c> after asking gets its image.
    /// </summary>
    public bool Cancel(Guid id, string clientId)
    {
        var record = store.Find(id, clientId);

        if (record is null || record.IsTerminal)
        {
            return false;
        }

        if (record.State == ImageJobStates.Queued)
        {
            // Nothing was ever spent, so there is nothing to be best-effort about.
            Finish(id, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, "the job was cancelled before it started");
            Pump();
            return true;
        }

        store.TryTransition(id, ImageJobStates.Cancelling, ImageJobReasons.Cancelled);

        if (pending.TryGetValue(id, out var job))
        {
            // Phase 190: a clip between its pieces has nothing running to answer the cancel, so it ends here.
            if (job.Clip is { HasRunning: false } idle)
            {
                EndClip(id, job, idle, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, "the job was cancelled");
                Pump();
                return true;
            }

            // This reaches the node as `CancelJob` on the connection it already opened, and the
            // node turns it into a cooperative `cancel` frame rather than a kill (D3).
            job.Cancellation.Cancel();
        }

        return true;
    }

    /// <remarks>
    /// A node going away needs no hook here: <c>NodeHub.OnDisconnectedAsync</c> already calls
    /// <c>Dispatcher.FailForConnection</c>, which faults the pending dispatch with a
    /// <see cref="NodeDisconnectedException"/> — and that lands in <see cref="RunAsync"/>, where the
    /// job is failed with <c>node_lost</c> and, deliberately, not retried. One path, and it is the
    /// path a real disconnect takes.
    /// </remarks>
    private static string NodeLostMessage(string nodeId) =>
        $"node '{nodeId}' disappeared while this job was running; it was not retried, because a retry " +
        "would spend the GPU minutes and the ledger units twice for one request";

    /// <summary>Retention and the byte ceiling, driven by <see cref="ImageJobSweeper"/>.</summary>
    public void Sweep()
    {
        foreach (var record in store.Sweep())
        {
            pending.TryRemove(record.Id, out var job);
            job?.Dispose();
        }

        // 186 D2: a node that joined, came back or was uncordoned raises nothing here, and a job may be waiting for exactly it.
        // 190 D5: so may a running clip's segment, sent again after its node was lost — the clip is not queued, its piece is.
        if (store.Queued().Count > 0 || pending.Values.Any(job => job.Clip is { Ended: false } clip && clip.Waiting().Count > 0))
        {
            Pump();
        }
    }

    // ---- the pump ------------------------------------------------------------------------------

    /// <summary>
    /// Takes the queue in order and starts what it can. Called on every event that could change the
    /// answer — a submission, a completion, a cancel, a node loss — so a freed GPU is used in
    /// milliseconds; and by the sweeper, for a node that joined or came back, which is no event here.
    /// </summary>
    private void Pump()
    {
        Interlocked.Increment(ref asked);
        _ = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        int seen;

        do
        {
            if (!await pump.WaitAsync(TimeSpan.Zero))
            {
                // Somebody is already pumping. They see that they were asked again once they let go (186 D2).
                return;
            }

            try
            {
                seen = Volatile.Read(ref asked);
                Pass();
            }
            finally
            {
                pump.Release();
            }
        }
        while (Volatile.Read(ref asked) != seen);
    }

    /// <summary>
    /// One walk down the line (186 D1). A job no free node can take is stepped over: whatever starts behind it runs on a node
    /// that could not have taken it, so nothing it was waiting for is taken from it.
    /// </summary>
    private void Pass()
    {
        // Fixed at the start of the walk. A node freed while it runs belongs to the next walk, which begins at the head again —
        // otherwise a job further down could take the very node an earlier one had just been told was busy.
        var taken = new HashSet<string>(busyNodes.Keys, StringComparer.Ordinal);

        foreach (var (record, job, piece) in Line())
        {
            // Phase 130: the job is routed in its submitter's organisation, not in whichever flow pumps the queue.
            using var organisation = OrganisationScope.Enter(job.Organisation);

            if (job.Clip is { } clip)
            {
                PlacePiece(record, job, clip, piece!, taken);
                continue;
            }

            // Phase 104 D7: a provider takes the job when its policy says so — and under the
            // default `no-node` only when no node declares the pair at all, so a busy fleet is
            // waited for rather than quietly billed to a vendor.
            if (media?.Choose(
                    job.Request.Capability,
                    record.Model,
                    nodeAvailable: nodes.FindNodesWithModel(record.Model, job.Request.Capability).Count > 0) is { } cloud)
            {
                if (store.TryTransition(record.Id, ImageJobStates.Running, nodeId: cloud.ServedBy))
                {
                    job.Started();
                    _ = RunAsync(record.Id, null, cloud, job);
                }

                continue;
            }

            var node = media?.NodesAllowed(job.Request.Capability, record.Model) == false
                ? null
                : router.Route(record.Model, capability: job.Request.Capability, excludeNodeIds: taken);

            if (node is null)
            {
                job.Held(priority, record);
                continue;
            }

            if (!store.TryTransition(record.Id, ImageJobStates.Running, nodeId: node.NodeId))
            {
                continue;
            }

            // One media job per node, whatever its kind (50 D1): an edit and a generation starting together on one box would be
            // two pipelines' worth of VRAM.
            taken.Add(node.NodeId);
            busyNodes[node.NodeId] = record.Id;
            job.Started();
            _ = RunAsync(record.Id, node, null, job);
        }
    }

    /// <summary>
    /// The walk's order (186 D1, 190 D6): the queued jobs as the store lines them up, and the waiting pieces of every running
    /// clip in their clip's place — by class, then by arrival, a job overtaken for too long before every class. With no clip
    /// running this is <see cref="ImageJobStore.Queued"/> unchanged.
    /// </summary>
    private IEnumerable<(ImageJobRecord Record, PendingImageJob Job, SegmentedClip.Piece? Piece)> Line()
    {
        var line = new List<(ImageJobRecord Record, PendingImageJob Job, SegmentedClip.Piece? Piece)>();

        foreach (var record in store.Queued())
        {
            if (!pending.TryGetValue(record.Id, out var job))
            {
                continue;
            }

            if (job.Clip is { } clip)
            {
                // A queued clip has one waiting piece, its plan.
                if (clip.Waiting() is [var plan, ..])
                {
                    line.Add((record, job, plan));
                }

                continue;
            }

            line.Add((record, job, null));
        }

        var running = pending
            .Where(entry => entry.Value.Clip is not null && store.Peek(entry.Key) is { State: ImageJobStates.Running })
            .SelectMany(entry => entry.Value.Clip!.Waiting().Select(piece => (Record: store.Peek(entry.Key)!, Job: entry.Value, Piece: (SegmentedClip.Piece?)piece)))
            .ToList();

        if (running.Count == 0)
        {
            return line;
        }

        var now = DateTimeOffset.UtcNow;
        var overtaken = priority is { } gate ? TimeSpan.FromSeconds(gate.Options.MediaMaxOvertakenSeconds) : (TimeSpan?)null;

        // OrderBy is stable: inside one class and one arrival time, the store's order and the segments' index order hold.
        return line
            .Concat(running)
            .OrderByDescending(entry => overtaken is { } limit && now - entry.Record.CreatedAt >= limit
                ? int.MaxValue
                : PriorityClasses.Rank(entry.Record.Priority))
            .ThenBy(entry => entry.Record.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Places one piece of a clip (phase 190): on any node that has the model, one media job per node as ever. A clip is
    /// never sent to a cloud provider: no vendor takes a window of a clip and a start frame.
    /// </summary>
    private void PlacePiece(ImageJobRecord record, PendingImageJob job, SegmentedClip clip, SegmentedClip.Piece piece, HashSet<string> taken)
    {
        var node = media?.NodesAllowed(job.Request.Capability, record.Model) == false
            ? null
            : router.Route(record.Model, capability: job.Request.Capability, excludeNodeIds: taken);

        if (node is null)
        {
            if (record.State == ImageJobStates.Queued)
            {
                job.Held(priority, record);
            }

            return;
        }

        if (record.State == ImageJobStates.Queued && !store.TryTransition(record.Id, ImageJobStates.Running, nodeId: node.NodeId))
        {
            return;
        }

        if (!clip.Start(piece, node.NodeId))
        {
            return;
        }

        taken.Add(node.NodeId);
        busyNodes[node.NodeId] = record.Id;
        job.Started();
        _ = RunPieceAsync(record.Id, node, job, clip, piece);
    }

    /// <summary>
    /// One piece on one node (phase 190). A lost node sends it again while it has attempts left (D5); a worker's refusal,
    /// a cancel or an error ends the clip, and the segments still running are asked to stop.
    /// </summary>
    private async Task RunPieceAsync(Guid id, RoutableNode node, PendingImageJob job, SegmentedClip clip, SegmentedClip.Piece piece)
    {
        var toolJob = clip.ToolJobFor(piece, Guid.NewGuid());

        var progress = new Progress<ToolChunk>(chunk =>
        {
            if (!ImageProgress.TryRead(chunk.Payload, out var step, out var totalSteps))
            {
                return;
            }

            if (piece.Kind == SegmentedClip.PieceKind.Whole)
            {
                store.ReportProgress(id, step, totalSteps);
            }
            else if (clip.Progress(piece, step, totalSteps) is { } sum)
            {
                store.ReportProgress(id, sum.Step, sum.Total);
            }
        });

        try
        {
            var result = await DispatchToNodeAsync(node, toolJob, progress, job.Cancellation.Token);

            if (clip.Ended)
            {
                return;
            }

            if (IsCancellation(result))
            {
                EndClip(id, job, clip, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, result.Error);
                return;
            }

            switch (piece.Kind)
            {
                case SegmentedClip.PieceKind.Plan:
                    Planned(id, job, clip, result);
                    break;

                case SegmentedClip.PieceKind.Whole:
                    if (clip.End())
                    {
                        Complete(id, job, result, $"node {node.NodeId}", units: null);
                    }

                    break;

                case SegmentedClip.PieceKind.Segment:
                    Segmented(id, job, clip, piece, node, result);
                    break;

                default:
                    if (clip.End())
                    {
                        Complete(id, job, result, $"node {node.NodeId}", units: clip.Units);
                    }

                    break;
            }
        }
        catch (NodeDisconnectedException ex)
        {
            clip.Stopped(piece);

            if (clip.Retry(piece))
            {
                logger.LogWarning(
                    "Clip job {JobId} lost node {NodeId} during its {Piece}: {Message}. Sent again (attempt {Attempt} of {MaxAttempts}).",
                    id,
                    node.NodeId,
                    piece.Describe(),
                    ex.Message,
                    piece.Attempts + 1,
                    segments.MaxAttempts);
            }
            else
            {
                logger.LogWarning("Clip job {JobId} lost node {NodeId} during its {Piece}, its last attempt.", id, node.NodeId, piece.Describe());
                EndClip(
                    id,
                    job,
                    clip,
                    ImageJobStates.Failed,
                    ImageJobReasons.NodeLost,
                    $"node '{node.NodeId}' disappeared during the clip's {piece.Describe()}, which had been sent {piece.Attempts} time(s) "
                    + $"(Images:Video:Segments:MaxAttempts is {segments.MaxAttempts})");
            }
        }
        catch (OperationCanceledException)
        {
            EndClip(id, job, clip, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, "the job was cancelled");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Clip job {JobId} failed during its {Piece}", id, piece.Describe());
            EndClip(id, job, clip, ImageJobStates.Failed, ImageJobReasons.WorkerError, ex.Message);
        }
        finally
        {
            clip.Stopped(piece);
            busyNodes.TryRemove(new KeyValuePair<string, Guid>(node.NodeId, id));

            // A cancel that found segments running ends when the last of them has stopped.
            if (!clip.Ended && !clip.HasRunning && store.Peek(id) is { State: ImageJobStates.Cancelling })
            {
                EndClip(id, job, clip, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, "the job was cancelled");
            }

            Pump();
        }
    }

    private void Planned(Guid id, PendingImageJob job, SegmentedClip clip, ToolResult result)
    {
        if (!result.Success)
        {
            var refused = VideoRenderer.Render(result, job.Request);
            EndClip(id, job, clip, ImageJobStates.Failed, ImageJobReasons.WorkerError, refused.Error, Failure(refused));
            return;
        }

        if (VideoSegmentPlan.TryParse(result.Payload) is not { } plan)
        {
            var outcome = new ImageOutcome { Status = 502, Error = "the worker answered a plan this hub cannot follow: segments out of order, with a gap, or short of the clip's end" };
            EndClip(id, job, clip, ImageJobStates.Failed, ImageJobReasons.WorkerError, outcome.Error, Failure(outcome));
            return;
        }

        // The count and the grid. Never the prompt, the clip or its length in anything but frames (rule 7).
        logger.LogInformation(
            "Clip job {JobId} ({Model}) planned: {Plan}",
            id,
            job.Request.Model,
            plan.Whole
                ? $"whole, {plan.Frames} frames"
                : $"{plan.Segments.Count} segments of up to {plan.Segments.Max(s => s.Frames)} frames over {plan.Frames}, overlap {plan.Overlap}");

        clip.Planned(plan);
    }

    private void Segmented(Guid id, PendingImageJob job, SegmentedClip clip, SegmentedClip.Piece piece, RoutableNode node, ToolResult result)
    {
        var outcome = VideoRenderer.Render(result, job.Request);

        if (outcome.IsError)
        {
            EndClip(id, job, clip, ImageJobStates.Failed, ImageJobReasons.WorkerError, outcome.Error, Failure(outcome));
            return;
        }

        var part = result.Attachments![0];
        var joined = clip.Delivered(piece, part, outcome.Units);

        logger.LogInformation(
            "Clip job {JobId}: segment {Index} of {Count} back from node {NodeId}{Next}",
            id,
            piece.Index,
            clip.SegmentCount,
            node.NodeId,
            joined ? "; the join is next" : string.Empty);
    }

    /// <summary>Ends a clip once, and asks every segment still running to stop — none not yet started is sent (D6).</summary>
    private void EndClip(Guid id, PendingImageJob job, SegmentedClip clip, string state, string reason, string? error, ImageJobFailure? failure = null)
    {
        if (!clip.End())
        {
            return;
        }

        try
        {
            job.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Finish(id, state, reason, error, failure);
    }

    /// <param name="cloud">
    /// Phase 104: the provider that runs this job instead of a node. It holds no node slot and it is never
    /// retried (104 D7). A cloud clip reports progress while it is polled (105 D1); a picture has none.
    /// </param>
    private async Task RunAsync(Guid id, RoutableNode? node, InferHub.Shared.CloudMedia.CloudMediaRoute? cloud, PendingImageJob job)
    {
        var target = cloud?.ServedBy ?? $"node {node!.NodeId}";

        var toolJob = new ToolJob(
            id,
            job.Request.Capability,
            job.Request.Model,
            job.Request.ToToolPayload(),

            // An edit's input picture and mask, travelling the phase-40 D4 attachment path in the
            // direction it had never been used in: hub → node. Empty for a generation, so nothing
            // about that dispatch changed.
            job.Request.Attachments.Count == 0 ? null : job.Request.Attachments);

        var progress = new Progress<ToolChunk>(chunk =>
        {
            if (ImageProgress.TryRead(chunk.Payload, out var step, out var totalSteps))
            {
                store.ReportProgress(id, step, totalSteps);
            }
        });

        try
        {
            var result = cloud is not null
                ? await media!.RunAsync(cloud, toolJob, job.Cancellation.Token, progress)
                : await DispatchToNodeAsync(node!, toolJob, progress, job.Cancellation.Token);

            Complete(id, job, result, target, units: null);
        }
        catch (NodeDisconnectedException ex) when (node is not null)
        {
            logger.LogWarning(
                "Image job {JobId} lost node {NodeId}: {Message}. It is NOT retried.",
                id,
                node.NodeId,
                ex.Message);

            Finish(id, ImageJobStates.Failed, ImageJobReasons.NodeLost, NodeLostMessage(node.NodeId));
        }
        catch (OperationCanceledException)
        {
            Finish(id, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, "the job was cancelled");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Image job {JobId} failed", id);
            Finish(id, ImageJobStates.Failed, ImageJobReasons.WorkerError, ex.Message);
        }
        finally
        {
            // Remove *this* job's claim on the node, never whatever claimed it since.
            if (node is not null)
            {
                busyNodes.TryRemove(new KeyValuePair<string, Guid>(node.NodeId, id));
            }

            Pump();
        }
    }

    /// <summary>
    /// A finished dispatch, rendered, stored and metered — one place for a job on a node, a job at a provider, a clip that
    /// fitted, and a joined clip (with <paramref name="units"/>, the segments' sum).
    /// </summary>
    private void Complete(Guid id, PendingImageJob job, ToolResult result, string target, double? units)
    {
        // One dispatch path, two renderings (phase-57 D10). The queue, the progress, the cancel,
        // the retention and the archive are the same for a clip as for a picture; what differs is
        // the envelope a client reads and the second unit a video meters, and both of those live
        // in a renderer rather than in a second registry.
        var outcome = CapabilityKinds.IsVideo(job.Request.Capability)
            ? VideoRenderer.Render(result, job.Request)
            : ImageRenderer.Render(result, job.Request, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // Phase 190 D5: a joined clip is billed for the segments that came back, not for the join, which denoised nothing.
        if (units is { } delivered && !outcome.IsError)
        {
            outcome = outcome with { Units = delivered };
        }

        logger.LogInformation(
            "{Capability} job {JobId} ({Model}) on {Target}: {Status}, {Images} image(s), {Units:F1} megapixel-steps",
            job.Request.Capability,
            id,
            job.Request.Model,
            target,
            outcome.Status,
            outcome.ImageCount,
            outcome.Units);

        if (IsCancellation(result))
        {
            Finish(id, ImageJobStates.Cancelled, ImageJobReasons.Cancelled, result.Error);
            return;
        }

        if (outcome.IsError)
        {
            // The renderer's decision travels with the job, so the synchronous route answers
            // the 3.14 status — a worker's `invalid_request` is still a 400 and a busy tool is
            // still a 503 with its Retry-After.
            Finish(id, ImageJobStates.Failed, ImageJobReasons.WorkerError, outcome.Error, Failure(outcome));
            return;
        }

        if (store.TrySucceed(id, outcome.Images, outcome.Units, outcome.Summary))
        {
            Count(id, ImageJobStates.Succeeded);

            // Metered exactly where phase 46 meters it — the one place that already decides a
            // job succeeded — so the number on a dashboard and the number on a bill cannot come
            // from two definitions of "done".
            // Metered under the capability that ran it, so an operator can see what the card
            // actually spent its minutes on. The *unit* is the same either way — megapixel-steps
            // is a fact about pixels and steps, and an edit's steps are the ones it really ran
            // (phase-50 D3), not the ones that were asked for.
            usage.RecordUnits(job.Client, job.Request.Capability, job.Request.Model, outcome.Units, outcome.UnitKind);
            metrics.RecordToolUnits(job.Request.Capability, job.Request.Model, outcome.Units, outcome.UnitKind);

            // Phase 57's second unit, on the same work rather than instead of it — phase 42's
            // audio precedent, where a transcription meters seconds and a synthesis characters.
            // The quota was spent above in megapixel-steps because that is what the card did;
            // this is the number a human asks for and it cannot be derived from the other one.
            if (outcome is { SecondaryUnits: > 0, SecondaryUnitKind: { } secondKind })
            {
                usage.RecordUnits(
                    job.Client, job.Request.Capability, job.Request.Model, outcome.SecondaryUnits.Value, secondKind);
                metrics.RecordToolUnits(
                    job.Request.Capability, job.Request.Model, outcome.SecondaryUnits.Value, secondKind);
            }
        }

        Forget(id);
    }

    /// <summary>
    /// Phase 107. A cancel asks the node and goes on waiting for its answer, which is what 47 D3
    /// always said and what the dispatch did not do: it gave up on the caller's token, freed the node
    /// here at once, and the pump sent the next job to a worker still winding down — a
    /// <c>tool_busy</c> as soon as a node ran jobs side by side. The dispatch deadline still bounds
    /// the wait, and a node that goes away still fails it.
    /// </summary>
    private async Task<ToolResult> DispatchToNodeAsync(
        RoutableNode node,
        ToolJob toolJob,
        IProgress<ToolChunk> progress,
        CancellationToken cancelRequested)
    {
        cancelRequested.ThrowIfCancellationRequested();

        using var ask = cancelRequested.Register(() => tools.RequestCancel(node, toolJob.JobId));
        return await tools.DispatchToolAsync(node, toolJob, progress, CancellationToken.None);
    }

    /// <summary>
    /// A worker that stopped because it was told to. Recognised from the <em>code</em> the node put
    /// on the result, never from the message — phase-29 D6's refusal, for the fourth time.
    /// </summary>
    private static bool IsCancellation(ToolResult result) =>
        !result.Success && string.Equals(result.ErrorCode, ToolErrorCodes.Cancelled, StringComparison.Ordinal);

    private void Finish(Guid id, string state, string reason, string? error, ImageJobFailure? failure = null)
    {
        store.TryTransition(id, state, reason, error, failure: failure);
        Count(id, state);
        Forget(id);
    }

    /// <summary>
    /// Counts a job that has reached a terminal state (phase 51, D2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Here rather than in the store</b>, and it is the phase-28 D2 line: the store is in
    /// <c>InferHub.Shared</c> and has no metrics, no logger and no clock beyond a
    /// <c>TimeProvider</c> — a solo node runs the same class and has no <c>/metrics</c> at all. So
    /// the hub counts what the hub dispatched, from the two places a job can end.
    /// </para>
    /// <para>
    /// The duration is measured from <b>submission</b>, not from dispatch, because the number an
    /// operator cares about is how long the caller waited — a job that spent four minutes queued
    /// behind somebody else's batch was four minutes slow, whatever the GPU was doing.
    /// </para>
    /// </remarks>
    private void Count(Guid id, string state)
    {
        if (store.Peek(id) is not { } record || !ImageJobStates.IsTerminal(state))
        {
            return;
        }

        metrics.RecordImageJob(
            record.Model,
            state,
            ((record.CompletedAt ?? DateTimeOffset.UtcNow) - record.CreatedAt).TotalSeconds,

            // The job's own capability, folded to the medium the label carries (59 D2). Read from
            // the record rather than from a recipe catalogue, because the hub has never had one
            // (46 D6) and this phase is not where it gets one.
            CapabilityKinds.IsVideo(record.Capability)
                ? ImageRecipeMedia.Video
                : ImageRecipeMedia.Image);
    }

    internal static ImageJobFailure Failure(ImageOutcome outcome) => new(
        outcome.Status,
        outcome.Error,
        outcome.ErrorType,
        outcome.ErrorCode,
        outcome.ErrorParam,
        outcome.RetryAfterSeconds);

    /// <summary>
    /// Drops the hub-side context — and with it the client's admission lease — once a job can no
    /// longer move. The <em>record</em> stays in the store until retention lapses; this is only the
    /// part that holds a slot.
    /// </summary>
    private void Forget(Guid id)
    {
        if (store.Peek(id) is { IsTerminal: true } && pending.TryRemove(id, out var job))
        {
            job.Dispose();
        }
    }

    /// <summary>
    /// The per-job state the <em>hub</em> holds and the store deliberately does not: who the caller
    /// is, what they asked for, and the admission lease their job is occupying.
    /// </summary>
    /// <remarks>
    /// The lease is held for the life of the job rather than the life of the HTTP request, which is
    /// the honest reading of phase-25's concurrency limit: a client with a limit of two who submits
    /// five two-minute jobs is using two GPUs, not five, whatever their connection is doing.
    /// </remarks>
    private sealed record PendingImageJob(
        ResolvedClient Client,
        IImageRequest Request,
        IDisposable? AdmissionLease,
        CancellationTokenSource Cancellation,
        OrganisationScope? Organisation = null) : IDisposable
    {
        /// <summary>Phase 190: set when this job is a clip cut into segments.</summary>
        public SegmentedClip? Clip { get; init; }

        private PriorityGate? gate;
        private IDisposable? waiting;
        private string heldAs = PriorityClasses.Normal;

        /// <summary>
        /// The walk passed it by: counted once in <c>inferhub_priority_*</c>, and counted as waiting until it starts or ends.
        /// Only the pump calls this, one walk at a time.
        /// </summary>
        public void Held(PriorityGate? priority, ImageJobRecord record)
        {
            if (priority is null || waiting is not null)
            {
                return;
            }

            gate = priority;
            heldAs = PriorityClasses.Normalize(record.Priority);
            gate.Queued(heldAs);
            waiting = gate.Waiting(record.Model, heldAs);

            // A cancel can end the job while it is being marked; its Dispose then found nothing to give back.
            if (record.IsTerminal)
            {
                waiting.Dispose();
            }
        }

        public void Started()
        {
            if (waiting is not null)
            {
                waiting.Dispose();
                waiting = null;
                gate!.Released(heldAs);
            }
        }

        public void Dispose()
        {
            waiting?.Dispose();
            AdmissionLease?.Dispose();
            Cancellation.Dispose();
        }
    }
}

/// <summary>
/// Retention and the LRU ceiling, on the <c>NodeReaper</c> shape (phase 47, D6).
/// </summary>
/// <remarks>
/// <b>The byte budget is not enforced here.</b> It is enforced on insert, inside the store: a timer
/// means the ceiling is a suggestion for one sweep interval, and one sweep interval of 4096² batches
/// is how a hub gets OOM-killed. What this does is the <em>time</em> half, which genuinely has
/// nowhere else to happen.
/// </remarks>
public sealed class ImageJobSweeper(ImageJobRegistry jobs, ILogger<ImageJobSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                jobs.Sweep();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The image job sweep failed");
            }
        }
    }
}
