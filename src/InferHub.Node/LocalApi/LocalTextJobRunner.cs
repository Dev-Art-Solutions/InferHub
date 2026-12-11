using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using InferHub.Shared.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 159: text jobs on a node with no coordinator — the same <c>/api/jobs</c> and <c>/v1/jobs</c>, the same
/// <see cref="TextJobBook"/> (caps, archive, window) and the same <see cref="TextJobWire"/> as the hub's. What runs a job
/// is the node's own: its engine, behind its own slot gate (37 D9), where the hub's is <c>InferenceCore</c>.
/// </summary>
public sealed class LocalTextJobRunner
{
    /// <summary>Solo has no tenancy (38 D9), so every job belongs to one owner — kept as a key so the shape is the hub's.</summary>
    public const string SoloClient = "solo";

    private readonly TextJobBook book;
    private readonly InferenceExecutor executor;
    private readonly LocalConcurrencyGate? gate;
    private readonly LocalModelNames? names;
    private readonly INodeIdentity identity;
    private readonly NodeOptions node;
    private readonly ILogger<LocalTextJobRunner> logger;

    public LocalTextJobRunner(
        IOptions<JobsOptions> options,
        InferenceExecutor executor,
        INodeIdentity identity,
        IOptions<NodeOptions> node,
        ILogger<LocalTextJobRunner> logger,
        ITextJobArchive? archive = null,
        LocalConcurrencyGate? gate = null,
        TimeProvider? time = null,
        LocalModelNames? names = null)
    {
        this.executor = executor;
        this.gate = gate;
        this.names = names;
        this.identity = identity;
        this.node = node.Value;
        this.logger = logger;
        book = new TextJobBook(options.Value, archive, time, "node", message => logger.LogInformation("{Message}", message));
    }

    public JobsOptions Options => book.Options;

    public bool Enabled => book.Options.Enabled;

    public string Persistence => book.Persistence;

    public (TextJob? Job, TextJobRefusal? Refusal) Submit(TextJobSubmission submission, TextJobIdempotency? idempotency = null)
    {
        var (job, refusal, created) = book.Admit(SoloClient, submission.Kind, submission.Model, submission.Dialect, idempotency);

        if (job is null || !created)
        {
            // A retry under the same Idempotency-Key is answered with the job it started, which already runs (v3.119).
            return (job, refusal);
        }

        // The kind and the model — never the request (rule 7).
        logger.LogInformation("Accepted {Kind} job {JobId} ({Model})", job.Kind, job.Id, job.Model);

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => RunAsync(job, submission.RawJson));
        }

        return (job, null);
    }

    public TextJob? Find(Guid id) => book.Find(id, SoloClient);

    public IReadOnlyList<TextJob> All() => book.ForClient(SoloClient);

    public (int Queued, int Running, int Finished) Counts() => book.Counts();

    public bool Cancel(TextJob job) => book.Cancel(job);

    public void Remove(TextJob job) => book.Remove(job);

    public void Sweep() => book.Sweep();

    private async Task RunAsync(TextJob job, string rawJson)
    {
        var settings = book.Options;
        var clock = book.Clock;
        var cancellation = job.Cancellation.Token;
        var queueUntil = job.CreatedAt.AddSeconds(settings.QueueSeconds);
        IDisposable? slot = null;

        // The job's own clock (150 D5), in place of anything the request route would have had.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(settings.DeadlineSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);

        try
        {
            // 150 D4 on a node: a full gate is the node saying "not now", so the job waits for a slot as the hub's waits
            // out a 503 — and fails with that 503 once Jobs:QueueSeconds is spent.
            while (gate is not null)
            {
                slot = await gate.TryEnterAsync(linked.Token);

                if (slot is not null)
                {
                    break;
                }

                if (clock.GetUtcNow() >= queueUntil)
                {
                    End(job, TextJobStatus.Failed, 503, "refused",
                        $"all {gate.Capacity} of this node's slots stayed busy for {settings.QueueSeconds} s "
                        + $"({JobsOptions.SectionName}:{nameof(JobsOptions.QueueSeconds)})", gate.RetryAfterSeconds);
                    return;
                }

                job.Waiting($"all {gate.Capacity} of this node's slots are busy (Node:MaxConcurrency)", clock.GetUtcNow());
            }

            job.Dispatched(identity.GetOrCreateNodeId(), node.Name, clock.GetUtcNow());
            book.Archive(job);

            // Phase 171: chosen when the job runs, not when it was accepted; its record keeps the name it was submitted with.
            var model = names is null ? job.Model : await names.ResolveAsync(job.Model, job.Kind, linked.Token);
            var aliased = !string.Equals(model, job.Model, StringComparison.Ordinal);
            var chunks = executor.StreamAsync(
                new InferenceJob(job.Id, job.Kind, aliased ? InferHub.Shared.Models.ModelNameJson.Set(rawJson, model) : rawJson), linked.Token);

            await foreach (var chunk in aliased ? LocalModelNames.Renamed(chunks, job.Model, linked.Token) : chunks)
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

            End(job, TextJobStatus.Failed, 502, "node_error", "the answer ended before it was finished");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            End(job, TextJobStatus.Failed, 504, "deadline",
                $"the job ran past {settings.DeadlineSeconds} s ({JobsOptions.SectionName}:{nameof(JobsOptions.DeadlineSeconds)})");
        }
        catch (OperationCanceledException)
        {
            End(job, TextJobStatus.Cancelled, code: "cancelled", message: "the job was cancelled");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} failed", job.Id);
            End(job, TextJobStatus.Failed, 500, "node_error", ex.Message);
        }
        finally
        {
            slot?.Dispose();
            job.Cancellation.Dispose();
        }
    }

    private void End(TextJob job, string status, int? errorStatus = null, string? code = null, string? message = null, int? retryAfter = null)
    {
        if (book.End(job, status, errorStatus, code, message, retryAfter))
        {
            logger.LogInformation(
                "{Kind} job {JobId} ({Model}) {Status} after {Seconds:F1} s, {Pieces} piece(s)",
                job.Kind, job.Id, job.Model, job.Status, (job.CompletedAt!.Value - job.CreatedAt).TotalSeconds, job.Pieces);
        }
    }
}

public sealed class LocalTextJobSweeper(LocalTextJobRunner jobs) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            jobs.Sweep();
        }
    }
}

/// <summary>The node's half of rule 2's pattern: the shared options' own check, reported by a host validator.</summary>
public sealed class LocalJobsOptionsValidator : IValidateOptions<JobsOptions>
{
    public ValidateOptionsResult Validate(string? name, JobsOptions options) =>
        options.Problems() is { Count: > 0 } failures ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
}
