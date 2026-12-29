namespace InferHub.Node.Configuration;

public sealed class NodeOptions
{
    public const string SectionName = "Node";

    public string Name { get; set; } = Environment.MachineName;

    public int? MaxConcurrency { get; set; }

    /// <summary>
    /// How many requests for one model the engine runs at once (phase 108). Null = what the backend
    /// declares: an Ollama's <c>OLLAMA_NUM_PARALLEL</c>, else 1; nothing for any other backend.
    /// </summary>
    public int? ModelSlots { get; set; }

    public Dictionary<string, string> Labels { get; set; } = new();

    /// <summary>
    /// Directory for writable node state (the identity file). Null = ContentRootPath
    /// (default, unchanged behaviour). Set to e.g. C:\ProgramData\InferHub\Node when
    /// running as a service under a restricted account that cannot write next to the exe.
    /// </summary>
    public string? DataDirectory { get; set; }

    public ModelFilterOptions Models { get; set; } = new();

    /// <summary>What this node is allowed to be routed for (phase 40). Subtractive only.</summary>
    public CapabilityOptions Capabilities { get; set; } = new();

    /// <summary>How much of this box's card may be spent on models (phase 48). Unset = no gate.</summary>
    public VramOptions Vram { get; set; } = new();

    /// <summary>
    /// This box's own CPU/GPU ceiling (phase 82). Unset on both = no gate, byte-identical to v3.46.
    /// </summary>
    public ResourceLimitOptions ResourceLimits { get; set; } = new();

    /// <summary>
    /// Phase 113: how this node shares itself with its network — <c>always</c> (default, v3.75), <c>idle</c> (its owner's
    /// local work first) or <c>paused</c>. Read live; the control API and the desktop app set it.
    /// </summary>
    public SharingOptions Sharing { get; set; } = new();

    /// <summary>
    /// Phase 120: whether this node's coordinator may browse, estimate and install models here, and how much disk it may
    /// use doing so. Off by default; the Windows setup asks. Read live.
    /// </summary>
    public ManagementOptions Management { get; set; } = new();

    /// <summary>
    /// Phase 134: a slice of this machine's memory offered to groups that split one model across nodes — a supervised
    /// llama.cpp <c>rpc-server</c> on loopback, the offer reserved from this node's own models. Off by default; a restart
    /// applies it.
    /// </summary>
    public ShardOptions Shards { get; set; } = new();

    /// <summary>
    /// One GPU service at a time, loaded for the request and released after it (phase 85). Off by
    /// default, which is v3.49's behaviour exactly.
    /// </summary>
    public OnDemandOptions OnDemand { get; set; } = new();

    /// <summary>
    /// Phase 122: a node that reaches nothing outside its own network but its coordinator. Set, it refuses to start
    /// with anything that could — a cloud backend, its own API on a public address, a direct download — and what it
    /// would have fetched (a Hugging Face file, an Ollama pull, the catalogue) it fetches through the coordinator's
    /// <c>Relay</c>. Off by default; a restart applies it.
    /// </summary>
    public bool Sealed { get; set; }

    /// <summary>
    /// Phase 130: the organisation this node belongs to, sent at registration. A coordinator that issued this node a
    /// certificate ignores it and uses the organisation it recorded. Unset: the coordinator's home organisation.
    /// </summary>
    public string? Organisation { get; set; }

    /// <summary>Phase 175: this machine answers for people its owner does not know, and earns points for it. Off by default.</summary>
    public NodeCommunityOptions Community { get; set; } = new();

    /// <summary>Phase 128: how a sealed node checks that the machine itself reaches nothing outside. Read only while sealed.</summary>
    public EgressOptions Egress { get; set; } = new();
}

/// <summary>
/// <c>Node:Community</c> (phase 175). On, the coordinator sends this node only requests whose senders accepted that machines of
/// other owners see them, and keeps none of its own data here. Not <c>Node:Shards:Community</c>, which lends memory to a group.
/// </summary>
public sealed class NodeCommunityOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// Phase 176 D4: also let the coordinator manage this machine as one of its own — pull and delete models, push a profile,
    /// keep replicas, start an update. Off: it is sent requests to answer, and nothing else is listened to.
    /// </summary>
    public bool Managed { get; set; }

    /// <summary>Whose the points are: the account another machine of the same person shows. Empty: one made here, with its key.</summary>
    public string? Account { get; set; }
}

