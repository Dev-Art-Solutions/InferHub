using System.Globalization;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 179: work in parts of which no community account gets more than its share. What each was sent is remembered for as long as the
/// work runs and no longer: part numbers per account, never a part.
/// </summary>
public sealed class ScatterPlan
{
    private readonly object gate = new();
    private readonly long[] sizes;
    private readonly Dictionary<string, HashSet<int>> sent = new(StringComparer.Ordinal);
    private readonly HashSet<int> atHome = [];

    /// <param name="sizes">How long each part is. Reported, not enforced (D2).</param>
    public ScatterPlan(IReadOnlyCollection<long> sizes, decimal maxShare)
    {
        this.sizes = [.. sizes];
        MaxShare = maxShare;
    }

    public int Parts => sizes.Length;

    public decimal MaxShare { get; }

    /// <summary>The most parts one account may be sent. 0: too few parts for this share.</summary>
    public int Limit => (int)decimal.Floor(Parts * MaxShare);

    public bool HasRoom(string owner, int part)
    {
        lock (gate)
        {
            return !sent.TryGetValue(owner, out var parts) ? Limit > 0 : parts.Contains(part) || parts.Count < Limit;
        }
    }

    /// <summary>
    /// D1: the part goes to this account now, and counts from here on — whether it answers or not, it was sent the text. False when the
    /// account has its share. <paramref name="owner"/> null is a node of the operator's, which is not counted against anybody.
    /// </summary>
    public bool Take(string? owner, int part)
    {
        lock (gate)
        {
            if (owner is null)
            {
                atHome.Add(part);
                return true;
            }

            if (!HasRoom(owner, part))
            {
                return false;
            }

            if (!sent.TryGetValue(owner, out var parts))
            {
                sent[owner] = parts = [];
            }

            parts.Add(part);
            return true;
        }
    }

    /// <summary>Whether this account was sent the part before or after: two neighbours read together tell more than two strangers.</summary>
    public bool IsBeside(string owner, int part)
    {
        lock (gate)
        {
            return sent.TryGetValue(owner, out var parts) && (parts.Contains(part - 1) || parts.Contains(part + 1));
        }
    }

    /// <summary>How it went, in counts. Accounts are counted, never named: the sender learns the spread, not whose machines.</summary>
    public ScatterReport Report()
    {
        lock (gate)
        {
            var total = Math.Max(1, sizes.Sum());
            return new ScatterReport(
                Parts,
                MaxShare,
                Limit,
                sent.Count,
                sent.Count == 0 ? 0 : sent.Values.Max(p => p.Count),
                sent.Count == 0 ? 0 : decimal.Round(sent.Values.Max(p => p.Sum(i => sizes[i])) / (decimal)total, 4),
                atHome.Count);
        }
    }
}

/// <param name="Limit">The most parts one account could be sent.</param>
/// <param name="Accounts">Community accounts that were sent something.</param>
/// <param name="Largest">The most parts one of them was sent.</param>
/// <param name="LargestTextShare">The most of the text one of them was sent, by length. Above <paramref name="MaxShare"/> when the parts differ in length.</param>
/// <param name="AtHome">Parts sent to the operator's own nodes.</param>
public sealed record ScatterReport(int Parts, decimal MaxShare, int Limit, int Accounts, int Largest, decimal LargestTextShare, int AtHome);

/// <summary>The account had room when the node was chosen and has its share now: "not now", and the part is sent elsewhere.</summary>
public sealed class ScatterFullException() : Exception("the machine chosen for this part has its share of the work already; it is sent to another");

/// <summary>
/// Phase 179 D1: the part being sent, as an <see cref="AsyncLocal{T}"/> beside the sender's word (175 D1) and read in the same place —
/// where every route finds its nodes — so a scattered part has no way around it.
/// </summary>
public static class CommunityScatter
{
    public const string Header = "X-InferHub-Scatter";

    /// <summary>The header's value for "split it, with the operator's share".</summary>
    public const string On = "on";

