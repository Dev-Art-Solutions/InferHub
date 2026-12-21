using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Shared.Contracts;
using InferHub.Shared.Jobs;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

/// <summary>Phase 160: <c>postgres</c> is accepted only where there is a cluster's database to keep jobs in.</summary>
public sealed class JobsOptionsValidator(IOptions<ClusterOptions>? cluster = null) : IValidateOptions<JobsOptions>
{
    public ValidateOptionsResult Validate(string? name, JobsOptions options) =>
        options.Problems(clusterPostgres: cluster?.Value.Enabled == true) is { Count: > 0 } failures
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
}

/// <summary>
/// Phase 150 D2: what a followed job hands the dispatcher, riding an <see cref="AsyncLocal{T}"/> as the audit scope
/// does (125 D2) — the dispatcher is reached through <see cref="InferenceCore"/> and its failover, and neither
/// passes anything along.
/// </summary>
public sealed class JobWatch(Guid jobId, DispatchDeadline deadline, Action<RoutableNode> dispatched, Action<InferenceJobProgress> reported)
{
    private static readonly AsyncLocal<JobWatch?> current = new();

    public static JobWatch? Current => current.Value;

    /// <summary>The id the caller holds; a dispatch's own id changes when it fails over.</summary>
    public Guid JobId { get; } = jobId;

    public DispatchDeadline Deadline { get; } = deadline;

    public void Dispatched(RoutableNode node) => dispatched(node);

    public void NodeReported(InferenceJobProgress progress) => reported(progress);

    public static IDisposable Enter(JobWatch watch)
    {
        var previous = current.Value;
        current.Value = watch;
        return new Restore(previous);
    }

    private sealed class Restore(JobWatch? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}

/// <summary>
/// Phase 150: the hub's text jobs. A job is the streamed request <see cref="InferenceCore"/> already knows how to
/// admit, route, queue, fail over and meter — run by the hub instead of by a held connection, with its status kept
/// where a caller, the node and the hub can all update and read it. In memory by default (rule 4): a hub restart loses
/// every job, and a finished one goes after <see cref="JobsOptions.RetentionSeconds"/>. Under <c>Jobs:Persistence=file</c>
/// (157) the record and a succeeded job's answer are written too, and read back here, at construction, before any
/// route can answer a 404 for a job that is about to load.
/// </summary>
public sealed class TextJobRegistry(
    IOptions<JobsOptions> options,
    IRouter router,
    INodeRegistry nodes,
    IDispatcher dispatcher,
    IProviderDispatcher providers,
    Metrics metrics,
    ILogger<TextJobRegistry> logger,
    ShardPeerPublisher? groups = null,
    TimeProvider? time = null,
    ITextJobArchive? archive = null,
    ClusterPeers? peers = null)
{
    // 159: the store, the caps, the archive and the window are the shared book's, as a solo node's are. 160: a member of an
    // active-active cluster is alive while it heartbeats; in standby mode nobody else serves, so nobody else is.
    private readonly TextJobBook book = new(options.Value, archive, time, "hub", message => logger.LogInformation("{Message}", message))
    {
        OwnerAlive = peers is null ? null : owner => peers.Live.Any(peer => string.Equals(peer.Instance, owner, StringComparison.Ordinal))
    };

    private TimeProvider clock => book.Clock;

    /// <summary><c>none</c>, <c>file</c> or <c>postgres</c>, as the console and <c>/api/admin/jobs</c> report it.</summary>
    public string Persistence => book.Persistence;

    public JobsOptions Options => options.Value;

    public bool Enabled => options.Value.Enabled;

    internal (TextJob? Job, TextJobRefusal? Refusal) Submit(
        InferenceCore.ClientContext context,
        string kind,
        string rawJson,
        string model,
        string? conversationKey,
        ProviderSteer steer,
        string dialect = TextJobDialect.Ollama,
        TextJobIdempotency? idempotency = null)
    {
        var (job, refusal, created) = book.Admit(context.Client.Id, kind, model, dialect, idempotency);

        if (job is null || !created)
        {
            // A retry under the same Idempotency-Key is answered with the job it started (v3.119), which already runs.
            return (job, refusal);
        }

        // The kind, the model and the client — never the request (rule 7).
        logger.LogInformation("Accepted {Kind} job {JobId} ({Model}) for client {ClientId}", kind, job.Id, model, context.Client.Id);

        var organisation = OrganisationScope.Current;

        // The job outlives the request that submitted it, so it takes nothing of that request's flow with it but
        // the organisation it is routed in (130), entered again below.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => RunAsync(job, context, rawJson, conversationKey, steer, organisation));
        }

        return (job, null);
    }

