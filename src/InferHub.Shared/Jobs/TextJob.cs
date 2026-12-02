using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Contracts;

namespace InferHub.Shared.Jobs;

/// <summary>Phase 150: a chat or a generate that runs as a job — accepted at once, followed by id, read when it is done.</summary>
public sealed class JobsOptions
{
    public const string SectionName = "Jobs";

    /// <summary>Off answers every <c>/api/jobs</c> route with a 404 naming this key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Jobs the hub holds at once, finished ones included. At the cap the oldest finished job goes; with none finished a submit is a 503.</summary>
    public int MaxJobs { get; set; } = 256;

    /// <summary>Unfinished jobs one client may have. Past it a submit is a 429.</summary>
    public int MaxActivePerClient { get; set; } = 16;

    /// <summary>How long a finished job and its answer are kept — in memory, and under <c>Persistence=file</c> on the disk too, applied again on load.</summary>
    public int RetentionSeconds { get; set; } = 600;

    /// <summary>
    /// Phase 157: <c>none</c> (default — nothing is written, a restart loses every job) or <c>file</c> (a job's record, and a
    /// succeeded job's answer, survive a restart under <see cref="DataDirectory"/> for <see cref="RetentionSeconds"/>). The
    /// request is never written: a job the restart interrupted comes back <c>failed</c> / <c>hub_restarted</c>. Phase 160:
    /// <c>postgres</c>, on a coordinator cluster only — the same, in the cluster's own Postgres, so every member reads it.
    /// </summary>
    public string Persistence { get; set; } = TextJobPersistence.None;

    /// <summary>Where <c>Persistence=file</c> keeps jobs. The image sets <c>/data/jobs</c>.</summary>
    public string DataDirectory { get; set; } = FileTextJobArchive.DefaultDataDirectory;

    /// <summary>How long a job may wait for a fleet that answers 503 (full, a group reassembling, nobody sharing now) before it fails with that 503.</summary>
    public int QueueSeconds { get; set; } = 600;

    /// <summary>The dispatch deadline of a job, in place of <c>Dispatcher:TimeoutSeconds</c> — a job is what a caller submits when the answer takes long.</summary>
    public int DeadlineSeconds { get; set; } = 3600;

    /// <summary>What is wrong with these values, one sentence each. Each host's validator reports them (38 D3: validators stay per host).</summary>
    /// <param name="clusterPostgres">
    /// Phase 160: true on a coordinator that runs as a cluster, the one place <c>postgres</c> means something — its members
    /// share a database. A solo node and a lone coordinator refuse it rather than quietly keeping nothing.
    /// </param>
    public IReadOnlyList<string> Problems(bool clusterPostgres = false)
    {
        var failures = new List<string>();

        void AtLeast(int value, int minimum, string key)
        {
            if (value < minimum)
            {
                failures.Add($"{SectionName}:{key} must be >= {minimum} (got {value}).");
            }
        }

        AtLeast(MaxJobs, 1, nameof(MaxJobs));
        AtLeast(MaxActivePerClient, 1, nameof(MaxActivePerClient));
        AtLeast(RetentionSeconds, 1, nameof(RetentionSeconds));
        AtLeast(QueueSeconds, 0, nameof(QueueSeconds));
        AtLeast(DeadlineSeconds, 1, nameof(DeadlineSeconds));

        // An unknown value must not quietly mean "none": the next restart would drop every job somebody meant to keep.
        if (!TextJobPersistence.IsKnown(Persistence))
        {
            failures.Add($"{SectionName}:{nameof(Persistence)} must be 'none', 'file' or 'postgres' (got '{Persistence}').");
        }
        else if (TextJobPersistence.Normalise(Persistence) == TextJobPersistence.Postgres && !clusterPostgres)
        {
            failures.Add($"{SectionName}:{nameof(Persistence)}=postgres keeps jobs in a coordinator cluster's Postgres "
                + "(Cluster:Enabled and Cluster:ConnectionString); here it is 'none' or 'file'.");
        }

        return failures;
    }
}

public static class TextJobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>Phase 157: the code of a job a restart interrupted. It was not sent again — the hub never wrote down what was asked.</summary>
    public const string HubRestarted = "hub_restarted";

    public static bool IsTerminal(string status) => status is Succeeded or Failed or Cancelled;
}