    public const decimal LeastShare = 0.01m;
    public const decimal MostShare = 0.5m;

    private static readonly AsyncLocal<Part?> current = new();

    public sealed record Part(ScatterPlan Plan, int Index);

    public static Part? Current => current.Value;

    public static IDisposable Enter(ScatterPlan? plan, int index)
    {
        var previous = current.Value;
        current.Value = plan is null ? null : new Part(plan, index);
        return new Restore(previous);
    }

    /// <summary>Whose a community node is: its account, or the node itself where it names none.</summary>
    public static string? OwnerOf(NodeCommunity? community, string nodeId) =>
        community is null ? null : AccountId.Normalize(community.Account) ?? "node:" + nodeId;

    public static bool IsShare(decimal share) => share is >= LeastShare and <= MostShare;

    /// <summary>The share the header asks for; null without one. <paramref name="problem"/> says what is wrong with a value that is not a share.</summary>
    public static decimal? ShareOf(HttpRequest request, decimal standard, out string? problem)
    {
        problem = null;
        var value = request.Headers[Header].ToString().Trim();

        if (value.Length == 0)
        {
            return null;
        }

        if (string.Equals(value, On, StringComparison.OrdinalIgnoreCase))
        {
            return standard;
        }

        if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var share) && IsShare(share))
        {
            return share;
        }

        problem = $"{Header} is '{On}' or the most of the work one account may be sent, from {Text(LeastShare)} to {Text(MostShare)}";
        return null;
    }

    /// <summary>The routes that split work. On any other the header is refused: a request that asked to be split must not go whole and look as if it was.</summary>
    public static bool TakesHeader(PathString path) =>
        path.StartsWithSegments("/v1/batches") || path.StartsWithSegments("/v1/files") || path.StartsWithSegments("/api/community");

    /// <summary>D1: claims the part for the node it is about to be sent to.</summary>
    public static void Take(INodeRegistry registry, RoutableNode node)
    {
        if (Current is not { } part)
        {
            return;
        }

        var community = registry.Snapshot(DateTimeOffset.UtcNow).FirstOrDefault(n => n.ConnectionId == node.ConnectionId)?.Community;

        if (!part.Plan.Take(OwnerOf(community, node.NodeId), part.Index))
        {
            throw new ScatterFullException();
        }
    }

    /// <summary>
    /// D2: why these parts cannot be placed now with nobody over their share, or null. Asked before anything is sent, in the sender's own
    /// flow (its word and organisation decide which nodes there are). A model nobody holds is not this method's answer: it is the 404.
    /// </summary>
    public static (int Status, string Message)? Shortage(INodeRegistry registry, ScatterPlan plan, string model, string capability, int parts)
    {
        if ((registry as NodeRegistry)?.IsCommunityGroup?.Invoke(model) == true)
        {
            return (StatusCodes.Status400BadRequest, $"model '{model}' is a community group: every member of it works on every token, so its parts cannot be kept apart");
        }

        var nodes = registry.FindNodesWithModel(model, capability);

        if (nodes.Count == 0)
        {
            return null;
        }

        var snapshots = registry.Snapshot(DateTimeOffset.UtcNow).ToDictionary(n => n.ConnectionId, StringComparer.Ordinal);
        var owners = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in nodes)
        {
            if (!snapshots.TryGetValue(node.ConnectionId, out var snapshot))
            {
                continue;
            }

            if (OwnerOf(snapshot.Community, snapshot.NodeId) is not { } owner)
            {
                return null; // one of the operator's own: it may take any number
            }

            owners.Add(owner);
        }

        return (long)owners.Count * plan.Limit >= parts
            ? null
            : (StatusCodes.Status503ServiceUnavailable, $"{parts} parts for model '{model}' with at most {plan.Limit} for each account need {(parts + plan.Limit - 1) / plan.Limit} accounts, and "
              + $"{owners.Count} can answer now; allow a larger share (up to {Text(MostShare)}), or try again when more machines are connected");
    }

    private static string Text(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private sealed class Restore(Part? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}
