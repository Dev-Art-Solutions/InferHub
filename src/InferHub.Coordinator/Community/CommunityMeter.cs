using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 175: what an answer earned and for whom. The dispatcher opens a <see cref="CommunityWork"/> when a job goes to a node
/// that can earn, shows it every piece of the answer and closes it with the last — so a job is paid once, for an answer that arrived.
/// </summary>
public sealed class CommunityMeter(
    PointsBook book, INodeRegistry registry, IOptions<CommunityOptions> options, ShardContribution? groups = null, CommunityChecks? checks = null)
{
    /// <summary>The kinds that have a rate. The registry sends a community node nothing else.</summary>
    public static bool Pays(string? capability) =>
        capability is null
        || string.Equals(capability, CapabilityKinds.Chat, StringComparison.OrdinalIgnoreCase)
        || string.Equals(capability, CapabilityKinds.Embed, StringComparison.OrdinalIgnoreCase);

    public CommunityWork? Begin(RoutableNode node, InferenceJob job, string? model)
    {
        // Phase 178 D2: a question the checks ask is paid to nobody, and costs nobody anything.
        if (!book.Enabled || CommunityChecks.Asking || string.IsNullOrWhiteSpace(model) || CapabilityKinds.ForJobKind(job.Kind) is not { } capability || !Pays(capability))
        {
            return null;
        }

        var earners = Earners(node, model);

        if (earners.Count == 0)
        {
            return null;
        }

        var requestBytes = Encoding.UTF8.GetByteCount(job.RequestJson);

        // Phase 178 D3: chosen before it is sent, so the answer is kept as it arrives — only for the few that are asked again.
        var opinion = checks?.Chooses(job.Kind, job.RequestJson) == true ? new Asked(checks, job.RequestJson, node.ConnectionId) : null;

        if (!book.Spending)
        {
            return new CommunityWork(this, job.Kind, model, requestBytes, earners, null, opinion);
        }

        // Phase 177 D2: the most this can cost, held before it is sent. The registry sends nothing to a community node without a
        // payer here, so a missing one is a path that skipped it — refused, never answered for free.
        var payer = CommunityConsent.Payer
            ?? throw new PointsShortException($"this coordinator charges points for community work, and this request carries no {CommunityConsent.PointsHeader}");
        var generated = capability == CapabilityKinds.Embed ? 0 : GeneratedAskedFor(job.RequestJson) ?? options.Value.Spending.GeneratedTokensHeld;
        var share = earners.Sum(e => e.Share);
        var most = Math.Max(1, options.Value.Rates.MicroPoints(model, requestBytes, generated, share));

        if (book.Hold(payer, most, out var available) is not { } hold)
        {
            throw new PointsShortException(
                $"account {payer} has {available / (decimal)PointsChain.MicroPerPoint} points to spend, and this request holds up to "
                + $"{most / (decimal)PointsChain.MicroPerPoint} for model '{model}' ({generated} generated tokens; ask for fewer with max_tokens or num_predict)");
        }

        return new CommunityWork(this, job.Kind, model, requestBytes, earners, new CommunityHold(hold, most, payer), opinion);
    }

    /// <summary>What the request itself caps the answer at: Ollama's <c>options.num_predict</c>, or OpenAI's names for it.</summary>
    internal static long? GeneratedAskedFor(string requestJson)
    {
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            static long? Positive(JsonElement element, string name) =>
                element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count > 0
                    ? count
                    : null;

            return (root.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Object ? Positive(options, "num_predict") : null)
                ?? Positive(root, "max_completion_tokens") ?? Positive(root, "max_tokens");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>D6: a running group's workers by the layers each holds; any other model is the node's own. Only community nodes with an account earn.</summary>
    private List<(string Account, decimal Share)> Earners(RoutableNode node, string model)
    {
        var nodes = registry.Snapshot(DateTimeOffset.UtcNow);
        var earners = new List<(string Account, decimal Share)>();

        void Add(NodeSnapshot? worker, decimal share)
        {
            if (worker is { Sealed: not true, Community: { } community } && AccountId.Normalize(community.Account) is { } account && share > 0)
            {
                earners.Add((account, share));
            }
        }

        if (groups?.SharesOf(node.NodeId, model) is { Count: > 0 } shares)
        {
            foreach (var (nodeId, share) in shares)
            {
                Add(nodes.FirstOrDefault(n => string.Equals(n.NodeId, nodeId, StringComparison.OrdinalIgnoreCase)), share);
            }
        }
        else
        {
            Add(nodes.FirstOrDefault(n => n.ConnectionId == node.ConnectionId), 1m);
        }

        return earners;
    }

    internal void Pay(string kind, string model, long prompt, long generated, IReadOnlyList<(string Account, decimal Share)> earners, CommunityHold? hold)
    {
        if (hold is null)
        {
            foreach (var (account, share) in earners)
            {
                book.Earn(account, model, kind, options.Value.Rates.MicroPoints(model, prompt, generated, share), prompt, generated);
            }

            return;
        }

        var pay = earners.Select(e => (e.Account, options.Value.Rates.MicroPoints(model, prompt, generated, e.Share))).ToArray();
        book.Settle(hold.Id, hold.MicroPoints, hold.Payer, model, kind, pay, prompt, generated);
    }

    internal void Release(CommunityHold hold) => book.Release(hold.Id);
}

/// <summary>Phase 178 D3: an answer that will be asked again, and what it needs for that.</summary>
public sealed record Asked(CommunityChecks Checks, string RequestJson, string ConnectionId);

/// <summary>Phase 177 D2: points set aside for one request, by the account that pays for it.</summary>
public sealed record CommunityHold(Guid Id, long MicroPoints, string Payer);

/// <summary>Phase 177: the request cannot pay for the community work it would be sent to. A 402, with what the account has.</summary>
public sealed class PointsShortException(string message) : Exception(message);

/// <summary>One job on its way. A job's pieces arrive one after another on its node's connection, so this needs no lock.</summary>
public sealed class CommunityWork(
    CommunityMeter meter, string kind, string model, long requestBytes, IReadOnlyList<(string Account, decimal Share)> earners, CommunityHold? hold = null,
    Asked? opinion = null)
{
    /// <summary>Phase 178: the most of an answer kept for its second opinion. The comparison reads fewer words than this holds.</summary>
    private const int KeptChars = 64 * 1024;

    private readonly StringBuilder? said = opinion is null ? null : new StringBuilder();
    private long answerBytes;
    private int closed;

    public CommunityHold? Hold => hold;

    /// <summary>Phase 177: the job ended without its answer — what it held is available again. Once; a finished job releases nothing.</summary>
    public void Release()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0 && hold is not null)
        {
            meter.Release(hold);
        }
    }

    /// <summary>A piece of the answer that is not the last.</summary>
    public void Saw(string? responseJson) => Read(responseJson, out _, out _);

    /// <summary>D5: the node's own counts, never more than the bytes that went to it and came back.</summary>
    public void Finish(string? responseJson)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        Read(responseJson, out var prompt, out var generated);
        prompt = Math.Min(prompt, requestBytes);
        generated = Math.Min(generated, answerBytes);

        if (prompt + generated > 0)
        {
            meter.Pay(kind, model, prompt, generated, earners, hold);

            // Phase 178 D3: an embedding is compared whole, text by what it said.
            opinion?.Checks.Review(new SecondOpinion(kind, model, opinion.RequestJson, kind == "embed" ? responseJson ?? "" : said!.ToString(),
                opinion.ConnectionId, earners.Select(e => e.Account).Distinct(StringComparer.Ordinal).ToArray()));
        }
        else if (hold is not null)
        {
            meter.Release(hold);
        }
    }

    private void Read(string? json, out long prompt, out long generated)
    {
        prompt = 0;
        generated = 0;

        if (string.IsNullOrEmpty(json))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            answerBytes += TextBytes(root, "response") + TextBytes(root, "thinking");
            Keep(root, "response");

            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                answerBytes += TextBytes(message, "content") + TextBytes(message, "thinking");
                Keep(message, "content");

                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                {
                    answerBytes += Encoding.UTF8.GetByteCount(calls.GetRawText());
                }
            }

            prompt = Count(root, "prompt_eval_count");
            generated = Count(root, "eval_count");
        }
        catch (JsonException)
        {
        }
    }

    private void Keep(JsonElement element, string name)
    {
        if (said is not null && said.Length < KeptChars && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            said.Append(text.AsSpan(0, Math.Min(text.Length, KeptChars - said.Length)));
        }
    }

    private static long TextBytes(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetByteCount(value.GetString()!) : 0;

    private static long Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? Math.Max(0, count) : 0;
}