/// <summary>Phase 157: the shape a job is submitted in and answered in. The node always sees Ollama's (rule 6).</summary>
public static class TextJobDialect
{
    public const string Ollama = "ollama";
    public const string OpenAi = "openai";
}

public static class TextJobStage
{
    /// <summary>At the hub: admission, a place on a node, a group coming together.</summary>
    public const string Waiting = "waiting";

    /// <summary>Sent to a node that has not said it has it yet.</summary>
    public const string Sent = "sent";

    /// <summary>The node has it; its engine has produced nothing yet (loading the model, reading the prompt).</summary>
    public const string Preparing = "preparing";

    public const string Generating = "generating";

    public const string Done = "done";
}

/// <summary>The digests needed to recognize a retry, without keeping the key or request body (v3.119).</summary>
public sealed record TextJobIdempotency(string KeyHash, string RequestHash);

/// <summary>One job. Everything a status shows is a count, a name or a time; the request and the answer are held apart and never logged (rule 7).</summary>
public sealed class TextJob
{
    private readonly object gate = new();
    private readonly StringBuilder text = new();
    private readonly StringBuilder thinking = new();
    private string? toolCallsJson;
    private string? terminalJson;
    private TaskCompletionSource<bool> changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset? firstPieceAt;
    private string? restoredAnswer;

    public TextJob(Guid id, string clientId, string kind, string model, DateTimeOffset now, string dialect = TextJobDialect.Ollama)
    {
        Id = id;
        ClientId = clientId;
        Kind = kind;
        Model = model;
        Dialect = dialect;
        CreatedAt = UpdatedAt = now;
    }

    /// <summary>
    /// Phase 157: a job read back from the archive. A finished one is what it was; one the restart interrupted is
    /// <c>failed</c> / <c>hub_restarted</c> and says why it was not sent again (157 D3).
    /// </summary>
    /// <param name="stoppedOn">
    /// Phase 160: the cluster member that was running it, when another member reads it back — the sentence then names that
    /// member rather than saying this server restarted. The code is <c>hub_restarted</c> either way.
    /// </param>
    public static TextJob Restore(ArchivedTextJob record, string? answerJson, DateTimeOffset now, string? stoppedOn = null)
    {
        var job = new TextJob(record.Id, record.ClientId, record.Kind, record.Model, record.CreatedAt, record.Dialect ?? TextJobDialect.Ollama)
        {
            Idempotency = record.Idempotency,
            StartedAt = record.StartedAt,
            NodeId = record.NodeId,
            NodeName = record.NodeName,
            ServedBy = record.ServedBy,
            Attempts = record.Attempts,
            Pieces = record.Pieces,
            Tokens = record.Tokens,
            TokensPerSecond = record.TokensPerSecond,
            Stage = TextJobStage.Done,
            UpdatedAt = record.CompletedAt ?? now
        };

        if (!TextJobStatus.IsTerminal(record.Status))
        {
            job.Status = TextJobStatus.Failed;
            job.CompletedAt = now;
            job.ErrorStatus = 503;
            job.ErrorCode = TextJobStatus.HubRestarted;
            job.ErrorMessage = (stoppedOn is null
                    ? $"the server restarted while this job was {record.Status}"
                    : $"the coordinator '{stoppedOn}' that ran this job stopped while it was {record.Status}")
                + "; it was not sent again, because the server "
                + (job.Idempotency is null ? "keeps no copy of a request — submit it again"
                    : "keeps no copy of a request — submit it with a new Idempotency-Key to start a new job");
            job.RetryAfterSeconds = 1;
            return job;
        }

        job.Status = record.Status;
        job.CompletedAt = record.CompletedAt ?? now;
        job.ErrorStatus = record.ErrorStatus;
        job.ErrorCode = record.ErrorCode;
        job.ErrorMessage = record.ErrorMessage;
        job.RetryAfterSeconds = record.RetryAfterSeconds;

        if (record.Status == TextJobStatus.Succeeded)
        {
            if (answerJson is null)
            {
                // A record that says succeeded with no answer beside it: the answer is gone, and the job says so.
                job.Status = TextJobStatus.Failed;
                job.ErrorStatus = 410;
                job.ErrorCode = "answer_lost";
                job.ErrorMessage = "the job finished, but its answer could not be read back from the hub's disk";
            }
            else
            {
                job.restoredAnswer = answerJson;
            }
        }

        return job;
    }