    public TextJob? Find(Guid id, string clientId) => book.Find(id, clientId);

    /// <summary>Phase 160: <see cref="Find"/>, or the live cluster member a job runs on that did not answer.</summary>
    public (TextJob? Job, string? RunningOn) Lookup(Guid id, string clientId) => book.Lookup(id, clientId);

    /// <summary>Phase 160: whether this member runs or holds the job, whoever submitted it — memory only, so it costs nothing.</summary>
    public bool Holds(Guid id) => book.Holds(id);

    public IReadOnlyList<TextJob> ForClient(string clientId) => book.ForClient(clientId);

    public IReadOnlyList<TextJob> All() => book.All();

    public (int Queued, int Running, int Finished) Counts() => book.Counts();

    /// <summary>Asks a job to stop. The node is told through the dispatch's own token; the job is cancelled here at once.</summary>
    public bool Cancel(TextJob job) => book.Cancel(job);

    public void Remove(TextJob job) => book.Remove(job);

    public void Sweep() => book.Sweep();

    private void Archive(TextJob job) => book.Archive(job);

    /// <summary>The group a job's model is, as the hub sees it now — which member holds which layers and how far its load is (142 D2).</summary>
    public object? GroupOf(TextJob job)
    {
        if (job.IsTerminal || groups is null)
        {
            return null;
        }

        ShardGroupStatus? status;

        try
        {
            status = groups.GroupStatus().FirstOrDefault(g => string.Equals(g.Name, job.Model, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read the shard groups for job {JobId}", job.Id);
            return null;
        }

        if (status is null)
        {
            return null;
        }

        return new
        {
            name = status.Name,
            head = status.Head,
            ready = status.Ready,
            state = status.Reported?.State,
            why = status.Why ?? status.Reported?.Error,
            members = status.Reported?.Layers is { } layers
                ? layers.Select(l => (object)new { node = l.Name, layers = l.Count, expectMiB = l.ExpectMiB, sentMiB = l.SentMiB }).ToArray()
                : status.Members.Select(m => (object)new { node = m }).ToArray()
        };
    }

    private async Task RunAsync(
        TextJob job,
        InferenceCore.ClientContext context,
        string rawJson,
        string? conversationKey,
        ProviderSteer steer,
        OrganisationScope? organisation)
    {
        var settings = options.Value;
        var cancellation = job.Cancellation.Token;
        var queueUntil = job.CreatedAt.AddSeconds(settings.QueueSeconds);

        var watch = new JobWatch(
            job.Id,
            new DispatchDeadline(
                CapabilityKinds.ForJobKind(job.Kind),
                TimeSpan.FromSeconds(settings.DeadlineSeconds),
                $"{JobsOptions.SectionName}:{nameof(JobsOptions.DeadlineSeconds)}"),
            node =>
            {
                job.Dispatched(node.NodeId, node.Name, clock.GetUtcNow());

                // So a restart from here on says the job was running, and where.
                Archive(job);
            },
            progress => job.NodeReported(progress, clock.GetUtcNow()));

        using var inOrganisation = OrganisationScope.Enter(organisation);
        // Phase 175 D1: what the submitter accepted, not what this flow happened to carry.
        using var consent = Community.CommunityConsent.Enter(context.CommunityAccepted, context.CommunityWord?.Payer, context.CommunityWord?.Unpaid == true);
        // Phase 180: and what they asked to keep at home.
        using var names = Community.CommunityNames.Enter(context.CommunityWord?.Names);
        using var watched = JobWatch.Enter(watch);

        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();

                var outcome = await InferenceCore.DispatchAsync(
                    job.Kind, rawJson, job.Model, stream: true, conversationKey, context,
                    router, nodes, dispatcher, providers, metrics, logger, cancellation, steer);

                if (outcome.IsError)
                {
                    // D4: a 503 is the fleet saying "not now" — full, a group coming back together, an owner not
                    // sharing. A held connection gets it as the answer; a job waits for it to pass.
                    if (outcome.ErrorStatus == StatusCodes.Status503ServiceUnavailable && clock.GetUtcNow() < queueUntil)
                    {
                        job.Waiting(outcome.ErrorMessage, clock.GetUtcNow());
                        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(outcome.RetryAfterSeconds ?? 5, 1, 10)), clock, cancellation);
                        continue;
                    }

                    End(job, TextJobStatus.Failed, outcome.ErrorStatus, "refused", outcome.ErrorMessage, outcome.RetryAfterSeconds);
                    return;
                }

