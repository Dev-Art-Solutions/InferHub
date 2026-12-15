namespace InferHub.Shared.Contracts;

public sealed record NodeRegistration(
    string NodeId,
    string Name,
    /// Since phase 22 this is the *backend's* endpoint, whatever the backend is — an
    /// OpenAI-backed node reports its upstream BaseUrl here. The name is kept because it is a
    /// SignalR payload field and a /api/status field, and renaming it would break both a
    /// mixed-version fleet and every existing status consumer for a cosmetic gain.
    string OllamaEndpoint,
    string Version,
    IReadOnlyDictionary<string, string>? Labels = null,
    int? MaxConcurrency = null,
    IReadOnlyList<NodeReplicaInventoryItem>? Replicas = null,
    /// Whether this node's backend can pull/delete/warm models (phase 26). Ollama can; an
    /// OpenAI-compatible upstream cannot. Reported at registration so the coordinator can gate the
    /// model-management endpoints and the console can grey out controls a node cannot honour.
    bool SupportsModelManagement = false,
    /// What this node can *do* (phase 40). **Null means "not declared"**, which the coordinator
    /// reads as chat + embed over every reported model — exactly the pre-v3.8 semantics, so a
    /// v3.7 node against a v3.8 hub is routed as it always was. An empty list is a declaration
    /// that this node serves nothing.
    ///
    /// The node itself declares on the model report rather than here (it has not asked its
    /// backend what it holds at registration time, and asking first would mean a node with a dead
    /// backend never registers at all — phase-36 D7). The field exists because registration is
    /// where a node with a fixed, backend-independent capability set would declare it.
    IReadOnlyList<NodeCapability>? Capabilities = null,
    /// Whether this node can take an attachment as a pulled stream rather than as bytes on the job
    /// (phase 53, D5). **Null means "no"**, which is what every node before v3.21 is: it has no
    /// `StreamAttachments` to call, so a hub that sent it a streamed job would fail every request
    /// with something unreadable. The router filters on this for streamed jobs only, so buffered
    /// traffic keeps routing to the whole fleet — phase-40 D1's mixed-fleet rule, again.
    bool? SupportsStreamedAttachments = null,
    /// Whether this node speaks the streamed-speech contract (phase 70, D7). **Null means "no"**,
    /// which is every node before v3.37: it would run the job, its worker would hand back a file,
    /// and the caller would get "tool returned 1 file(s) for a streaming request" — a true
    /// sentence about the wrong thing. Unlike <see cref="SupportsStreamedAttachments"/> this is
    /// **constant true on a node that has it**, because there is nothing to configure; it says
    /// "I speak this contract" and nothing else. Considered and rejected: comparing
    /// <see cref="Version"/> — a version string is a fact about a build and this is a fact
    /// about a capability, and the two stop agreeing the first time somebody backports.
    bool? SupportsStreamedSpeech = null,
    /// Phase 74. This node's operator-declared VRAM budget and reserve, in MiB, from
    /// <c>Node:Vram</c> config — the same figures <c>NodeProfileClamp</c> already gates image-recipe
    /// narrowing against, now also reported at registration so the coordinator can precheck an
    /// admin's "enable this model on this node" request before pushing it down. **A node before
    /// v3.37 sends neither field (both null)**, which the precheck reads the same way it reads a
    /// declared 0: nothing to check against, so it admits rather than guessing. A modern node always
    /// sends its real figures, including 0 when the operator never set a budget.
    int? VramBudgetMiB = null,
    int? VramReserveMiB = null,
    /// Phase 108. How many requests for <em>one</em> model this node's engine runs at once — an
    /// Ollama's <c>OLLAMA_NUM_PARALLEL</c>, 1 unless set. **Null is no opinion**, which is every node
    /// before v3.72 and every backend that declares nothing; the router then balances by node load
    /// alone, exactly as before.
    int? ModelSlots = null,
    /// Phase 120. The owner's terms for the hub's model management here (<c>Node:Management</c>), as they were when
    /// the node connected — what the console shows. The node decides each request live by its own; null is a node
    /// before v3.81, which has no such management.
    InferHub.Shared.Fit.ManagementTerms? Management = null,
    /// Phase 122. True when the node runs <c>Node:Sealed</c> — it reaches nothing outside its network but this hub, and
    /// downloads only through the hub's relay. Null is an unsealed node or one before v3.82.
    bool? Sealed = null,
    /// Phase 130. The organisation this node says it belongs to (<c>Node:Organisation</c>). A coordinator that issued the
    /// node a certificate uses the organisation it recorded instead, so a certified node cannot claim another. Null: the
    /// coordinator's home organisation, or a node before v3.90.
    string? Organisation = null,
    /// Phase 175. Set when the node works for the community (<c>Node:Community</c>): it is sent only requests whose sender
    /// accepted that, and earns for the account in it. Null: the operator's own node, or one before v3.136.
    InferHub.Shared.Community.NodeCommunity? Community = null);

/// <summary>
/// One row of a node's on-disk vector replica inventory, reported at registration so the
/// coordinator can skip re-pushing replicas that already match the hub's latest seqNo.
/// </summary>
public sealed record NodeReplicaInventoryItem(string Collection, long LastSeq);
