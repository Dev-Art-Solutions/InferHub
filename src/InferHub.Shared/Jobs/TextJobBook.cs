using System.Collections.Concurrent;

namespace InferHub.Shared.Jobs;

/// <summary>
/// Phase 159: the jobs a host holds — the coordinator's (150) and, since 159, a solo node's — with the caps, the archive
/// (157), the window and the cancel, written once. What runs a job is each host's own: the hub sends it through
/// <c>InferenceCore</c>, a solo node to its own engine. So "how long is an answer kept" and "what does a restart do to a
/// job" cannot have two answers (46 D6's parity by construction, for jobs).
/// </summary>
/// <remarks>
/// A plain class (rule 2): it logs through two delegates the host passes, as <c>IVectorLog</c> does (38 D3).
/// </remarks>
public sealed class TextJobBook
{
    private readonly ConcurrentDictionary<Guid, TextJob> jobs;
    private readonly object admit = new();
    private readonly ITextJobArchive store;
    private readonly TimeProvider clock;
    private readonly string host;
    private readonly Action<string>? info;
    private DateTimeOffset lastExpired = DateTimeOffset.MinValue;

    /// <param name="host">What this host calls itself in a refusal ("hub", "node").</param>
    public TextJobBook(JobsOptions options, ITextJobArchive? archive, TimeProvider? time, string host, Action<string>? info = null)
    {
        Options = options;
        store = archive ?? NoTextJobArchive.Instance;
        clock = time ?? TimeProvider.System;
        this.host = host;
        this.info = info;
        jobs = Restore();
    }

    public JobsOptions Options { get; }

    public TimeProvider Clock => clock;

    /// <summary><c>none</c>, <c>file</c> or (160) <c>postgres</c>, as a listing reports it.</summary>
    public string Persistence => store.Shared ? TextJobPersistence.Postgres : store.Enabled ? TextJobPersistence.File : TextJobPersistence.None;

    /// <summary>
    /// Phase 160 D3: whether the cluster member named by a shared record is alive now. Its unfinished job is then its own to
    /// answer for; one whose member is gone is failed here. Unset (a lone host): nobody else is alive.
    /// </summary>
    public Func<string, bool>? OwnerAlive { get; set; }

    /// <summary>
    /// 157 D2: the window is applied on load, before the first request — a host that was down for a day never serves an
    /// answer older than <see cref="JobsOptions.RetentionSeconds"/>, and its files go as it reads them. The cap is applied
    /// again too. A job the restart interrupted is written back as what it now is, <c>failed</c> / <c>hub_restarted</c>.
    /// </summary>
    private ConcurrentDictionary<Guid, TextJob> Restore()
    {
        var restored = new ConcurrentDictionary<Guid, TextJob>();

        if (!store.Enabled)
        {
            return restored;
        }

        var now = clock.GetUtcNow();
        var cutoff = now.AddSeconds(-Options.RetentionSeconds);
        int expired = 0, interrupted = 0;
        var kept = new List<TextJob>();

        foreach (var record in store.Load())
        {
            if (TextJobStatus.IsTerminal(record.Status) && (record.CompletedAt ?? record.CreatedAt) < cutoff)
            {
                store.Delete(record.Id);
                expired++;
                continue;
            }

            var answer = record.Status == TextJobStatus.Succeeded ? store.ReadAnswer(record.Id) : null;
            var job = TextJob.Restore(record, answer, now);

            if (job.Status != record.Status)
            {
                store.Save(job.ToArchive(), null);
                interrupted += job.ErrorCode == TextJobStatus.HubRestarted ? 1 : 0;
            }

            kept.Add(job);
        }

        // The newest MaxJobs, as a full host would have kept them.
        foreach (var job in kept.OrderByDescending(j => j.CompletedAt ?? j.CreatedAt).Skip(Options.MaxJobs))
        {
            store.Delete(job.Id);
            expired++;
        }

        foreach (var job in kept.OrderByDescending(j => j.CompletedAt ?? j.CreatedAt).Take(Options.MaxJobs))
        {
            restored[job.Id] = job;
        }

        if (restored.Count + expired > 0)
        {
            info?.Invoke($"Read back {restored.Count} text job(s) from the archive ({interrupted} interrupted by the restart and failed, "
                + $"not sent again); {expired} past the window or the cap deleted");
        }

        return restored;
    }

