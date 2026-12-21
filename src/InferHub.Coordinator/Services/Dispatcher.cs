using System.Collections.Concurrent;
using System.Threading.Channels;
using InferHub.Coordinator.Hubs;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

public sealed class Dispatcher(
    IHubContext<NodeHub> hubContext,
    INodeRegistry registry,
    Metrics metrics,
    ThroughputTracker throughput,
    IOptions<DispatcherOptions> options,
    ILogger<Dispatcher> logger,
    ShardContribution? contribution = null,
    Community.CommunityMeter? community = null) : IDispatcher, IToolDispatcher
{
    private readonly ConcurrentDictionary<Guid, PendingResult<InferenceResult>> pendingResults = new();
    private readonly ConcurrentDictionary<Guid, PendingStream<InferenceChunk>> pendingStreams = new();

    // Phase 41. Separate maps, one dispatcher: a tool job and an inference job share the job id
    // space but not the result type, and a single map of `object` would trade a compile error for
    // a cast that only fails in production.
    private readonly ConcurrentDictionary<Guid, PendingResult<ToolResult>> pendingToolResults = new();
    private readonly ConcurrentDictionary<Guid, PendingStream<ToolChunk>> pendingToolStreams = new();

    // Phase 47. Where a *blocking* tool job's progress frames go. Separate from the stream map
    // because these jobs have no stream: the answer is one ToolResult with attachments on it, and a
    // streaming tool response cannot carry an attachment at all.
    private readonly ConcurrentDictionary<Guid, IProgress<ToolChunk>> toolProgress = new();

    // Phase 53. A body that is still arriving, addressed by the job it belongs to. Registered by
    // the edge before the job goes out and dropped the moment the dispatch ends, so an upload can
    // never outlive the request that owns it.
    private readonly ConcurrentDictionary<Guid, Endpoints.StreamedUpload> uploads = new();

    public IDisposable RegisterUpload(Guid jobId, Endpoints.StreamedUpload upload)
    {
        uploads[jobId] = upload;
        return new UploadRegistration(this, jobId);
    }

    public IAsyncEnumerable<AttachmentChunk> ReadUploadAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (!uploads.TryGetValue(jobId, out var upload))
        {
            logger.LogWarning("A node asked for the attachments of unknown job {JobId}", jobId);
            return AsyncEnumerable.Empty<AttachmentChunk>();
        }

        return upload.ReadAsync(cancellationToken);
    }

    /// <summary>
    /// The registration is a <em>lifetime scope</em> and nothing more: it drops the upload so a late
    /// pull is a clean "unknown job" rather than a stream nobody owns.
    /// </summary>
    /// <remarks>
    /// <b>It deliberately does not also abort the enumeration, and that was measured rather than
    /// assumed.</b> A cancel-on-dispose was built for the case of a node left waiting inside
    /// <c>await foreach</c> for bytes that will never come, and then removed: the abort test passes
    /// without it, because the path that already covers it is <c>DispatchToolAsync</c>'s own
    /// cancellation registration — a client that walks away cancels the endpoint, which sends
    /// <c>CancelJob</c>, which cancels the node's job token and ends its enumeration there. A second
    /// mechanism for a case the first already handles is one more thing to maintain and one more
    /// thing to be wrong (phase-47 D4's refusal, applied to our own machinery). If a future change
    /// ever ends a job <em>without</em> cancelling the node, this is where the other half goes.
    /// </remarks>
    private sealed class UploadRegistration(Dispatcher dispatcher, Guid jobId) : IDisposable
    {
        public void Dispose() => dispatcher.uploads.TryRemove(jobId, out _);
    }

    public async Task<InferenceResult> DispatchAsync(
        RoutableNode node,
        InferenceJob job,
        CancellationToken cancellationToken)
    {
        // Phase 161: a batch line runs on its batch's clock, not on the one a caller waiting at a socket gets.
        var deadline = DispatchDeadlineScope.Current ?? options.Value.DeadlineFor(job);
        var model = ModelOf(job);
        var tcs = new TaskCompletionSource<InferenceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Phase 180 D1: before the share, the hold and the check, so each sees what the machine is sent.
        var names = Community.CommunityNames.Prepare(registry, node, ref job);
        Community.CommunityScatter.Take(registry, node);
        var pending = new PendingResult<InferenceResult>(node.ConnectionId, node.NodeId, tcs, model, community?.Begin(node, job, model), names);

        if (!pendingResults.TryAdd(job.JobId, pending))
        {
            throw new InvalidOperationException($"Job '{job.JobId}' is already pending.");
        }

        registry.IncrementInFlight(node.ConnectionId, model);
        metrics.RecordRequestStart(node.NodeId);
        AuditScope.Dispatched(node.NodeId, model, CapabilityKinds.ForJobKind(job.Kind));

        try
        {
            logger.LogInformation(
                "Dispatching {JobKind} job {JobId} to node {NodeId} ({NodeName})",
                job.Kind,
                job.JobId,
                node.NodeId,
                node.Name);

            await hubContext.Clients.Client(node.ConnectionId).SendAsync("RunJob", job, cancellationToken);

            return await tcs.Task.WaitAsync(deadline.Timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Phase 107: told here, not from a registration on the caller's token. WaitAsync's own
            // registration runs first and resumes this method inline, so a `using` registration was
            // disposed before its callback ran — a cancelled image or video job never reached the
            // node, which rendered it to the end. Serial dispatch on the node hid it: the next job
            // simply waited behind the one nobody had stopped.
            SendCancelJob(node.ConnectionId, job.JobId);
            throw;
        }
        catch (TimeoutException)
        {
            SendCancelJob(node.ConnectionId, job.JobId);
            LogExpired(deadline, job.JobId, node);
            throw deadline.Expired();
        }
        finally
        {
            // Still pending here means nobody answered: the deadline ran out, the caller walked away
            // or the send failed. It is a failed request on the node's counters too — before phase 89
            // only the registry was told, and the in-flight gauge on /metrics climbed by one for every
            // blocking job the hub ever gave up on (the stream paths always counted it).
            if (pendingResults.TryRemove(job.JobId, out var unanswered))
            {
                registry.DecrementInFlight(node.ConnectionId, model);
                metrics.RecordRequestFail(node.NodeId);
                unanswered.Earning?.Release();
            }
        }
    }

    public async Task<ChannelReader<InferenceChunk>> DispatchStreamAsync(
        RoutableNode node,
        InferenceJob job,
        CancellationToken cancellationToken)
    {
        // Phase 177: before the job is pending, so a request that cannot pay leaves nothing behind it.
        var model = ModelOf(job);
        var names = Community.CommunityNames.Prepare(registry, node, ref job);
        Community.CommunityScatter.Take(registry, node);
        var earning = community?.Begin(node, job, model);
        PendingStream<InferenceChunk> pending;

        try
        {
            pending = CreatePendingStream(node, job.JobId, pendingStreams, cancellationToken, model);
        }
        catch
        {
            earning?.Release();
            throw;
        }

        // Phase 150: a followed job carries its watch from the flow that submitted it, a failover included,
        // so the node's reports and the node itself reach the job's status without any endpoint passing them.
        var watch = JobWatch.Current;
        pending.Watch = watch;
        watch?.Dispatched(node);
        pending.Earning = earning;
        pending.Names = names is null ? null : new Community.NameStream(names);

        registry.IncrementInFlight(node.ConnectionId, pending.Model);
        metrics.RecordRequestStart(node.NodeId);
        AuditScope.Dispatched(node.NodeId, pending.Model, CapabilityKinds.ForJobKind(job.Kind));

        try
        {
            logger.LogInformation(
                "Dispatching streaming {JobKind} job {JobId} to node {NodeId} ({NodeName})",
                job.Kind,
                job.JobId,
                node.NodeId,
                node.Name);

            WatchStreamTimeout(job.JobId, node, watch?.Deadline ?? options.Value.DeadlineFor(job), pendingStreams);
            await hubContext.Clients.Client(node.ConnectionId).SendAsync("RunStreamingJob", job, cancellationToken);

            // Wait until either the first chunk arrives (stream is "live") or we get a
            // pre-stream error (node dropped, timeout, cancellation). This lets the endpoint
            // retry on another node if nothing was emitted yet, while a started stream
            // surfaces its error through the channel reader.
            await pending.StreamReady.Task.WaitAsync(cancellationToken);

            return pending.Channel.Reader;
        }
        catch
        {
            if (pendingStreams.TryRemove(job.JobId, out var removed))
            {
                registry.DecrementInFlight(removed.ConnectionId, removed.Model);
                removed.CancellationRegistration.Dispose();
                removed.Channel.Writer.TryComplete();
                removed.Earning?.Release();

                // Phase 107: a caller who leaves before the first chunk lands here, not in
                // CancelStream — the wait resumed inline and took the pending entry first.
                if (cancellationToken.IsCancellationRequested)
                {
                    SendCancelJob(removed.ConnectionId, job.JobId);
                }
            }

            throw;
        }
    }

    public Task<ToolResult> DispatchToolAsync(
        RoutableNode node,
        ToolJob job,
        CancellationToken cancellationToken)
        => DispatchToolAsync(node, job, progress: null, cancellationToken);

    public async Task<ToolResult> DispatchToolAsync(
        RoutableNode node,
        ToolJob job,
        IProgress<ToolChunk>? progress,
        CancellationToken cancellationToken)
    {
        var deadline = options.Value.DeadlineFor(job.Capability);
        var tcs = new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingResult<ToolResult>(node.ConnectionId, node.NodeId, tcs);

        if (!pendingToolResults.TryAdd(job.JobId, pending))
        {
            throw new InvalidOperationException($"Job '{job.JobId}' is already pending.");
        }

        if (progress is not null)
        {
            toolProgress[job.JobId] = progress;
        }

        registry.IncrementInFlight(node.ConnectionId);
        metrics.RecordRequestStart(node.NodeId);
        AuditScope.Dispatched(node.NodeId, job.Model, job.Capability);

        try
        {
            // The capability, the model and the node — never the payload and never an attachment.
            logger.LogInformation(
                "Dispatching {Capability} tool job {JobId} to node {NodeId} ({NodeName})",
                job.Capability,
                job.JobId,
                node.NodeId,
                node.Name);

            await hubContext.Clients.Client(node.ConnectionId).SendAsync("ExecuteToolJob", job, cancellationToken);

            return await tcs.Task.WaitAsync(deadline.Timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Phase 107: told here, not from a registration on the caller's token. WaitAsync's own
            // registration runs first and resumes this method inline, so a `using` registration was
            // disposed before its callback ran — a cancelled image or video job never reached the
            // node, which rendered it to the end. Serial dispatch on the node hid it: the next job
            // simply waited behind the one nobody had stopped.
            SendCancelJob(node.ConnectionId, job.JobId);
            throw;
        }
        catch (TimeoutException)
        {
            SendCancelJob(node.ConnectionId, job.JobId);
            LogExpired(deadline, job.JobId, node);
            throw deadline.Expired();
        }
        finally
        {
            toolProgress.TryRemove(job.JobId, out _);

            if (pendingToolResults.TryRemove(job.JobId, out _))
            {
                registry.DecrementInFlight(node.ConnectionId);
                metrics.RecordRequestFail(node.NodeId);
            }
        }
    }

    public async Task<ChannelReader<ToolChunk>> DispatchToolStreamAsync(
        RoutableNode node,
        ToolJob job,
        CancellationToken cancellationToken)
    {
        var pending = CreatePendingStream(node, job.JobId, pendingToolStreams, cancellationToken);

        registry.IncrementInFlight(node.ConnectionId);
        metrics.RecordRequestStart(node.NodeId);
        AuditScope.Dispatched(node.NodeId, job.Model, job.Capability);

        try
        {
            logger.LogInformation(
                "Dispatching streaming {Capability} tool job {JobId} to node {NodeId} ({NodeName})",
                job.Capability,
                job.JobId,
                node.NodeId,
                node.Name);

            WatchStreamTimeout(job.JobId, node, options.Value.DeadlineFor(job.Capability), pendingToolStreams);
            await hubContext.Clients.Client(node.ConnectionId)
                .SendAsync("ExecuteStreamingToolJob", job, cancellationToken);

            await pending.StreamReady.Task.WaitAsync(cancellationToken);

            return pending.Channel.Reader;
        }
        catch
        {
            if (pendingToolStreams.TryRemove(job.JobId, out var removed))
            {
                registry.DecrementInFlight(removed.ConnectionId, removed.Model);
                removed.CancellationRegistration.Dispose();
                removed.Channel.Writer.TryComplete();
                removed.Earning?.Release();

                // Phase 107: a caller who leaves before the first chunk lands here, not in
                // CancelStream — the wait resumed inline and took the pending entry first.
                if (cancellationToken.IsCancellationRequested)
                {
                    SendCancelJob(removed.ConnectionId, job.JobId);
                }
            }

            throw;
        }
    }

    public bool Complete(InferenceResult result)
    {
        if (!pendingResults.TryRemove(result.JobId, out var pending))
        {
            logger.LogWarning("Received result for unknown or expired job {JobId}", result.JobId);
            return false;
        }

        registry.DecrementInFlight(pending.ConnectionId, pending.Model);

        if (result.Success)
        {
            metrics.RecordRequestComplete(pending.NodeId);
            throughput.RecordFromResponse(pending.NodeId, result.ResponseJson);
            // Phase 148 D1: a group's answer credits every worker its head lists.
            contribution?.RecordTokens(pending.NodeId, pending.Model, result.ResponseJson);
            // Phase 175: once, because the pending entry was just removed — a second result for this job found none.
            pending.Earning?.Finish(result.ResponseJson);
        }
        else
        {
            metrics.RecordRequestFail(pending.NodeId);
            pending.Earning?.Release();
        }

        logger.LogInformation("Completed job {JobId}; success={Success}", result.JobId, result.Success);

        // Phase 180 D4: counted and checked as the machine answered; the caller gets the values back.
        if (pending.Names is { } map && result is { Success: true, ResponseJson: { } answer })
        {
            result = result with { ResponseJson = Community.NameText.Response(answer, (_, text) => map.Restore(text)) };
        }

        return pending.Completion.TrySetResult(result);
    }

    public bool CompleteTool(ToolResult result)
    {
        if (!pendingToolResults.TryRemove(result.JobId, out var pending))
        {
            logger.LogWarning("Received tool result for unknown or expired job {JobId}", result.JobId);
            return false;
        }

        registry.DecrementInFlight(pending.ConnectionId, pending.Model);

        // No ThroughputTracker call, deliberately: it reads Ollama's eval_count / eval_duration,
        // which a transcription does not have and must not be asked to invent. Tools are metered
        // in their own unit from phase 42.
        if (result.Success)
        {
            metrics.RecordRequestComplete(pending.NodeId);
        }
        else
        {
            metrics.RecordRequestFail(pending.NodeId);
        }

        logger.LogInformation("Completed tool job {JobId}; success={Success}", result.JobId, result.Success);
        return pending.Completion.TrySetResult(result);
    }

    public bool WriteChunk(InferenceChunk chunk)
    {
        if (!pendingStreams.TryGetValue(chunk.JobId, out var pending))
        {
            logger.LogWarning("Received chunk for unknown or expired job {JobId}", chunk.JobId);
            return false;
        }

        var written = pending.Names is { } names ? WriteRestored(pending, names, chunk) : pending.Channel.Writer.TryWrite(chunk);

        // Mark the stream as "started" only after we've successfully buffered a chunk.
        // Pre-stream failover hinges on this — once it flips, FailForConnection no longer
        // throws NodeDisconnectedException, it ends the stream with an error chunk.
        pending.MarkStarted();

        if (chunk.Done && pendingStreams.TryRemove(chunk.JobId, out var completed))
        {
            registry.DecrementInFlight(completed.ConnectionId, completed.Model);
            metrics.RecordRequestComplete(completed.NodeId);
            throughput.RecordFromResponse(completed.NodeId, chunk.ResponseJson);
            contribution?.RecordTokens(completed.NodeId, completed.Model, chunk.ResponseJson);
            completed.Earning?.Finish(chunk.ResponseJson);
            completed.CancellationRegistration.Dispose();
            completed.Channel.Writer.TryComplete();
            logger.LogInformation("Completed streaming job {JobId}", chunk.JobId);
        }
        else if (!chunk.Done)
        {
            pending.Earning?.Saw(chunk.ResponseJson);
        }

        return written;
    }

    /// <summary>
    /// Phase 180 D4: the piece with its values back. What may still be the start of a placeholder waits for the next piece; the last piece is
    /// preceded by one that carries what waited. Earnings and counts below still read the node's own piece.
    /// </summary>
    private static bool WriteRestored(PendingStream<InferenceChunk> pending, Community.NameStream names, InferenceChunk chunk)
    {
        if (!chunk.Done)
        {
            return pending.Channel.Writer.TryWrite(chunk with { ResponseJson = names.Piece(chunk.ResponseJson) });
        }

        var (tail, done) = names.Finish(chunk.ResponseJson);

        if (tail is not null)
        {
            pending.Channel.Writer.TryWrite(chunk with { ResponseJson = tail, Done = false });
        }

        return pending.Channel.Writer.TryWrite(chunk with { ResponseJson = done });
    }

    /// <summary>
    /// Phase 150: a node's word on a followed job. Taken only from the connection the job was sent to, and only
    /// while the job is pending — a late report for a finished job is nobody's.
    /// </summary>
    public bool ReportProgress(string connectionId, InferenceJobProgress progress)
    {
        if (pendingStreams.TryGetValue(progress.JobId, out var pending)
            && pending.ConnectionId == connectionId
            && pending.Watch is { } watch)
        {
            watch.NodeReported(progress);
            return true;
        }

        return false;
    }

    public bool WriteToolChunk(ToolChunk chunk)
    {
        if (!pendingToolStreams.TryGetValue(chunk.JobId, out var pending))
        {
            // A blocking job that is being watched (phase 47). Checked second so the streaming path
            // is byte-identical to 3.14 for every job that has no progress sink registered.
            if (toolProgress.TryGetValue(chunk.JobId, out var sink))
            {
                sink.Report(chunk);
                return true;
            }

            logger.LogWarning("Received tool chunk for unknown or expired job {JobId}", chunk.JobId);
            return false;
        }

        var written = pending.Channel.Writer.TryWrite(chunk);
        pending.MarkStarted();

        if (chunk.Done && pendingToolStreams.TryRemove(chunk.JobId, out var completed))
        {
            registry.DecrementInFlight(completed.ConnectionId, completed.Model);
            metrics.RecordRequestComplete(completed.NodeId);
            completed.CancellationRegistration.Dispose();
            completed.Channel.Writer.TryComplete();
            logger.LogInformation("Completed streaming tool job {JobId}", chunk.JobId);
        }

        return written;
    }

    public void FailForConnection(string connectionId, Exception? exception)
    {
        FailPendingResults(pendingResults, connectionId, exception);
        FailPendingResults(pendingToolResults, connectionId, exception);
        FailPendingStreams(pendingStreams, connectionId, exception);
        FailPendingStreams(pendingToolStreams, connectionId, exception);
    }

    private void FailPendingResults<T>(
        ConcurrentDictionary<Guid, PendingResult<T>> pendings,
        string connectionId,
        Exception? exception)
    {
        foreach (var (jobId, pending) in pendings)
        {
            if (pending.ConnectionId == connectionId && pendings.TryRemove(jobId, out var removed))
            {
                registry.DecrementInFlight(removed.ConnectionId, removed.Model);
                metrics.RecordRequestFail(removed.NodeId);
                removed.Earning?.Release();

                var error = new NodeDisconnectedException(
                    removed.ConnectionId,
                    "node disconnected before returning a result",
                    exception);

                removed.Completion.TrySetException(error);
            }
        }
    }

    private void FailPendingStreams<T>(
        ConcurrentDictionary<Guid, PendingStream<T>> pendings,
        string connectionId,
        Exception? exception)
    {
        foreach (var (jobId, pending) in pendings)
        {
            if (pending.ConnectionId == connectionId && pendings.TryRemove(jobId, out var removed))
            {
                registry.DecrementInFlight(removed.ConnectionId, removed.Model);
                metrics.RecordRequestFail(removed.NodeId);
                removed.CancellationRegistration.Dispose();
                removed.Earning?.Release();

                var preStream = !removed.Started;
                var error = new NodeDisconnectedException(
                    removed.ConnectionId,
                    preStream
                        ? "node disconnected before the stream started"
                        : "node disconnected before finishing the stream",
                    exception);

                if (preStream)
                {
                    // Surface as an exception so DispatchStreamAsync can throw and the
                    // endpoint retries on another capable node.
                    removed.StreamReady.TrySetException(error);
                    removed.Channel.Writer.TryComplete(error);
                }
                else
                {
                    // The client already started receiving chunks — end the stream
                    // cleanly with an error so they don't hang waiting for the rest.
                    removed.Channel.Writer.TryComplete(error);
                }
            }
        }
    }

    private PendingStream<T> CreatePendingStream<T>(
        RoutableNode node,
        Guid jobId,
        ConcurrentDictionary<Guid, PendingStream<T>> pendings,
        CancellationToken cancellationToken,
        string? model = null)
    {
        var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var pending = new PendingStream<T>(node.ConnectionId, node.NodeId, channel, model);

        // The client walking away has to reach the node, or a cancelled request leaves a GPU
        // finishing an answer nobody will read.
        pending.CancellationRegistration = cancellationToken.Register(
            () => CancelStream(
                pendings,
                node.ConnectionId,
                jobId,
                new OperationCanceledException("request was canceled")));

        if (!pendings.TryAdd(jobId, pending))
        {
            pending.CancellationRegistration.Dispose();
            throw new InvalidOperationException($"Job '{jobId}' is already pending.");
        }

        return pending;
    }

    private void WatchStreamTimeout<T>(
        Guid jobId,
        RoutableNode node,
        DispatchDeadline deadline,
        ConcurrentDictionary<Guid, PendingStream<T>> pendings)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(deadline.Timeout);

            if (pendings.TryRemove(jobId, out var pending))
            {
                registry.DecrementInFlight(pending.ConnectionId, pending.Model);
                metrics.RecordRequestFail(pending.NodeId);
                pending.CancellationRegistration.Dispose();
                pending.Earning?.Release();

                // The node is told before the waiter wakes, as on the blocking path: once the
                // caller has its exception it may already be asserting that the node was told.
                SendCancelJob(node.ConnectionId, jobId);
                LogExpired(deadline, jobId, node);
                var error = deadline.Expired();
                pending.StreamReady.TrySetException(error);
                pending.Channel.Writer.TryComplete(error);
            }
        });
    }

    /// <summary>
    /// Phase 89. The one line an operator greps for when a job dies of the hub's clock rather than
    /// the node's: the capability, the number and the key that set it — never the payload.
    /// </summary>
    private void LogExpired(DispatchDeadline deadline, Guid jobId, RoutableNode node) =>
        logger.LogWarning(
            "Dispatch deadline expired for {Capability} job {JobId} on node {NodeId} after {Seconds:0} s ({DeadlineSource})",
            deadline.Capability ?? "(none)",
            jobId,
            node.NodeId,
            deadline.Timeout.TotalSeconds,
            deadline.Source);

    private void CancelStream<T>(
        ConcurrentDictionary<Guid, PendingStream<T>> pendings,
        string connectionId,
        Guid jobId,
        Exception exception)
    {
        if (pendings.TryRemove(jobId, out var pending))
        {
            registry.DecrementInFlight(pending.ConnectionId, pending.Model);
            metrics.RecordRequestFail(pending.NodeId);
            pending.CancellationRegistration.Dispose();
            pending.Earning?.Release();
            SendCancelJob(connectionId, jobId);
            pending.StreamReady.TrySetException(exception);
            pending.Channel.Writer.TryComplete(exception);
        }
    }

    public void RequestCancel(RoutableNode node, Guid jobId) => SendCancelJob(node.ConnectionId, jobId);

    private void SendCancelJob(string connectionId, Guid jobId)
    {
        _ = hubContext.Clients.Client(connectionId)
            .SendAsync("CancelJob", jobId)
            .ContinueWith(
                task => logger.LogWarning(task.Exception, "Could not send cancellation for job {JobId}", jobId),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
    }

    /// <summary>
    /// Phase 108 D3. The model an inference job names, read once from its Ollama JSON so every
    /// release site can give back the model's slot with the node's. Null — counted against the node
    /// only — for a body without one, or one that is not JSON at all (the node will say why).
    /// </summary>
    internal static string? ModelOf(InferenceJob job)
    {
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(job.RequestJson));

            if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
            {
                var isModel = reader.ValueTextEquals("model");
                reader.Read();

                if (isModel)
                {
                    return reader.TokenType == System.Text.Json.JsonTokenType.String ? reader.GetString() : null;
                }

                reader.Skip();
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return null;
    }

    private sealed record PendingResult<T>(
        string ConnectionId,
        string NodeId,
        TaskCompletionSource<T> Completion,
        string? Model = null,
        Community.CommunityWork? Earning = null,
        Community.NameMap? Names = null);

    private sealed class PendingStream<T>(string connectionId, string nodeId, Channel<T> channel, string? model = null)
    {
        private int started;

        public string ConnectionId { get; } = connectionId;

        public string NodeId { get; } = nodeId;

        public string? Model { get; } = model;

        public Channel<T> Channel { get; } = channel;

        public CancellationTokenRegistration CancellationRegistration { get; set; }

        public JobWatch? Watch { get; set; }

        /// <summary>Phase 175: set when a community node answers this, for an account.</summary>
        public Community.CommunityWork? Earning { get; set; }

        /// <summary>Phase 180: set when this job left for a community node with its names replaced.</summary>
        public Community.NameStream? Names { get; set; }

        public TaskCompletionSource<bool> StreamReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Started => Volatile.Read(ref started) != 0;

        public void MarkStarted()
        {
            if (Interlocked.Exchange(ref started, 1) == 0)
            {
                StreamReady.TrySetResult(true);
            }
        }
    }
}
