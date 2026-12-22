using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace InferHub.Shared.Fit;

/// <summary>
/// Phase 134: what a node's owner set aside for groups (<c>Node:Shards</c>) — memory its own models never count on (D4),
/// and the RPC protocol its worker speaks, which is what a group's members must share (D3).
/// </summary>
/// <param name="Protocol">What the worker announced (<c>Starting RPC server vX.Y.Z</c>); null until it has.</param>
public sealed record ShardOffer(
    [property: JsonPropertyName("ramMiB")] long RamMiB,
    [property: JsonPropertyName("vramMiB")] long VramMiB,
    [property: JsonPropertyName("protocol")] string? Protocol = null)
{
    [JsonIgnore]
    public long TotalMiB => RamMiB + VramMiB;
}

/// <summary>
/// A node's shard worker as it reports it to the hub (phase 134, D5) — the 44 D6 mailbox: the node says, the hub shows.
/// </summary>
/// <param name="State"><see cref="Off"/> | <see cref="Starting"/> | <see cref="Running"/> | <see cref="Failed"/>.</param>
/// <param name="Endpoint">Where the worker listens on its own machine — always loopback (D1).</param>
/// <param name="Devices">The devices it said it offers, as it printed them (<c>CPU: … (N MiB, M MiB free)</c>).</param>
public sealed record NodeShardState(
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("ramMiB")] long RamMiB,
    [property: JsonPropertyName("vramMiB")] long VramMiB,
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("protocol")] string? Protocol,
    [property: JsonPropertyName("devices")] IReadOnlyList<string> Devices,
    [property: JsonPropertyName("lastError")] string? LastError,
    [property: JsonPropertyName("atUtc")] DateTimeOffset AtUtc,
    [property: JsonPropertyName("tunnel")] ShardTunnelState? Tunnel = null,
    [property: JsonPropertyName("peers")] IReadOnlyList<ShardPeerState>? Peers = null,
    [property: JsonPropertyName("groups")] IReadOnlyList<ShardGroupState>? Groups = null,
    /// <summary>Phase 138 D1: this node's owner opted it into community groups and accepted the risk. Null before 3.98.</summary>
    [property: JsonPropertyName("community")] bool? Community = null,
    /// <summary>Phase 143: the assignments this node fills its cache for from its own disk. Null: it cannot (before 3.108, or
    /// its worker keeps no cache) — the hub never waits for it.</summary>
    [property: JsonPropertyName("seeds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ShardSeedState>? Seeds = null,
    /// <summary>Phase 144 D2: the GGUF files in this node's group models directory, read from their headers. Null: it does not
    /// say (before 3.109) — the hub never places a group's head on it.</summary>
    [property: JsonPropertyName("models"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ShardModelFile>? Models = null,
    /// <summary>Phase 144 D2: <c>Node:Shards:AllowHead</c> — its owner lets the hub make it a group's head. Null before 3.109.</summary>
    [property: JsonPropertyName("mayHead"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MayHead = null)
{
    /// <summary><c>Node:Shards:Enabled</c> is false: nothing offered, nothing running.</summary>
    public const string Off = "off";

    /// <summary>Launched, and it has not printed its banner yet.</summary>
    public const string Starting = "starting";

    /// <summary>It announced its protocol and its devices: a head on this machine can connect.</summary>
    public const string Running = "running";

    /// <summary>It cannot run — no executable, an offer of nothing — or it exited; <see cref="LastError"/> says which.</summary>
    public const string Failed = "failed";
}

/// <summary>
/// Phase 135: this node's tunnel — the TLS port other nodes reach its worker through (D2). <see cref="Advertise"/> is what it
/// asked to be reached at (<c>Node:Shards:TunnelAdvertise</c>); null lets the hub use the address its connection came from.
/// </summary>
/// <param name="Off">Why there is no tunnel (no certificate, no port), or null when it listens.</param>
public sealed record ShardTunnelState(
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("advertise")] string? Advertise,
    [property: JsonPropertyName("thumbprint")] string? Thumbprint,
    [property: JsonPropertyName("off")] string? Off,
    /// <summary>Phase 139 D1: this node's owner let it use its coordinator's relay (<c>Node:Shards:TunnelRelay</c>). Null: not set, or before 3.99.</summary>
    [property: JsonPropertyName("relay")] bool? Relay = null,
    /// <summary>Why this node is not waiting at the relay it was told of (cannot connect, refused); null when it is, or none was told.</summary>
    [property: JsonPropertyName("relayError")] string? RelayError = null);

/// <summary>Phase 135 D1: one node this node may connect to and accept, as the hub decided — reached at <see cref="Endpoint"/>,
/// proved by the SHA-256 of its certificate. <see cref="Relay"/> (139): it also waits at the hub's relay.</summary>
public sealed record ShardPeer(
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("thumbprint")] string Thumbprint,
    [property: JsonPropertyName("relay")] bool Relay = false,
    /// <summary>Phase 181 D3: this peer may measure the round trip to this node, and never reach its worker. Sent to the head of a
    /// group whose ends stay home, about each community node: the head dials them, they do not dial it. A node before 3.142 ignores it.</summary>
    [property: JsonPropertyName("noWorker"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NoWorker = false);

/// <summary>The hub's list for one node (D1). Replaces the previous one whole; empty closes every door. <see cref="Relay"/>
/// (139) is this node's own way to the hub's relay, present only when both said yes.</summary>
public sealed record ShardPeerList(
    [property: JsonPropertyName("peers")] IReadOnlyList<ShardPeer> Peers,
    [property: JsonPropertyName("relay")] ShardRelayInfo? Relay = null);

/// <summary>
/// Phase 139 D2: where the hub's relay is and how this node proves itself there. <see cref="Host"/> null: the host of the
/// coordinator URL this node already dials. <see cref="Key"/> is this node's alone, sent over its hub connection, and never
/// crosses the relay's wire — only an HMAC of the relay's nonce does.
/// </summary>
public sealed record ShardRelayInfo(
    [property: JsonPropertyName("host")] string? Host,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("key")] string Key);

/// <summary>A peer as this node sees it: its local forward (D3) and the round trip through the tunnel (D4).
/// <see cref="Via"/> (139): <c>direct</c> or <c>relay</c> — the path the last round trip took; null until one did.</summary>
public sealed record ShardPeerState(
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("local")] string? Local,
    [property: JsonPropertyName("rttMs")] double? RttMs,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("atUtc")] DateTimeOffset? AtUtc,
    [property: JsonPropertyName("via")] string? Via = null,
    [property: JsonPropertyName("sentBytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SentBytes = null)
{
    public const string Direct = "direct";
    public const string Relayed = "relay";
}

/// <summary>
/// Phase 139 D2: the relay's wire, before it becomes a pipe. The relay sends <see cref="NonceBytes"/> random bytes; the node
/// answers one line — <c>IHR1 &lt;L|D&gt; &lt;node id&gt; &lt;target id or -&gt; &lt;hex HMAC-SHA256&gt;</c>, ids in base64 — and the relay one byte:
/// <see cref="Ok"/>, or <see cref="No"/> and a sentence. A listener (<c>L</c>) then waits: <see cref="Alive"/> now and then,
/// <see cref="Paired"/> when a dialer (<c>D</c>) was joined to it. After that the relay copies bytes and reads none of them:
/// the two nodes run 135's mTLS through it.
/// </summary>
public static class ShardRelayWire
{
    public const string Magic = "IHR1";
    public const int NonceBytes = 16;
    public const int MaxLine = 1024;
    public const char Listen = 'L';
    public const char Dial = 'D';
    public const byte Ok = (byte)'+';
    public const byte No = (byte)'-';
    public const byte Alive = (byte)'.';
    public const byte Paired = (byte)'!';

    public static string Proof(string key, ReadOnlySpan<byte> nonce, char role, string nodeId, string? target)
    {
        var text = System.Text.Encoding.UTF8.GetBytes($"{role}\n{nodeId}\n{target ?? "-"}");
        var message = new byte[nonce.Length + text.Length];
        nonce.CopyTo(message);
        text.CopyTo(message.AsSpan(nonce.Length));
        return Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key), message));
    }

    public static string Hello(string key, ReadOnlySpan<byte> nonce, char role, string nodeId, string? target) =>
        $"{Magic} {role} {Encode(nodeId)} {(target is null ? "-" : Encode(target))} {Proof(key, nonce, role, nodeId, target)}\n";

    /// <summary>Reads a hello line (without its newline); false when it is not one.</summary>
    public static bool TryParseHello(string line, out char role, out string nodeId, out string? target, out string proof)
    {
        role = default;
        nodeId = proof = "";
        target = null;
        var parts = line.Trim().Split(' ');

        if (parts.Length != 5 || parts[0] != Magic || parts[1].Length != 1 || parts[1][0] is not (Listen or Dial))
        {
            return false;
        }

        try
        {
            role = parts[1][0];
            nodeId = Decode(parts[2]);
            target = parts[3] == "-" ? null : Decode(parts[3]);
            proof = parts[4];
            return nodeId.Length > 0 && (role == Listen) == (target is null);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Encode(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

    private static string Decode(string value) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
}

/// <summary>
/// The tunnel's first byte after the TLS handshake (D2): <see cref="Rpc"/> pipes to the worker, <see cref="Ping"/> echoes
/// 8-byte frames. And the thumbprint both ends compare — 127's record, the SHA-256 of the certificate's DER, lower-case hex.
/// </summary>
public static class ShardTunnelWire
{
    public const byte Rpc = (byte)'R';
    public const byte Ping = (byte)'P';

    public static string Thumbprint(ReadOnlySpan<byte> der) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(der));
}

/// <summary>
/// Phase 136 D3: one member of a group as the head runs it — its worker, in this order after the head's own, holding a
/// share of the layers in proportion to <see cref="Weight"/> (its offer, MiB).
/// </summary>
public sealed record ShardGroupWorker(
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("weight")] long Weight);

/// <summary>Phase 136 D1: a group the head should run — the model file (a name in its <c>Node:Shards:ModelsDir</c>), the
/// context, its own share and the members'. The model answers under <see cref="Name"/>. Phase 146: <see cref="Draft"/> is a second
/// file in the same directory that the head runs as a draft model on its own CPU, checking up to <see cref="DraftTokens"/> a pass;
/// absent on the wire when not set, and a head older than 3.111 ignores it and runs without. Phase 147: <see cref="Slots"/> is how many
/// requests the head's <c>llama-server</c> runs at once (<c>-np</c>, one shared context); 0 and absent: llama.cpp's own count (four at
/// b12182). A head older than 3.112 ignores it.</summary>
public sealed record ShardGroupSpec(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("context")] int Context,
    [property: JsonPropertyName("headWeight")] long HeadWeight,
    [property: JsonPropertyName("members")] IReadOnlyList<ShardGroupWorker> Members,
    [property: JsonPropertyName("community")] bool Community = false,
    [property: JsonPropertyName("draft"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Draft = null,
    [property: JsonPropertyName("draftTokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DraftTokens = 0,
    [property: JsonPropertyName("slots"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Slots = 0,
    /// <summary>Phase 181 D1: the first and the last this many layers, and the output, run on the head; the members hold only the
    /// middle. 0 and absent: 136's layout. The hub sends it only to a head of 3.142 or later.</summary>
    [property: JsonPropertyName("homeLayers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int HomeLayers = 0);

/// <summary>The hub's list for one head (D1). Replaces the previous one whole; a group not in it is stopped.</summary>
public sealed record ShardGroupList(
    [property: JsonPropertyName("groups")] IReadOnlyList<ShardGroupSpec> Groups);

/// <summary>A group as its head runs it: <see cref="State"/> is <c>waiting</c> (a member's forward not open yet),
/// <c>starting</c>, <c>running</c> (its llama-server answers /health) or <c>failed</c>, with the sentence. Phase 147: <see cref="Slots"/> is
/// how many requests its llama-server said it runs at once (<c>total_slots</c>), once it has been asked; absent before, and from a head
/// before 3.112.</summary>
public sealed record ShardGroupState(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("members")] IReadOnlyList<string> Members,
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("layers")] IReadOnlyList<ShardGroupLayers>? Layers = null,
    [property: JsonPropertyName("community")] bool Community = false,
    [property: JsonPropertyName("draft"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Draft = null,
    [property: JsonPropertyName("slots"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Slots = null)
{
    /// <summary>Phase 137 D3: the head finishes the requests it has, then stops — and takes no new one meanwhile.</summary>
    public const string Draining = "draining";

    /// <summary>The digest a head gives a group's model in its list — how the hub tells a group from an engine's model.</summary>
    public const string Digest = "shard-group";

    public const string Waiting = "waiting";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Failed = "failed";
}

/// <summary>Phase 137 D4: which layers one worker of a group holds — <see cref="First"/> counted from 0, and whether the output
/// layer is among them. Phase 142 D2: <see cref="ExpectMiB"/> is that share of the model file and <see cref="SentMiB"/> what the
/// head has sent that member through its tunnel since the group started; both null for the head's own worker, which is not
/// behind a tunnel, and from a head before 3.102.</summary>
public sealed record ShardGroupLayers(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("first")] int First,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("output")] bool Output,
    [property: JsonPropertyName("expectMiB"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectMiB = null,
    [property: JsonPropertyName("sentMiB"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SentMiB = null);

/// <summary>
/// Phase 137 D4: how llama.cpp divides a model's layers over devices given a tensor split, as its loader does with every layer
/// offloaded (<c>-ngl 999</c>): the split is made cumulative and normalized, and layer <c>il</c> of <c>n</c> (the output layer
/// is <c>il = n</c>) goes to the first device whose share is greater than <c>il / (n + 1)</c> — <c>std::upper_bound</c> in
/// <c>llama-model.cpp</c>.
/// </summary>
public static class ShardLayers
{
    public static IReadOnlyList<(int First, int Count, bool Output)> Split(int layers, IReadOnlyList<long> weights)
    {
        if (layers < 1 || weights.Count == 0)
        {
            return [];
        }

        var total = (double)weights.Sum(w => Math.Max(1, w));
        var cumulative = new double[weights.Count];
        var running = 0d;

        for (var i = 0; i < weights.Count; i++)
        {
            running += Math.Max(1, weights[i]);
            cumulative[i] = running / total;
        }

        var first = Enumerable.Repeat(-1, weights.Count).ToArray();
        var count = new int[weights.Count];
        var output = -1;

        for (var il = 0; il <= layers; il++)
        {
            var at = (float)il / (layers + 1);
            var device = Array.FindIndex(cumulative, share => share > at);
            device = device < 0 ? weights.Count - 1 : device;

            if (il == layers)
            {
                output = device;
                continue;
            }

            if (first[device] < 0)
            {
                first[device] = il;
            }

            count[device]++;
        }

        return Enumerable.Range(0, weights.Count).Select(d => (Math.Max(0, first[d]), count[d], d == output)).ToArray();
    }

    /// <summary>
    /// Phase 181 D1: a split whose ends stay on the head. The first <paramref name="ends"/> layers are left on the head's CPU
    /// (<c>-ngl n + 1 - ends</c>: llama.cpp keeps the layers below <c>n + 1 - ngl</c> on the host), the members hold the middle in
    /// proportion to their weights, and the head's own worker — the last device — the last <paramref name="ends"/> layers and the
    /// output. Whole layer counts, so <see cref="TensorSplit"/> is exact under <see cref="Split"/>'s rule. Null when the model has too
    /// few layers for both ends and one layer per member.
    /// </summary>
    public static HomeEndsSplit? HomeEnds(int layers, int ends, IReadOnlyList<long> memberWeights)
    {
        var middle = layers - 2 * ends;

        if (ends < 1 || memberWeights.Count == 0 || middle < memberWeights.Count)
        {
            return null;
        }

        // Largest remainder over the members' weights, at least one layer each.
        var total = (double)memberWeights.Sum(w => Math.Max(1, w));
        var spare = middle - memberWeights.Count;
        var exact = memberWeights.Select(w => spare * Math.Max(1, w) / total).ToArray();
        var counts = exact.Select(x => 1 + (int)Math.Floor(x)).ToArray();
        var left = middle - counts.Sum();

        foreach (var i in Enumerable.Range(0, counts.Length).OrderByDescending(i => exact[i] - Math.Floor(exact[i])).ThenBy(i => i).Take(left))
        {
            counts[i]++;
        }

        var members = new List<(int First, int Count)>();
        var at = ends;

        foreach (var count in counts)
        {
            members.Add((at, count));
            at += count;
        }

        return new HomeEndsSplit(layers, ends, members, layers - ends);
    }
}

/// <summary>Phase 181 D1: the layers of a group whose ends stay home — 0 to <see cref="Ends"/> − 1 on the head's CPU, the members in
/// order, then <see cref="LastFirst"/> to the end and the output on the head's own worker.</summary>
public sealed record HomeEndsSplit(int Layers, int Ends, IReadOnlyList<(int First, int Count)> Members, int LastFirst)
{
    /// <summary><c>-ngl</c>: every layer from <see cref="Ends"/> on, the output counted as one.</summary>
    public int GpuLayers => Layers + 1 - Ends;

    /// <summary><c>--tensor-split</c> over the members and then the head's own worker, as layer counts.</summary>
    public IReadOnlyList<long> TensorSplit => Members.Select(m => (long)m.Count).Append(Ends + 1).ToArray();
}

/// <summary>What llama.cpp's <c>rpc-server</c> prints when it starts, read line by line (phase 134, D2).</summary>
public static partial class ShardBanner
{
    /// <summary>The protocol in <c>Starting RPC server v8.0.1</c>, or null when the line is not that.</summary>
    public static string? Protocol(string? line) =>
        line is not null && ProtocolLine().Match(line) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>A device line under <c>Devices:</c> — <c>CPU: AMD Ryzen … (261985 MiB, 110652 MiB free)</c> — trimmed; null otherwise.</summary>
    public static string? Device(string? line) =>
        line is not null && DeviceLine().IsMatch(line) ? line.Trim() : null;

    /// <summary>The total MiB a device line names, or null.</summary>
    public static long? DeviceMiB(string device) =>
        DeviceMemory().Match(device) is { Success: true } match
        && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mib)
            ? mib
            : null;

    [GeneratedRegex(@"Starting RPC server v(\d+\.\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolLine();

    [GeneratedRegex(@"^\s+\S.*:\s.*\((\d+) MiB, \d+ MiB free\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"\((\d+) MiB, \d+ MiB free\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceMemory();
}