    /// <summary>Writes what the job is now, with its answer if it succeeded. A job no longer held is not written back.</summary>
    public void Archive(TextJob job)
    {
        if (!store.Enabled)
        {
            return;
        }

        // Under the admission lock (v3.119): a removal and a late write must not race a deleted job back onto the disk.
        lock (admit)
        {
            if (jobs.ContainsKey(job.Id))
            {
                var record = job.ToArchive();
                store.Save(record, record.Status == TextJobStatus.Succeeded ? job.ResultJson() : null);
            }
        }
    }

    /// <summary>
    /// Admits a job under the caps and writes it on arrival (157 D3: without the request). The caller starts it only when
    /// <c>Created</c>: a retry with the same <c>Idempotency-Key</c> and the same request is answered with the job it
    /// started (v3.119), a different request under that key is a 409.
    /// </summary>
    public (TextJob? Job, TextJobRefusal? Refusal, bool Created) Admit(
        string clientId, string kind, string model, string dialect, TextJobIdempotency? idempotency = null)
    {
        var now = clock.GetUtcNow();
        TextJob job;

        lock (admit)
        {
            if (idempotency is not null)
            {
                var existing = jobs.Values.FirstOrDefault(j => j.ClientId == clientId && j.Idempotency?.KeyHash == idempotency.KeyHash);

                if (existing is not null)
                {
                    if (existing.CompletedAt is { } completed && completed < now.AddSeconds(-Options.RetentionSeconds))
                    {
                        Remove(existing);
                    }
                    else
                    {
                        return existing.Idempotency == idempotency
                            ? (existing, null, false)
                            : (null, new TextJobRefusal(409, "this Idempotency-Key was already used for a different text job request",
                                Code: "idempotency_key_conflict"), false);
                    }
                }
            }

            var mine = jobs.Values.Count(j => !j.IsTerminal && j.ClientId == clientId);

            if (mine >= Options.MaxActivePerClient)
            {
                return (null, new TextJobRefusal(
                    429,
                    $"this client already has {mine} unfinished jobs ({JobsOptions.SectionName}:{nameof(JobsOptions.MaxActivePerClient)}); "
                    + "wait for one to finish or cancel one",
                    5), false);
            }

            if (jobs.Count >= Options.MaxJobs)
            {
                var oldest = jobs.Values.Where(j => j.IsTerminal).OrderBy(j => j.CompletedAt).FirstOrDefault();

                if (oldest is null)
                {
                    return (null, new TextJobRefusal(
                        503,
                        $"the {host} holds {jobs.Count} unfinished jobs ({JobsOptions.SectionName}:{nameof(JobsOptions.MaxJobs)})",
                        15), false);
                }

                Remove(oldest);
            }

            job = new TextJob(Guid.NewGuid(), clientId, kind, model, now, dialect) { Idempotency = idempotency };
            jobs[job.Id] = job;

            // Recorded before a concurrent retry can be answered with its id.
            Archive(job);
        }

        return (job, null, true);
    }

    public TextJob? Find(Guid id, string clientId) => Lookup(id, clientId).Job;

    /// <summary>
    /// <see cref="Find"/>, and (160) when the job is not here but runs on a cluster member that is alive, that member's name —
    /// so the caller hears "try again" rather than the 404 of a job that never existed.
    /// </summary>
    public (TextJob? Job, string? RunningOn) Lookup(Guid id, string clientId)
    {
        if (jobs.TryGetValue(id, out var job))
        {
            return (job.ClientId == clientId ? job : null, null);
        }

        return store.Shared ? Adopt(id, clientId) : (null, null);
    }

    /// <summary>Phase 160: whether this host holds the job in memory, whoever submitted it — the cluster's "is it here" question.</summary>
    public bool Holds(Guid id) => jobs.ContainsKey(id);

