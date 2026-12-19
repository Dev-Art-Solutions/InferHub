using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 178: whether a community node did the work it was paid for. Two checks, both from the hub: a question whose answer the
/// operator knows, sent to each community node now and then (D2), and a share of real answers asked again of one of the operator's
/// own nodes and compared (D3). A node that fails one costs its account everything that still waits for a check, and its turn (D4).
/// </summary>
public sealed partial class CommunityChecks(
    PointsBook book,
    INodeRegistry registry,
    IServiceProvider services,
    IOptions<CommunityOptions> options,
    TimeProvider time,
    ILogger<CommunityChecks> logger) : BackgroundService
{
    /// <summary>Words compared of each answer: enough to tell the work from a stand-in, and a bound on what one check costs.</summary>
    private const int WordsCompared = 2000;

    private static readonly AsyncLocal<bool> asking = new();

    private readonly ConcurrentDictionary<string, DateTimeOffset> nextProbe = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim opinions = new(Math.Max(1, options.Value.Checking.SecondOpinionsAtOnce));
    private long probes, probesPassed, probesFailed, probesUnanswered, opinionsAsked, agreed, disagreed, noOpinion, notAsked;

    private CommunityCheckingOptions Settings => options.Value.Checking;

    /// <summary>Whether answers are checked here at all.</summary>
    public bool Enabled => book.Checking;

    /// <summary>A job the checks send — a known answer, a second opinion — is paid to nobody (D2).</summary>
    public static bool Asking => asking.Value;

    public CheckCounts Counts => new(
        Interlocked.Read(ref probes), Interlocked.Read(ref probesPassed), Interlocked.Read(ref probesFailed), Interlocked.Read(ref probesUnanswered),
        Interlocked.Read(ref opinionsAsked), Interlocked.Read(ref agreed), Interlocked.Read(ref disagreed), Interlocked.Read(ref noOpinion),
        Interlocked.Read(ref notAsked));

    /// <summary>
    /// D3: whether this answer, about to be sent to a community node, is one asked again. Only what two honest machines answer alike:
    /// an embedding always, text only when the request asked for the most likely words (temperature 0).
    /// </summary>
    public bool Chooses(string kind, string requestJson) =>
        Enabled
        && Settings.SecondOpinionShare > 0
        && (kind == "embed" || ((kind is "chat" or "generate") && Greedy(requestJson)))
        && Random.Shared.NextDouble() < Settings.SecondOpinionShare;

    /// <summary>D3: an answer that arrived and was paid, asked again on one of the operator's nodes. Never waits for it.</summary>
    public void Review(SecondOpinion opinion)
    {
        if (!opinions.Wait(0))
        {
            // Rather than queue on the operator's machines: the next answer will be chosen as likely as this one was.
            Interlocked.Increment(ref notAsked);
            return;
        }

        // Its own flow: nothing of the request that was served — its consent, its organisation, its watch — goes with the check.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await AskAgainAsync(opinion, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    opinions.Release();
                }
            });
        }
    }

    internal async Task AskAgainAsync(SecondOpinion opinion, CancellationToken cancellationToken)
    {
        RoutableNode? referee;

        // Without the sender's word the registry finds only the operator's own nodes: the one that answers is the one trusted.
        using (CommunityConsent.Enter(false))
        {
            referee = registry.FindNodesWithModel(opinion.Model, CapabilityKinds.ForJobKind(opinion.Kind))
                .FirstOrDefault(n => n.ConnectionId != opinion.ConnectionId);
        }

        if (referee is null)
        {
            Interlocked.Increment(ref noOpinion);
            return;
        }

        Interlocked.Increment(ref opinionsAsked);
        double? agreement;

        try
        {
            // An answer still waits for its check for this long; a second opinion that comes later cannot take it back.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(Settings.UncheckedMinutes));
            InferenceResult result;

            using (Ask())
            {
                result = await Dispatcher.DispatchAsync(referee, new InferenceJob(Guid.NewGuid(), opinion.Kind, Blocking(opinion.Kind, opinion.RequestJson)), deadline.Token)
                    .ConfigureAwait(false);
            }

            agreement = result.Success ? Agreement(opinion.Kind, opinion.Answer, result.ResponseJson) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation(ex, "A second opinion on {Model} from {Referee} gave no answer; the community answer stays unchecked", opinion.Model, referee.NodeId);
            agreement = null;
        }

        if (agreement is not { } value)
        {
            Interlocked.Increment(ref noOpinion);
            return;
        }

        var threshold = opinion.Kind == "embed" ? Settings.EmbedAgreement : Settings.TextAgreement;

        if (value >= threshold)
        {
            Interlocked.Increment(ref agreed);
            return;
        }

        Interlocked.Increment(ref disagreed);
        Fail(opinion.Accounts, $"a second opinion on {opinion.Model} ({opinion.Kind}) agreed {value:0.00}, under {threshold:0.00}");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled || Settings.KnownAnswers.Count == 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);

        do
        {
            try
            {
                await ProbeAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Asking community nodes their known-answer questions failed; tried again on the next tick");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>
    /// D2: each community node that holds a model with a known answer is asked one about every <c>ProbeMinutes</c> — at a time drawn
    /// for it, so they are not all asked in the same minute. <paramref name="force"/> asks every one now.
    /// </summary>
    public async Task ProbeAsync(bool force, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var community = registry.Snapshot(now)
            .Where(n => n.Community is not null && n.Sealed is not true && AccountId.Normalize(n.Community.Account) is not null)
            .ToDictionary(n => n.ConnectionId, StringComparer.Ordinal);
        var due = new Dictionary<string, (RoutableNode Node, List<CommunityKnownAnswer> Known)>(StringComparer.Ordinal);

        foreach (var known in Settings.KnownAnswers)
        {
            // The serving question, with a yes: a node benched, paused or over its cap is not asked either.
            using (CommunityConsent.Enter(true))
            {
                foreach (var node in registry.FindNodesWithModel(known.Model.Trim(), CapabilityKinds.Chat).Where(n => community.ContainsKey(n.ConnectionId)))
                {
                    if (!due.TryGetValue(node.ConnectionId, out var entry))
                    {
                        due[node.ConnectionId] = entry = (node, []);
                    }

                    entry.Known.Add(known);
                }
            }
        }

        var asked = new List<Task>();
        var minutes = Settings.ProbeMinutes;

        foreach (var (connection, (node, known)) in due)
        {
            var next = nextProbe.GetOrAdd(connection, _ => now.AddMinutes(minutes * Random.Shared.NextDouble()));

            if (!force && now < next)
            {
                continue;
            }

            nextProbe[connection] = now.AddMinutes(minutes * (0.5 + Random.Shared.NextDouble()));
            var account = AccountId.Normalize(community[connection].Community!.Account)!;
            asked.Add(AskKnownAsync(node, account, known[Random.Shared.Next(known.Count)], cancellationToken));
        }

        foreach (var gone in nextProbe.Keys.Where(c => !community.ContainsKey(c)).ToArray())
        {
            nextProbe.TryRemove(gone, out _);
        }

        await Task.WhenAll(asked).ConfigureAwait(false);
    }

    private async Task AskKnownAsync(RoutableNode node, string account, CommunityKnownAnswer known, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref probes);
        var body = JsonSerializer.Serialize(new
        {
            model = known.Model.Trim(),
            messages = new[] { new { role = "user", content = known.Prompt } },
            stream = false,
            options = new { temperature = 0 }
        });
        InferenceResult result;

        try
        {
            using (Ask())
            {
                result = await Dispatcher.DispatchAsync(node, new InferenceJob(Guid.NewGuid(), "chat", body), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Busy, gone, slow: no verdict. A node that answers nothing earns nothing either.
            logger.LogInformation("Community node {NodeId} did not answer a known-answer question for {Model}: {Reason}", node.NodeId, known.Model, ex.Message);
            Interlocked.Increment(ref probesUnanswered);
            return;
        }

        if (!result.Success)
        {
            Interlocked.Increment(ref probesUnanswered);
            return;
        }

        // Generous on purpose: an honest node loses what it earned if this is wrong, so any one of the words, in either part of the answer.
        // Whole words: "42" is not found in "142".
        var said = " " + Normalize(AnswerText(result.ResponseJson, withThinking: true)) + " ";

        if (known.Expect.Any(e => Normalize(e) is { Length: > 0 } expected && said.Contains(" " + expected + " ", StringComparison.Ordinal)))
        {
            Interlocked.Increment(ref probesPassed);
            return;
        }

        Interlocked.Increment(ref probesFailed);
        Fail([account], $"a known-answer question for {known.Model.Trim()} was answered without what it expects");
    }

    /// <summary>D4: every account the answer paid loses what still waits for its check, and its turn.</summary>
    private void Fail(IEnumerable<string> accounts, string reason)
    {
        foreach (var account in accounts.Distinct(StringComparer.Ordinal))
        {
            var dropped = book.Forfeit(account, reason);
            logger.LogWarning(
                "Community account {Account} failed a check ({Reason}): {Dropped} unchecked micro-points dropped, and no community work for {Minutes} minutes",
                account, reason, dropped, Settings.BenchMinutes);
        }
    }

    private IDispatcher Dispatcher => services.GetRequiredService<IDispatcher>();

    private static IDisposable Ask()
    {
        var previous = asking.Value;
        asking.Value = true;
        return new Restore(previous);
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => asking.Value = previous;
    }

    // ------------------------------------------------------------------ comparing

    /// <summary>D3: the request asked for the most likely words — Ollama's <c>options.temperature</c> or OpenAI's <c>temperature</c> at 0.</summary>
    internal static bool Greedy(string requestJson)
    {
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;

            static bool Zero(JsonElement element) =>
                element.ValueKind == JsonValueKind.Object && element.TryGetProperty("temperature", out var value)
                && value.ValueKind == JsonValueKind.Number && value.GetDouble() == 0;

            return root.ValueKind == JsonValueKind.Object && (Zero(root) || (root.TryGetProperty("options", out var o) && Zero(o)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The same request, answered in one piece: the referee is waited for, not streamed.</summary>
    internal static string Blocking(string kind, string requestJson)
    {
        if (kind == "embed" || JsonNode.Parse(requestJson) is not JsonObject request)
        {
            return requestJson;
        }

        request["stream"] = false;
        return request.ToJsonString();
    }

    /// <summary>How alike two answers are, from 0 to 1; null when the referee's cannot be read.</summary>
    internal static double? Agreement(string kind, string nodeAnswer, string? refereeJson)
    {
        if (string.IsNullOrEmpty(refereeJson))
        {
            return null;
        }

        if (kind != "embed")
        {
            return Overlap(nodeAnswer, AnswerText(refereeJson, withThinking: false));
        }

        if (Vectors(refereeJson) is not { Count: > 0 } theirs)
        {
            return null;
        }

        // An answer the node was paid for that holds no vectors, or not as many, agrees with nothing.
        if (Vectors(nodeAnswer) is not { } ours || ours.Count != theirs.Count)
        {
            return 0;
        }

        return ours.Zip(theirs, Cosine).Min();
    }

    /// <summary>The words two answers share, counted with repeats, over the words of both (Dice). Two empty answers agree.</summary>
    internal static double Overlap(string a, string b)
    {
        var ours = Words(a);
        var theirs = Words(b);

        if (ours.Count + theirs.Count == 0)
        {
            return 1;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var word in theirs)
        {
            counts[word] = counts.GetValueOrDefault(word) + 1;
        }

        var shared = 0;

        foreach (var word in ours)
        {
            if (counts.GetValueOrDefault(word) > 0)
            {
                counts[word]--;
                shared++;
            }
        }

        return 2.0 * shared / (ours.Count + theirs.Count);
    }

    internal static double Cosine(double[] a, double[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
        {
            return 0;
        }

        double dot = 0, na = 0, nb = 0;

        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    /// <summary>Ollama's <c>embeddings</c> (one per input) or the older <c>embedding</c>.</summary>
    internal static List<double[]>? Vectors(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            static double[]? Read(JsonElement element) =>
                element.ValueKind == JsonValueKind.Array && element.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number)
                    ? element.EnumerateArray().Select(v => v.GetDouble()).ToArray()
                    : null;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("embeddings", out var many) && many.ValueKind == JsonValueKind.Array)
            {
                var vectors = many.EnumerateArray().Select(Read).ToList();
                return vectors.Any(v => v is null) ? null : vectors.Select(v => v!).ToList();
            }

            return root.TryGetProperty("embedding", out var one) && Read(one) is { } single ? [single] : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What an Ollama-shaped answer said: <c>message.content</c> or <c>response</c>, and its thinking when asked.</summary>
    internal static string AnswerText(string? json, bool withThinking)
    {
        if (string.IsNullOrEmpty(json))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var text = new StringBuilder();

            void Add(JsonElement element, string name)
            {
                if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    text.Append(value.GetString()).Append(' ');
                }
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return "";
            }

            Add(root, "response");

            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                Add(message, "content");

                if (withThinking)
                {
                    Add(message, "thinking");
                }
            }

            if (withThinking)
            {
                Add(root, "thinking");
            }

            return text.ToString();
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static List<string> Words(string text) =>
        WordPattern().Matches(text).Take(WordsCompared).Select(m => m.Value.ToLowerInvariant()).ToList();

    private static string Normalize(string text) => string.Join(' ', Words(text));

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordPattern();
}

/// <summary>Phase 178 D3: one paid community answer, kept in memory only while it is asked again. Never written anywhere.</summary>
/// <param name="Answer">The text the node answered, or for an embedding the whole answer.</param>
/// <param name="Accounts">Every account the answer paid.</param>
public sealed record SecondOpinion(string Kind, string Model, string RequestJson, string Answer, string ConnectionId, IReadOnlyList<string> Accounts);

/// <summary>Phase 178: how many checks were made since the coordinator started — counts, never what was asked.</summary>
public sealed record CheckCounts(
    long Probes, long ProbesPassed, long ProbesFailed, long ProbesUnanswered,
    long SecondOpinions, long Agreed, long Disagreed, long NoOpinion, long NotAsked);
