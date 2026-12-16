using System.Security.Cryptography;
using System.Text;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Hubs;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 176: what a machine that came with the community's secret (a guest) may be here — how many of them there are, and what
/// is left of what each says about itself.
/// </summary>
public sealed class CommunityDoor(IOptionsMonitor<CommunityOptions> options)
{
    /// <summary>How long a guest's connection may stay without registering: it holds a place of <c>MaxNodes</c>.</summary>
    internal static readonly TimeSpan RegisterWithin = TimeSpan.FromSeconds(30);

    private const int LongestName = 200;

    private readonly object gate = new();
    private readonly Dictionary<string, Guest?> guests = new(StringComparer.Ordinal);

    private sealed record Guest(string Account, string NodeId);

    public int MaxNodes => options.CurrentValue.Door.MaxNodes;

    /// <summary>Connections of guests now, registered or not yet.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return guests.Count;
            }
        }
    }

    /// <summary>Takes a place for a connection, or says why there is none.</summary>
    public string? Enter(string connectionId)
    {
        lock (gate)
        {
            if (guests.Count >= MaxNodes)
            {
                return $"this coordinator has all the community nodes it takes ({MaxNodes}); try again later";
            }

            guests[connectionId] = null;
            return null;
        }
    }

    public void Leave(string connectionId)
    {
        lock (gate)
        {
            guests.Remove(connectionId);
        }
    }

    public bool IsWaitingToRegister(string connectionId)
    {
        lock (gate)
        {
            return guests.TryGetValue(connectionId, out var guest) && guest is null;
        }
    }

    /// <summary>
    /// D2: the registration as this coordinator keeps it, or why there is none. <paramref name="replaced"/> is an older connection
    /// of the same machine — one that came back before its old connection was noticed gone — for the caller to close.
    /// </summary>
    public string? Admit(string connectionId, NodeRegistration said, out NodeRegistration kept, out string? replaced)
    {
        kept = said;
        replaced = null;
        var door = options.CurrentValue.Door;

        if (said.Community is not { } community)
        {
            return "this secret is for community nodes: the owner of this machine says yes with Node:Community:Enabled=true";
        }

        if (AccountId.Normalize(community.Account) is not { } account)
        {
            return "a community node names the account it works for (ih1…, 42 characters)";
        }

        if (door.Blocked.Any(blocked => AccountId.Normalize(blocked) == account))
        {
            return "this coordinator does not take nodes of this account";
        }

        // A hash of both, so nobody takes a name that belongs to another node here: neither the operator's nor another guest's.
        var nodeId = "guest-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{account}\n{said.NodeId}")))[..16];

        lock (gate)
        {
            // Closed while it was speaking: it has no place to keep.
            if (!guests.ContainsKey(connectionId))
            {
                return "this connection is closed";
            }

            replaced = guests.FirstOrDefault(g => g.Key != connectionId && g.Value is { } other && other.NodeId == nodeId).Key;
            var others = guests.Where(g => g.Key != connectionId && g.Value is { } other && other.Account == account && other.NodeId != nodeId);

            if (others.Count() >= door.NodesPerAccount)
            {
                replaced = null;
                return $"this account already has {door.NodesPerAccount} node(s) here, which is all it may";
            }

            guests[connectionId] = new Guest(account, nodeId);

            if (replaced is not null)
            {
                guests.Remove(replaced);
            }
        }

        // Written out field by field: what is not named here is not taken, also when a later phase adds it.
        kept = new NodeRegistration(
            nodeId,
            Clip(said.Name, 64),
            "",
            Clip(said.Version, 32),
            MaxConcurrency: said.MaxConcurrency is > 0 and var own ? Math.Min(own, door.RequestsPerNode) : door.RequestsPerNode,
            ModelSlots: said.ModelSlots,
            Community: new NodeCommunity(account, Guest: true));
        return null;
    }

    /// <summary>Only names that can be shown, not too many, and only for the work a community node is sent.</summary>
    public NodeModels Trim(NodeModels said)
    {
        static bool Plain(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= LongestName && !name.Any(char.IsControl);

        var most = options.CurrentValue.Door.ModelsPerNode;
        return new NodeModels(
            said.NodeId,
            (said.Models ?? []).Where(m => m is not null && Plain(m.Name)).Take(most).ToArray(),
            said.RefreshedAt,
            said.Capabilities?
                .Where(c => c?.Kind is not null && c.Models is not null && CommunityMeter.Pays(c.Kind))
                .Take(8)
                .Select(c => c with { Models = c.Models.Where(Plain).Take(most).ToArray() })
                .ToArray());
    }

    private static string Clip(string? text, int most)
    {
        var plain = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return plain.Length <= most ? plain : plain[..most];
    }
}

/// <summary>
/// D1, load-bearing: the hub methods a guest's connection may call. Everything else it sends is dropped without an error, so a
/// node that reports its tools or asks for a profile as any node does keeps working and is simply not heard.
/// </summary>
public sealed class CommunityDoorFilter(ILogger<CommunityDoorFilter> logger) : IHubFilter
{
    internal static readonly IReadOnlySet<string> Open = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(NodeHub.Register),
        nameof(NodeHub.Heartbeat),
        nameof(NodeHub.ReportModels),
        nameof(NodeHub.ReportSharingState), // its owner's pause
        nameof(NodeHub.ReportJobProgress),
        nameof(NodeHub.JobResult),
        nameof(NodeHub.StreamChunks),
        nameof(NodeHub.CommunityStanding),
        nameof(NodeHub.CommunityReceipt)
    };

    public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (!NodeAuthFilter.IsGuest(invocation.Context) || Open.Contains(invocation.HubMethodName))
        {
            return next(invocation);
        }

        logger.LogDebug("Dropped {Method} from the community node on connection {ConnectionId}", invocation.HubMethodName, invocation.Context.ConnectionId);
        return ValueTask.FromResult<object?>(null);
    }
}