/// <summary>
/// <c>Node:OnDemand</c> — for a box whose card is also somebody's desktop GPU (phase 85). With it on,
/// the inference backend and each tool take the card in turn: a request for audio while a chat model
/// is loaded waits for the chat to finish, the chat model is unloaded, the audio worker starts, and
/// once audio has been quiet for <see cref="ReleaseAfterSeconds"/> its worker process is stopped too.
/// </summary>
public sealed class OnDemandOptions
{
    /// <summary>Default <b>false</b>: warm workers and Ollama's own <c>keep_alive</c>, as before.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// How long the card stays with a service after its last request, in seconds. Default 30, so a
    /// conversation does not reload its model between every message; 0 releases the moment the last
    /// request ends.
    /// </summary>
    public int ReleaseAfterSeconds { get; set; } = 30;

    /// <summary>
    /// How long a request waits for another service to finish with the card before it is refused with
    /// <c>503</c> + <c>Retry-After</c>. Default 300 — a video can take minutes, and a chat that arrives
    /// during one should wait for it rather than fail.
    /// </summary>
    public int SwitchWaitSeconds { get; set; } = 300;

    /// <summary>
    /// Phase 187: the card's size in MiB, as the owner states it. <b>0 (the default) is v3.147
    /// exactly</b>: one service at a time. Above 0, several services hold the card at once while their
    /// declared figures (<see cref="Backend"/>, <see cref="Tools"/>) add up to no more than this; when a
    /// newcomer does not fit, idle services are freed — the lowest <see cref="OnDemandTenantOptions.Class"/>
    /// first, then the one used longest ago — and nothing in flight is ever stopped.
    /// </summary>
    public int BudgetMiB { get; set; }

    /// <summary>What the inference backend (the local Ollama) takes on the card, and how much its owner wants it kept.</summary>
    public OnDemandTenantOptions Backend { get; set; } = new();

