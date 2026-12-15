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
public sealed class CommunityMeter(PointsBook book, INodeRegistry registry, IOptions<CommunityOptions> options, ShardContribution? groups = null)
{
    /// <summary>The kinds that have a rate. The registry sends a community node nothing else.</summary>
    public static bool Pays(string? capability) =>
        capability is null
        || string.Equals(capability, CapabilityKinds.Chat, StringComparison.OrdinalIgnoreCase)
        || string.Equals(capability, CapabilityKinds.Embed, StringComparison.OrdinalIgnoreCase);

    public CommunityWork? Begin(RoutableNode node, InferenceJob job, string? model)
    {
        if (!book.Enabled || string.IsNullOrWhiteSpace(model) || CapabilityKinds.ForJobKind(job.Kind) is not { } capability || !Pays(capability))
        {
            return null;
        }

        var earners = Earners(node, model);
        return earners.Count == 0 ? null : new CommunityWork(this, job.Kind, model, Encoding.UTF8.GetByteCount(job.RequestJson), earners);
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

    internal void Pay(string kind, string model, long prompt, long generated, IReadOnlyList<(string Account, decimal Share)> earners)
    {
        foreach (var (account, share) in earners)
        {
            book.Earn(account, model, kind, options.Value.Rates.MicroPoints(model, prompt, generated, share), prompt, generated);
        }
    }
}

/// <summary>One job on its way. A job's pieces arrive one after another on its node's connection, so this needs no lock.</summary>
public sealed class CommunityWork(CommunityMeter meter, string kind, string model, long requestBytes, IReadOnlyList<(string Account, decimal Share)> earners)
{
    private long answerBytes;

    /// <summary>A piece of the answer that is not the last.</summary>
    public void Saw(string? responseJson) => Read(responseJson, out _, out _);

    /// <summary>D5: the node's own counts, never more than the bytes that went to it and came back.</summary>
    public void Finish(string? responseJson)
    {
        Read(responseJson, out var prompt, out var generated);
        prompt = Math.Min(prompt, requestBytes);
        generated = Math.Min(generated, answerBytes);

        if (prompt + generated > 0)
        {
            meter.Pay(kind, model, prompt, generated, earners);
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

            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                answerBytes += TextBytes(message, "content") + TextBytes(message, "thinking");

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

    private static long TextBytes(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetByteCount(value.GetString()!) : 0;

    private static long Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? Math.Max(0, count) : 0;
}