    /// <summary>Phase 157: what the archive keeps of this job — names, counts, times, and never the request.</summary>
    public ArchivedTextJob ToArchive()
    {
        lock (gate)
        {
            return new ArchivedTextJob(
                Id, ClientId, Kind, Dialect, Model, CreatedAt, StartedAt, CompletedAt, Status, NodeId, NodeName, ServedBy,
                Attempts, Pieces, Tokens, TokensPerSecond, ErrorStatus, ErrorCode, ErrorMessage, RetryAfterSeconds, Idempotency);
        }
    }

    public Guid Id { get; }
    public string ClientId { get; }
    public string Kind { get; }
    public string Model { get; }
    public string Dialect { get; }
    public DateTimeOffset CreatedAt { get; }
    public TextJobIdempotency? Idempotency { get; init; }

    public string Status { get; private set; } = TextJobStatus.Queued;
    public string Stage { get; private set; } = TextJobStage.Waiting;
    public string? Detail { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string? NodeId { get; private set; }
    public string? NodeName { get; private set; }
    public int Attempts { get; private set; }
    public int Pieces { get; private set; }
    public int? Tokens { get; private set; }
    public double? TokensPerSecond { get; private set; }
    public int? NodePieces { get; private set; }
    public DateTimeOffset? NodeReportedAt { get; private set; }
    public string? ServedBy { get; private set; }
    public int? ErrorStatus { get; private set; }
    public string? ErrorCode { get; private set; }
    public string? ErrorMessage { get; private set; }
    public int? RetryAfterSeconds { get; private set; }
    public int Version { get; private set; }

    public bool IsTerminal => TextJobStatus.IsTerminal(Status);

    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Completes on the next change. Read it, then compare <see cref="Version"/>, then wait.</summary>
    public Task Changed
    {
        get
        {
            lock (gate)
            {
                return changed.Task;
            }
        }
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version++;
        var previous = changed;
        changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult(true);
    }

    public void Waiting(string? why, DateTimeOffset now)
    {
        lock (gate)
        {
            if (IsTerminal)
            {
                return;
            }

            Status = TextJobStatus.Queued;
            Stage = TextJobStage.Waiting;
            Detail = why;
            Touch(now);
        }
    }

    public void Dispatched(string nodeId, string? nodeName, DateTimeOffset now)
    {
        lock (gate)
        {
            if (IsTerminal)
            {
                return;
            }

            Status = TextJobStatus.Running;
            Stage = TextJobStage.Sent;
            Detail = null;
            NodeId = nodeId;
            NodeName = nodeName;
            NodePieces = null;
            NodeReportedAt = null;
            Attempts++;
            StartedAt ??= now;
            Touch(now);
        }
    }

    public void ServedOutsideTheFleet(string servedBy, DateTimeOffset now)
    {
        lock (gate)
        {
            if (IsTerminal)
            {
                return;
            }

            ServedBy = servedBy;

            if (Status == TextJobStatus.Queued)
            {
                // A provider answered: no node, so no dispatch ever said "running".
                Status = TextJobStatus.Running;
                Stage = TextJobStage.Sent;
                Detail = null;
                Attempts++;
                StartedAt ??= now;
            }

            Touch(now);
        }
    }

    public void NodeReported(InferenceJobProgress progress, DateTimeOffset now)
    {
        lock (gate)
        {
            if (IsTerminal || !string.Equals(progress.NodeId, NodeId, StringComparison.Ordinal))
            {
                return;
            }

            NodeReportedAt = now;
            NodePieces = progress.Pieces;

            if (Stage == TextJobStage.Sent)
            {
                Stage = TextJobStage.Preparing;
            }

            if (Stage == TextJobStage.Preparing)
            {
                Detail = progress.Detail;
            }

            Touch(now);
        }
    }

    /// <summary>Takes one piece of the answer. Returns the failure a terminal error piece carries, if it is one.</summary>
    public (int Status, string Message)? Accept(InferenceChunk chunk, DateTimeOffset now)
    {
        string? piece = null;
        string? thought = null;
        string? tools = null;
        (int, string)? failure = null;
        int? evalCount = null;
        long? evalDuration = null;

        try
        {
            using var document = JsonDocument.Parse(chunk.ResponseJson);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    var status = root.TryGetProperty("status", out var s) && s.TryGetInt32(out var code) ? code : (int?)null;
                    failure = (InferenceResult.HttpStatusOf(status),
                        NodeErrorText.Readable(error.ValueKind == JsonValueKind.String ? error.GetString() : error.GetRawText()));
                }
                else if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    piece = StringOf(message, "content");
                    thought = StringOf(message, "thinking");

                    if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0)
                    {
                        tools = calls.GetRawText();
                    }
                }
                else
                {
                    piece = StringOf(root, "response");
                    thought = StringOf(root, "thinking");
                }