    /// <summary>The same per tool, keyed by manifest id (<c>whisper</c>, <c>diffusion</c>), never by <c>tool:</c> id.</summary>
    public Dictionary<string, OnDemandTenantOptions> Tools { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// One service's share of an on-demand card (phase 187). <b>Declared, never detected</b> (48 D1): a
/// service with no figure takes the whole card, which is exactly what every service did before 187.
/// </summary>
public sealed class OnDemandTenantOptions
{
    /// <summary>The most this service holds on the card, in MiB. 0: the whole card.</summary>
    public int VramMiB { get; set; }

    /// <summary>
    /// <c>interactive</c>, <c>normal</c> (default) or <c>background</c> — 126's three words, but the
    /// service's own, not a request's: when room is needed, an idle <c>background</c> service is freed
    /// before an idle <c>interactive</c> one.
    /// </summary>
    public string Class { get; set; } = "normal";
}

/// <summary>The three class words a service may be given (phase 187), ranked: a lower rank is freed first.</summary>
public static class OnDemandClasses
{
    /// <summary>0 background, 1 normal, 2 interactive; -1 for anything else. Blank is <c>normal</c>.</summary>
    public static int RankOf(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "background" => 0,
        "" or "normal" => 1,
        "interactive" => 2,
        _ => -1
    };
}

/// <summary>
/// <c>Node:ResourceLimits</c> — an operator's own cap on how much of this machine's CPU and GPU the
/// node may let itself be routed to consume, and the one ceiling in this file with no matching field
/// anywhere on <c>NodeProfile</c> (phase-82 D1).
/// </summary>
/// <remarks>
/// <para>
/// <b>Every other ceiling in this codebase — <c>Tools:Allowed</c>, <c>Node:MaxConcurrency</c>,
/// <c>Node:Vram</c> — has a matching key a hub-sent profile can narrow further, because a profile
/// narrowing a node's own configuration is still bounded by it (phase-43 D1). This one is not on the
/// wire at all.</b> The whole point of a per-box performance ceiling is that the operator who owns the
/// electricity bill gets the final word over a coordinator they may not fully trust — narrowing it
/// from the hub would be one thing; a hub that could <em>raise</em> it, even by omission, would not be
/// a ceiling.
/// </para>
/// <para>
/// <b>Soft by default, and that is deliberate</b> (phase-82 D2). Unset (both null) is today's exact
/// behaviour. Set one or both and this node polls its own CPU and GPU utilization every
/// <see cref="PollInterval"/>; <see cref="SustainedPolls"/> consecutive polls over either cap
/// withdraws the node from new placement — a meshed node the same way an unhealthy backend does
/// (phase 69), a solo node with the same 503 + Retry-After shape <see cref="LocalApi.LocalConcurrencyGate"/>
/// already uses. Work already in flight is never touched. <see cref="HardCpuCapPercent"/> is the
/// second, harder mechanism (phase-82 D6): a real OS-level CPU rate limit on this node's tool-worker
/// child processes, today on Windows only.
/// </para>
/// </remarks>
public sealed class ResourceLimitOptions
{
    /// <summary>
    /// The machine-wide CPU percentage (0-100) above which this node stops accepting new placement.
    /// Null = no CPU gate.
    /// </summary>
    public int? MaxCpuPercent { get; set; }

    /// <summary>
    /// The busiest visible GPU's utilization percentage (0-100) above which this node stops accepting
    /// new placement. Null = no GPU gate. Requires an NVIDIA driver NVML can see — Linux only today
    /// (the same platform scope as <see cref="Backends.CudaDeviceProbe"/>, phase-39 D5); set with no
    /// such device visible, this node logs it once at startup and the GPU half never trips.
    /// </summary>
    public int? MaxGpuPercent { get; set; }

    /// <summary>How often this node samples its own CPU/GPU usage. Default 5s.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Consecutive over-cap polls required before this node withdraws from new placement. Default 3 —
    /// the same debounce shape as <c>Ollama:Supervisor:UnhealthyThreshold</c>, so one noisy sample
    /// does not take a box out of the fleet.
    /// </summary>
    public int SustainedPolls { get; set; } = 3;

    /// <summary>
    /// Consecutive under-cap polls required before a throttled node is routable again. Default 2 —
    /// deliberately allowed to differ from <see cref="SustainedPolls"/>, so recovery can be biased
    /// slower than tripping: a box still catching its breath is not somewhere new work belongs yet.
    /// </summary>
    public int RecoverPolls { get; set; } = 2;

    /// <summary>
    /// A real OS-level CPU rate cap (phase-82 D6), applied to this node's tool-worker child processes
    /// via a Windows Job Object. Null = off. Windows only today; set on another platform, this node
    /// logs it once at startup and runs with the soft cap alone.
    /// </summary>
    public int? HardCpuCapPercent { get; set; }

    public bool IsConfigured => MaxCpuPercent is not null || MaxGpuPercent is not null;

    /// <summary>
    /// Phase 102. Runtime (<c>ollama</c>, <c>llamacpp</c>, <c>colibri</c>, <c>strata</c>, <c>tools</c>) →
    /// hard limits on what every process of it together may use. Unlike the soft cap above these are
    /// on the wire: a coordinator's profile may set its own, at or below these, and sees these but
    /// cannot change them (43 D1). Empty = no runtime is limited, v3.66 exactly.
    /// </summary>
    public Dictionary<string, EngineLimitOptions> Engines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// <c>Node:ResourceLimits:Engines:{runtime}</c> (phase 102). Every field unset = no limit on it.
/// </summary>
public sealed class EngineLimitOptions
{
    /// <summary>Share of the whole machine's CPU, 1–100. Windows: a Job Object hard cap; Linux: cgroup <c>cpu.max</c> when this process may write one.</summary>
    public int? CpuPercent { get; set; }

    /// <summary>How many logical processors (the first N) the runtime may run on. Both platforms.</summary>
    public int? Cores { get; set; }

    /// <summary>Memory in MiB over every process of the runtime. Windows: a Job Object limit; Linux: cgroup <c>memory.max</c>, else the watchdog stops it.</summary>
    public int? MemoryMiB { get; set; }

    /// <summary>Dedicated GPU memory in MiB over every process of the runtime. No OS can cap it: the watchdog stops the runtime above it.</summary>
    public int? VramMiB { get; set; }

    /// <summary>
    /// The GPUs the runtime may see, as <c>CUDA_VISIBLE_DEVICES</c> writes them: <c>"0,1"</c>, or
    /// <c>"none"</c> for no GPU at all. A string rather than a list on purpose: configuration merges
    /// lists by index, so <c>node.local.json</c> saying <c>[0]</c> over an <c>appsettings.json</c>
    /// <c>[0, 1]</c> would still mean both.
    /// </summary>
    public string? Gpus { get; set; }

    /// <summary>The GPU list, parsed; null when unset or unreadable (the validator names the second).</summary>
    public IReadOnlyList<int>? ParsedGpus() => TryParseGpus(Gpus, out var devices) ? devices : null;

    public static bool TryParseGpus(string? text, out IReadOnlyList<int>? devices)
    {
        devices = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (string.Equals(text.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            devices = Array.Empty<int>();
            return true;
        }

        var list = new List<int>();

        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
            {
                return false;
            }

            list.Add(index);
        }

        devices = list.Distinct().Order().ToArray();
        return true;
    }

    public InferHub.Shared.Contracts.EngineLimits ToContract() => new(CpuPercent, Cores, MemoryMiB, VramMiB, ParsedGpus());
}

/// <summary>
/// <c>Node:Vram</c> — the arithmetic that decides whether a model fits, written where an operator
/// can see it instead of discovered from an out-of-memory error at 2am (phase-48 D1).
/// </summary>
/// <remarks>
/// <para>
/// <b>Declared, not detected, and that is the decision this section turns on.</b> A node cannot
/// reliably measure the card it is on. Under WSL2 — which is where this project's own GPU box lives
/// — there are no <c>/dev/nvidia*</c> device nodes, the host's <c>nvidia-smi</c> cannot see the VM's
/// VRAM, and the only reliable signal that a GPU exists at all is that <c>libcuda.so.1</c> loads
/// (phase-39 D5). A node that guessed its own VRAM would guess wrong on the exact platform its
/// author develops on.
/// </para>
/// <para>
/// <b>Considered and rejected: detecting it and defaulting the budget to what was found.</b> It
/// works on bare-metal Linux, is wrong under WSL2, is wrong on a shared card, and is wrong the
/// moment somebody else's process is on the GPU. A budget that is usually right is worse than one
/// that is explicitly absent, because the first failure is an OOM inside somebody's job rather than
/// a startup message. The worker reports <c>torch.cuda.mem_get_info()</c> at startup so a
/// disagreement is <em>logged</em> — never so it can override the operator.
/// </para>
/// </remarks>
public sealed class VramOptions
{
    /// <summary>
    /// Total VRAM this node may plan around, in MiB. <b>Unset (0) means no gate</b> and is v3.15's
    /// behaviour exactly — a deployment that changes no config is unaffected by this whole phase.
    /// </summary>
    public int BudgetMiB { get; set; }

    /// <summary>
    /// Held back for the inference backend and the display, in MiB. Default 2048.
    /// </summary>
    /// <remarks>
    /// With <c>maxWorkers: 1</c> the common case is one recipe loaded at a time, so this key is
    /// really about the <em>second</em> thing on the card — an <c>:ollama</c> container holding a
    /// chat model beside the <c>:diffusion</c> one. The docs put that configuration in a warning box
    /// with the arithmetic written out.
    /// </remarks>
    public int ReserveMiB { get; set; } = 2048;

    /// <summary>What is actually available to models. Zero when no budget is declared.</summary>
    public int HeadroomMiB => BudgetMiB <= 0 ? 0 : BudgetMiB - Math.Max(0, ReserveMiB);
}

/// <summary>
/// Capabilities are declared by what the node actually runs, not configured by hand — so the only
/// knob is a subtractive one (phase-40 D2). <c>Disabled: ["chat"]</c> is how an operator says
/// "this box is for embeddings", which is the one thing the node cannot work out for itself.
/// </summary>
public sealed class CapabilityOptions
{
    public List<string> Disabled { get; set; } = new();

    public bool IsDisabled(string kind) =>
        Disabled.Any(disabled => string.Equals(disabled?.Trim(), kind, StringComparison.OrdinalIgnoreCase));
}

public sealed class ModelFilterOptions
{
    public List<string> Include { get; set; } = new();

    public List<string> Exclude { get; set; } = new();
}

/// <summary><c>Node:Sharing</c> (phase 113).</summary>
public sealed class SharingOptions
{
    public const string Always = "always";

    public const string Idle = "idle";

    public const string Paused = "paused";

    public static readonly string[] Modes = [Always, Idle, Paused];

    /// <summary><c>always</c>, <c>idle</c> or <c>paused</c>; anything else fails startup.</summary>
    public string Mode { get; set; } = Always;

    /// <summary>In <c>idle</c> mode, how long after the last local job the node takes network jobs again.</summary>
    public int IdleSeconds { get; set; } = 120;

    /// <summary>
    /// Phase 116: when this node shares — lines like <c>"mon-fri 18:00-08:00"</c> or <c>"weekends all day"</c>
    /// (<see cref="Control.SharingHours"/>). Empty (default): any time, as v3.76. Applies in <c>always</c> and
    /// <c>idle</c>; <c>paused</c> is paused whatever the hour.
    /// </summary>
    public List<string> Hours { get; set; } = new();

    /// <summary>The zone <see cref="Hours"/> and the day of <see cref="DailyNetworkMinutes"/> are in; unset: the machine's.</summary>
    public string? TimeZone { get; set; }

    /// <summary>
    /// Phase 116: how many minutes of network jobs this node runs a day, counted per job (two at once count twice)
    /// and reset at midnight in <see cref="TimeZone"/>. 0 (default): no allowance.
    /// </summary>
    public int DailyNetworkMinutes { get; set; }

    /// <summary>
    /// Phase 117: which of this node's models the network may use — <c>Include</c> (only these) and <c>Exclude</c>
    /// (all but these), matched by name like <c>Node:Models</c>. Empty (default): every model, as v3.77. A model left
    /// out stays this machine's: the local API and the control API still serve and list it; the hub is never told
    /// it exists.
    /// </summary>
    public ModelFilterOptions Models { get; set; } = new();
}

/// <summary>
/// <c>Node:Shards</c> (phase 134). <b>There is no host key, on purpose</b> (D1): llama.cpp RPC has no authentication, so
/// the worker binds 127.0.0.1 and only InferHub's own tunnel (135) may ever reach it.
/// </summary>
public sealed class ShardOptions
{
    public bool Enabled { get; set; }

    /// <summary>GiB of RAM offered to groups. Null or 0 with no <see cref="VramGiB"/>: an offer of nothing, which is refused.</summary>
    public int? RamGiB { get; set; }

    /// <summary>GiB of the card(s) offered to groups.</summary>
    public int? VramGiB { get; set; }

    /// <summary>The loopback port the worker listens on (llama.cpp's default).</summary>
    public int Port { get; set; } = 50052;

    /// <summary><c>-t</c>: CPU threads for the worker; null is llama.cpp's own default.</summary>
    public int? Threads { get; set; }

    /// <summary><c>-d</c>: the devices it offers, comma-separated as <c>ggml-rpc-server --help</c> names them (e.g. <c>Vulkan0,CPU</c>). Null: all.</summary>
    public string? Devices { get; set; }

    /// <summary><c>-c</c>: keep the tensors a head sent in a local cache, so a reload does not cross the network again.</summary>
    public bool Cache { get; set; } = true;

    /// <summary>
    /// Phase 143: the directory the worker's cache lives under (given to it as <c>LLAMA_CACHE</c>; the tensors go in its
    /// <c>rpc/</c>). Null: where llama.cpp puts it by itself. A member that holds a group's model file fills it from that file,
    /// so the head sends hashes instead of tensors — the disk it takes is that member's share of the model.
    /// </summary>
    public string? CacheDir { get; set; }

    /// <summary>The <c>ggml-rpc-server</c> to run. Null: the one beside this node's llama.cpp engine's executable.</summary>
    public string? Executable { get; set; }

    /// <summary>
    /// Phase 135: the TLS port other nodes reach this worker through, on every address — only nodes the hub listed, by their
    /// certificate (D1). Needs a node certificate (127). 0: no tunnel; the worker stays this machine's alone.
    /// </summary>
    public int TunnelPort { get; set; } = 50053;

    /// <summary>
    /// <c>host:port</c> other nodes should dial for this node's tunnel. Null: the address this node's hub connection comes
    /// from, with <see cref="TunnelPort"/> — wrong behind NAT or a container network, where it is set by hand.
    /// </summary>
    public string? TunnelAdvertise { get; set; }

    /// <summary>
    /// Phase 139 D1: when no direct path to a peer exists (this node or the peer behind NAT), meet it at the coordinator's
    /// relay — if that coordinator runs one (<c>ShardRelay:Enabled</c>). The relay copies the same mTLS the direct path
    /// carries and holds no key to it; the cost is every tensor travelling by way of the coordinator. Off by default.
    /// </summary>
    public bool TunnelRelay { get; set; }

    /// <summary>
    /// Phase 136 D2: this node may be a group's head — hold the model file and run the <c>llama-server</c> its coordinator
    /// asks for, over its own worker and its tunnels. Offering memory (134) is not this consent. Off by default.
    /// </summary>
    public bool AllowHead { get; set; }

    /// <summary>Where a group's model file is, by the name the coordinator sends (never a path). Null: the llama.cpp engine's
    /// <c>Serve:ModelsDir</c>.</summary>
    public string? ModelsDir { get; set; }

    /// <summary>The <c>llama-server</c> a head runs. Null: the llama.cpp engine's, else the one beside the worker.</summary>
    public string? HeadExecutable { get; set; }

    /// <summary>
    /// Phase 138 D1: offer this node to community groups — machines of other owners, possibly other organisations, put
    /// together by the coordinator. Every machine in such a group sees what passes through it. Joins only together with
    /// <see cref="CommunityAcceptRisk"/>; a sealed node refuses to start with it.
    /// </summary>
    public bool Community { get; set; }

    /// <summary>The owner's own "yes" to that risk, in this node's configuration. Without it <see cref="Community"/> is ignored, and said.</summary>
    public bool CommunityAcceptRisk { get; set; }

    /// <summary>Both said: this node takes part in community groups.</summary>
    public bool JoinsCommunity => Enabled && Community && CommunityAcceptRisk;

    /// <summary>Half said, in a sentence; null when nothing is wrong.</summary>
    public string? CommunityProblem => Community && !CommunityAcceptRisk
        ? "Node:Shards:Community is set without Node:Shards:CommunityAcceptRisk: in a community group the other machines see what passes through this one — set both to join, or neither"
        : null;

    public long RamMiB => Math.Max(0, RamGiB ?? 0) * 1024L;

    public long VramMiB => Math.Max(0, VramGiB ?? 0) * 1024L;
}

/// <summary><c>Node:Management</c> (phase 120): the hub's model management on this node — the owner's terms.</summary>
public sealed class ManagementOptions
{
    /// <summary>
    /// The coordinator may list the catalogue, run the estimate and install a model here (120 D1). Off: the hub is told
    /// why, and the node's own app and control API are unchanged.
    /// </summary>
    public bool AllowFromHub { get; set; }

    /// <summary>The largest model, in GiB on disk, an install from the hub may be. Null: no cap of its own.</summary>
    public int? MaxModelGiB { get; set; }

    /// <summary>An install from the hub must leave at least this much free, in GiB, on the disk where the model lands.</summary>
    public int KeepFreeGiB { get; set; } = 20;
}
