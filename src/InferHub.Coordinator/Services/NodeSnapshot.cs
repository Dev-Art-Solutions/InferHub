using InferHub.Shared.Contracts;

namespace InferHub.Coordinator.Services;

public sealed record NodeSnapshot(
    string ConnectionId,
    string NodeId,
    string Name,
    string OllamaEndpoint,
    string Version,
    DateTimeOffset LastSeenUtc,
    double AgeSeconds,
    int InFlight,
    int LocalInFlight,
    int ModelCount,
    IReadOnlyDictionary<string, string> Labels,
    int? MaxConcurrency,
    bool Cordoned,
    bool SupportsModelManagement = false,
    /// Already resolved (phase 40): a node that declared nothing carries chat + embed over
    /// everything it holds, so a reader never has to know whether the node is an old one. The
    /// registry always fills this; it is nullable only so a hand-built snapshot in a test need
    /// not care.
    IReadOnlyList<NodeCapability>? Capabilities = null,
    /// What the node last said about its inference backend (phase 69). Null is no opinion: an
    /// older node, one watching nothing, or a vendor-typed one.
    BackendHealth? BackendHealth = null,
    /// The node's operator-declared VRAM budget and reserve, in MiB (phase 74). Null on a node
    /// before v3.37, which never reported either — the model-enable precheck reads that the same
    /// way it reads a declared 0: nothing to check against.
    int? VramBudgetMiB = null,
    int? VramReserveMiB = null,
    /// Whether the node's own Node:ResourceLimits cap is tripped (phase 82). Null is no opinion: no
    /// cap is configured on that box, or it is older than v3.47.
    bool? ResourceThrottled = null,
    /// Who holds the node's card (phase 86). Null = the node does not run on demand, or is older
    /// than v3.51.
    OnDemandState? OnDemand = null,
    /// Phase 108: what the node declared per model (null = no opinion), and the hub's own jobs on it
    /// by model. Only models with a job in flight appear.
    int? ModelSlots = null,
    IReadOnlyDictionary<string, int>? ModelsInFlight = null,
    /// Phase 109: the models whose engine answered its own slot count, and that count.
    IReadOnlyDictionary<string, int>? SlotsByModel = null,
    /// Phase 113: whether the node takes new jobs, as its owner set it. Null = an older node.
    NodeSharingState? Sharing = null,
    /// Phase 120: the owner's terms for the hub's model management, as reported at connect. Null = a node before 3.81.
    InferHub.Shared.Fit.ManagementTerms? Management = null,
    /// Phase 122: the node runs Node:Sealed. Null = not sealed, or a node before 3.82.
    bool? Sealed = null,
    // Phase 130: the organisation the hub holds for this node (its certificate's, or its own word). Null: home.
    string? Organisation = null,
    // Phase 175: the node works for the community, for this account. Null: the operator's own, or a node before 3.136.
    InferHub.Shared.Community.NodeCommunity? Community = null);