                if (outcome.ServedBy != InferenceCore.ServedByNode)
                {
                    job.ServedOutsideTheFleet(outcome.ServedBy, clock.GetUtcNow());
                }

                if (outcome.Stream is not { } stream)
                {
                    job.Accept(new InferenceChunk(job.Id, outcome.ResponseJson ?? "{}", true), clock.GetUtcNow());
                    End(job, TextJobStatus.Succeeded);
                    return;
                }

                await foreach (var chunk in stream.ReadAllAsync(cancellation))
                {
                    if (job.Accept(chunk, clock.GetUtcNow()) is { } failure)
                    {
                        End(job, TextJobStatus.Failed, failure.Status, "node_error", failure.Message);
                        return;
                    }

                    if (chunk.Done)
                    {
                        End(job, TextJobStatus.Succeeded);
                        return;
                    }
                }

                End(job, TextJobStatus.Failed, StatusCodes.Status502BadGateway, "node_error", "the answer ended before it was finished");
                return;
            }
        }
        catch (OperationCanceledException)
        {
            End(job, TextJobStatus.Cancelled, code: "cancelled", message: "the job was cancelled");
        }
        catch (NodeDisconnectedException)
        {
            // Not retried, as an image job is not (47 D7): part of the answer was already produced and counted.
            End(job, TextJobStatus.Failed, StatusCodes.Status502BadGateway, "node_lost",
                $"node '{job.NodeName ?? job.NodeId}' disappeared while this job was running; it was not retried");
        }
        catch (TimeoutException ex)
        {
            End(job, TextJobStatus.Failed, StatusCodes.Status504GatewayTimeout, "deadline", ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} failed", job.Id);
            End(job, TextJobStatus.Failed, StatusCodes.Status500InternalServerError, "hub_error", ex.Message);
        }
        finally
        {
            job.Cancellation.Dispose();
        }
    }

    private void End(TextJob job, string status, int? errorStatus = null, string? code = null, string? message = null, int? retryAfter = null)
    {
        if (book.End(job, status, errorStatus, code, message, retryAfter))
        {
            logger.LogInformation(
                "{Kind} job {JobId} ({Model}) {Status} after {Seconds:F1} s on {Node}, {Pieces} piece(s)",
                job.Kind, job.Id, job.Model, job.Status, (job.CompletedAt!.Value - job.CreatedAt).TotalSeconds,
                job.NodeName ?? job.ServedBy ?? "(no node)", job.Pieces);
        }
    }
}

public sealed class TextJobSweeper(TextJobRegistry jobs, ILogger<TextJobSweeper> logger) : BackgroundService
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
                logger.LogWarning(ex, "The job sweep failed");
            }
        }
    }
}