                if (root.TryGetProperty("eval_count", out var count) && count.TryGetInt32(out var n))
                {
                    evalCount = n;
                }

                if (root.TryGetProperty("eval_duration", out var duration) && duration.TryGetInt64(out var d))
                {
                    evalDuration = d;
                }
            }
        }
        catch (JsonException)
        {
        }

        lock (gate)
        {
            if (IsTerminal || failure is not null)
            {
                return failure;
            }

            Stage = TextJobStage.Generating;
            Detail = null;

            if (!string.IsNullOrEmpty(piece) || !string.IsNullOrEmpty(thought))
            {
                firstPieceAt ??= now;
                Pieces++;
                text.Append(piece);
                thinking.Append(thought);

                var seconds = (now - firstPieceAt.Value).TotalSeconds;
                TokensPerSecond = seconds >= 1 ? Math.Round(Pieces / seconds, 2) : TokensPerSecond;
            }

            toolCallsJson = tools ?? toolCallsJson;

            if (chunk.Done)
            {
                terminalJson = chunk.ResponseJson;
                Tokens = evalCount;

                if (evalCount is > 0 && evalDuration is > 0)
                {
                    TokensPerSecond = Math.Round(evalCount.Value / (evalDuration.Value / 1e9), 2);
                }
            }

            Touch(now);
            return null;
        }
    }

    public bool Finish(string status, DateTimeOffset now, int? errorStatus = null, string? code = null, string? message = null, int? retryAfter = null)
    {
        lock (gate)
        {
            if (IsTerminal)
            {
                return false;
            }

            Status = status;
            Stage = TextJobStage.Done;
            Detail = null;
            CompletedAt = now;
            ErrorStatus = errorStatus;
            ErrorCode = code;
            ErrorMessage = message;
            RetryAfterSeconds = retryAfter;

            if (status != TextJobStatus.Succeeded)
            {
                // A failed or cancelled job keeps no part of an answer.
                text.Clear();
                thinking.Clear();
                toolCallsJson = terminalJson = null;
            }

            Touch(now);
            return true;
        }
    }

    /// <summary>
    /// The answer as the blocking route would have given it — the terminal piece with the whole text in it — or,
    /// while the job runs, what has arrived so far with <c>done: false</c>.
    /// </summary>
    public string ResultJson()
    {
        lock (gate)
        {
            if (restoredAnswer is not null)
            {
                return restoredAnswer;
            }

            JsonObject root;

            try
            {
                root = terminalJson is null ? [] : JsonNode.Parse(terminalJson) as JsonObject ?? [];
            }
            catch (JsonException)
            {
                root = [];
            }

            root["model"] ??= Model;

            if (Kind == "chat")
            {
                var message = new JsonObject { ["role"] = "assistant", ["content"] = text.ToString() };

                if (thinking.Length > 0)
                {
                    message["thinking"] = thinking.ToString();
                }

                if (toolCallsJson is not null)
                {
                    message["tool_calls"] = JsonNode.Parse(toolCallsJson);
                }

                root["message"] = message;
            }
            else
            {
                root["response"] = text.ToString();

                if (thinking.Length > 0)
                {
                    root["thinking"] = thinking.ToString();
                }
            }

            root["done"] = Status == TextJobStatus.Succeeded;
            return root.ToJsonString();
        }
    }

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Why a submit was not accepted: the status and the sentence.</summary>
public sealed record TextJobRefusal(int Status, string Message, int? RetryAfterSeconds = null, string? Code = null);
