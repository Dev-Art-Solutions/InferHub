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
        PriorityGate? priority = null)
    {
        this.priority = priority is { Enabled: true } ? priority : null;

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

        pending[id] = new PendingImageJob(client, request, admissionLease, new CancellationTokenSource(), OrganisationScope.Current);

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
        if (store.Queued().Count > 0)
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

        foreach (var record in store.Queued())
        {
            if (!pending.TryGetValue(record.Id, out var job))
            {
                continue;
            }

            // Phase 130: the job is routed in its submitter's organisation, not in whichever flow pumps the queue.
            using var organisation = OrganisationScope.Enter(job.Organisation);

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

            // One dispatch path, two renderings (phase-57 D10). The queue, the progress, the cancel,
            // the retention and the archive are the same for a clip as for a picture; what differs is
            // the envelope a client reads and the second unit a video meters, and both of those live
            // in a renderer rather than in a second registry.
            var outcome = CapabilityKinds.IsVideo(job.Request.Capability)
                ? VideoRenderer.Render(result, job.Request)
                : ImageRenderer.Render(result, job.Request, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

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