    /// <summary>
    /// Phase 160 D3: a job this host does not hold, read from the shared archive. A finished one is served from there (its
    /// window applied, as on load); an unfinished one whose member is gone was interrupted, and is failed — only if it is still
    /// unfinished when the write lands, so a member that finished it meanwhile is believed. Either is then held here.
    /// </summary>
    private (TextJob? Job, string? RunningOn) Adopt(Guid id, string clientId)
    {
        // Twice at most: the second read is the record a member that just finished the job wrote.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (store.Find(id) is not { } found || found.Job.ClientId != clientId)
            {
                return (null, null);
            }

            var record = found.Job;
            var now = clock.GetUtcNow();

            if (TextJobStatus.IsTerminal(record.Status))
            {
                if ((record.CompletedAt ?? record.CreatedAt) < now.AddSeconds(-Options.RetentionSeconds))
                {
                    store.Delete(id);
                    return (null, null);
                }

                return (Hold(TextJob.Restore(record, found.AnswerJson, now)), null);
            }

            if (OwnerAlive?.Invoke(found.Owner) == true)
            {
                // Running on a member that is alive: it answers for its job (the cluster passes the request there). Reaching
                // here means it did not answer just now — its heartbeat is younger than the lease, so it is not gone yet.
                return (null, found.Owner);
            }

            var failed = TextJob.Restore(record, null, now, stoppedOn: found.Owner);

            if (store.FailIfUnfinished(failed.ToArchive()))
            {
                info?.Invoke($"Text job {id} was {record.Status} on '{found.Owner}', which is gone; failed it here, not sent again");
                return (Hold(failed), null);
            }
        }

        return (null, null);

        TextJob Hold(TextJob job)
        {
            lock (admit)
            {
                return jobs.GetOrAdd(job.Id, job);
            }
        }
    }

    public IReadOnlyList<TextJob> ForClient(string clientId) =>
        jobs.Values.Where(j => j.ClientId == clientId).OrderByDescending(j => j.CreatedAt).ToArray();

    public IReadOnlyList<TextJob> All() => jobs.Values.OrderByDescending(j => j.CreatedAt).ToArray();

    public (int Queued, int Running, int Finished) Counts()
    {
        int queued = 0, running = 0, finished = 0;

        foreach (var job in jobs.Values)
        {
            switch (job.Status)
            {
                case TextJobStatus.Queued: queued++; break;
                case TextJobStatus.Running: running++; break;
                default: finished++; break;
            }
        }

        return (queued, running, finished);
    }

    /// <summary>Ends a job and writes what it is. False when it had already ended.</summary>
    public bool End(TextJob job, string status, int? errorStatus = null, string? code = null, string? message = null, int? retryAfter = null)
    {
        if (!job.Finish(status, clock.GetUtcNow(), errorStatus, code, message, retryAfter))
        {
            return false;
        }

        Archive(job);
        return true;
    }

    /// <summary>Asks a job to stop: it is cancelled here at once, and whatever runs it is told through its token.</summary>
    public bool Cancel(TextJob job)
    {
        if (!End(job, TextJobStatus.Cancelled, code: "cancelled", message: "the job was cancelled"))
        {
            return false;
        }

        try
        {
            job.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return true;
    }

    public void Remove(TextJob job)
    {
        lock (admit)
        {
            if (!jobs.TryRemove(job.Id, out _))
            {
                return;
            }

            store.Delete(job.Id);
        }

        // No longer held, so the cancel's write does not bring it back.
        if (!job.IsTerminal)
        {
            Cancel(job);
        }
    }

    public void Sweep()
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddSeconds(-Options.RetentionSeconds);

        // 160: a shared archive also holds jobs of members that stopped, which nobody else sweeps. Once a minute is enough for a
        // window measured in minutes, and keeps a database round trip off every five-second tick.
        if (store.Shared && now - lastExpired >= TimeSpan.FromMinutes(1))
        {
            lastExpired = now;
            var expired = store.Expire(cutoff, cutoff.AddSeconds(-(Options.QueueSeconds + Options.DeadlineSeconds)));

            if (expired > 0)
            {
                info?.Invoke($"Deleted {expired} text job(s) from the shared archive past the window");
            }
        }

        foreach (var job in jobs.Values)
        {
            if (job is { IsTerminal: true, CompletedAt: { } completed } && completed < cutoff)
            {
                Remove(job);
            }
        }
    }
}
