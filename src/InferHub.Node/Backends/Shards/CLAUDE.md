# InferHub.Node/Backends/Shards — agent context

**Scope: `src/InferHub.Node/Backends/Shards/`, the shard contracts in `src/InferHub.Shared/Fit/` (`GroupFit`, `ShardOffer`, `ShardSeed`, `ShardPlacement`), the hub's
`Services/NodeShardRegistry.cs`, `Services/ShardRelay.cs` and `Services/ShardContribution.cs`, and the lab in `deploy/lab/shards/`.** One model split by layers across
several nodes: the group estimate, a node's shard worker, the mTLS tunnel between nodes, the groups a coordinator assembles
(private cloud and community), the relay for nodes with no direct path — and since 142 the track that takes it past the 8B lab:
a 70B no node holds, (143) a member that loads its layers from its own copy of the file, (144) a group the coordinator places itself,
and (145) a request that survives a member vanishing and a member that takes its place back, (146) a draft model on the head, (147)
several requests at once, counted by the group's own engine, and (148) which node gave how much to groups, shown and never enforced;
(181) a community group whose ends stay on the operator's own node, gated on an attack that rebuilt every token from the middle.

> **Read the root `CLAUDE.md` first, then `src/InferHub.Node/Backends/CLAUDE.md`** (118's estimate, 95's `EngineProcess`, 120's
> management jobs — all used here). The invariants that bind hardest: **the RPC port is never reachable off the node**
> (llama.cpp RPC has no authentication), **a sealed node never joins a community group**, and since 142 **weights travel hub → node
> only** — a member that lacks a model file gets it through its coordinator's relay or supply (122–124), never from another node
> and never from the internet by itself.

**Split out in phase 142**, for 95's reason: the Backends file was at 1082 of its 1100 lines and the shard blocks (133–140) were
the largest coherent subtree the engines have nothing to do with. They moved verbatim.

## Related context

- The engines, the fit estimate and hub management: `src/InferHub.Node/Backends/CLAUDE.md`
- Node certificates (127), organisations (130), the sealed node and the relay it downloads through (122–124): `src/InferHub.Node/Control/CLAUDE.md`
- The engine measured against other engines, and why it stays (141): `deploy/CLAUDE.md`

## Decisions recorded here

### Phase 133 (a model no node holds, split by layers across several — the group estimate, and the shard lab that measured it)

Files: `src/InferHub.Shared/Fit/GroupFit.cs`, `ManagementJob.Machine` (`Fit/Management.cs`) answered by `Fit/HubManagement.cs`,
hub `Services/GroupFitService.cs`, `POST /api/admin/fit/group` in `Endpoints/ManagementEndpoints.cs`, the console's *Across
nodes*; the lab in `deploy/lab/shards/` (its README holds the measurements). Opens the sharded-models track (133–140).

**D1 — the group estimate is arithmetic in `InferHub.Shared`, over facts each node gave about itself.** One node reads the
model (its own 118 estimate, reader and cache — the first that can; a 400 from it is the link's fault and ends the
request); every other node is asked only `machine` (its `MachineFacts`, no network). *Rejected:* every node reading the GGUF
header — N Range reads, N opinions of one file. *Rejected:* the hub probing hardware — it has no such facts (120 D1).

**D2, load-bearing — whole layers, in proportion, the KV with its layers; alone is 118's own answer.** Per layer: weights ÷
block count + that layer's share of the KV at the context (spread over every layer — conservative for a hybrid); per member
118's working reserve once. A member offers 118's usable VRAM **plus** usable RAM for llama.cpp (the owner's 102 limits
applied): an `rpc-server` takes a device list, card and CPU. **Found live, two nodes from source:** counting the card alone,
each 256 GB box offered 23 GiB, so no group ever held what one node could not — and on paper a 16 GB card with 32 GB of RAM
holds more alone (118 adds them) than three such cards together. **Alone is 118's estimate for llama.cpp on that node** (card and RAM together, its disk check included), so the
two never disagree; a node that holds it alone is the answer, never a group. Otherwise members are taken largest first until
the layers fit, spread in proportion and never past a member's maximum; the head is the first member with free disk for
the file (RPC loads from the head and sends the weights). **Found live:** one node with the memory for every layer whose own
estimate says no (its disk) came out a "group of one" — it is now not a fit, with that node's own reason. *Rejected:* a byte
split — llama.cpp splits by layer, and a byte plan promises a fit a layer boundary breaks.

**D3 — every plan says what a split costs in words; the number is the lab's, here.** `why` names the members, that every
token visits each worker in turn, and which members run layers on their CPU. No tok/s constant in code — one box's network is
not everyone's. **The lab (2026-11-08, b12182 with `GGML_RPC=ON`, CPU, an 8B Q4 over three 2.5 GiB workers):** whole model
6.70 tok/s; split unshaped 6.42, LAN (0.7 ms) 6.05, internet (30 ms, 50 Mbit/s) **2.29**, far (120 ms) 0.59 — the same text,
character for character, at temperature 0 on every profile. A token costs nine to thirteen round trips with three workers
(RPC is a star through the head), so the round trip, not bandwidth, is the price: fewer, larger members. A reload over the
internet profile with the workers' `-c` cache took 180 s. **Track gate: passed** (internet above 1 tok/s).

**D4 — only what the owner allows is asked (120's consent), and every node is listed.** A node that refuses, is older than
3.93 (`'machine' is not a management operation`), or cannot read the model appears in `asked[]` with its sentence; nothing is
installed or started — the endpoint is read-only and audits nothing.

**Not established:** an `rpc-server` offering a card and the CPU together (the lab is CPU-only — D2's capacity assumes it);
GPUs in a group at all; real home networks (NAT, jitter, loss); models above 8B through RPC; more than three workers; a member's
memory reserved for groups (134 — the estimate counts it whole, as `why` says).

### Phase 134 (a node offers a slice of its memory to groups — a supervised llama.cpp RPC worker on loopback, the offer reserved)

Files: `Configuration/NodeOptions.cs` (`ShardOptions`, `Node:Shards`), `Backends/Shards/ShardWorker.cs`, `src/InferHub.Shared/Fit/ShardOffer.cs`
(`ShardOffer`, `NodeShardState`, `ShardBanner`), `MachineFacts.Shards`, `FitEstimator.Ram/Vram`, `GroupFit.Capacity`; `GET /api/control/shards`;
`ReportShardState` → hub `NodeShardRegistry` → `/api/admin/nodes` `shards`; the console's node pill; `deploy/lab/shards/node.Dockerfile`.

**D1, load-bearing — off by default, the offer is GiB, and there is no host key.** `Enabled`, `RamGiB`, `VramGiB`, `Port` (50052),
`Threads`, `Devices` (`-d`), `Cache` (`-c`), `Executable` (default: `ggml-rpc-server[.exe]` or `rpc-server[.exe]` beside a llama.cpp
engine's `Serve:Executable`, or in the PATH directory where a bare `llama-server` resolves). The worker always gets `-H 127.0.0.1`:
llama.cpp RPC has no authentication, so only InferHub's own tunnel (135) may ever reach it. A restart applies it. *Rejected:* a
`Host` key "for the lab" — the one invariant that keeps an unauthenticated tensor port off the network would be a setting.

**D2 — an `EngineProcess`, and "running" is the handshake answered, not the process started.** The worker asks it, every two
seconds until it answers, what a head asks first: `HELLO` (command 14 — `static_assert`ed "must be always 14" in
`ggml-rpc.cpp`), 24 bytes of connection capabilities; the answer's first three bytes are the protocol. Once answered it is not
asked again — a head connected holds the worker's one connection and a second caller would wait, not fail; the process exiting
takes "running" back. **Found live:** on Windows the worker's stdout to a pipe is fully buffered — its banner (`Starting RPC
server vX.Y.Z`, the device lines) arrives only when it exits, so a banner-driven "running" never came. The banner is still read
(where it arrives, it names the devices), and a line with "fail"/"error" becomes the sentence. **Found live:** llama.cpp's default
port 50052 was held on this box by an unrelated `LicenseService.exe`, and Windows reserves ranges (here 50172–50271) — both
appear as the worker's own "Failed to create server socket", in the node row. A node killed outright takes its worker with it (95's job).

**D3 — the group key is the RPC protocol.** Measured: winget b10424 answers 5.0.0, the lab's b12182 8.0.1; a head refuses a
worker of another major. A build number is no key (the lab build, without git, says `build 1`). `GroupFit` keeps the members on
the protocol with the most memory offered and names the rest in `why`. A node that announced none (no worker, or before 3.94) is not filtered.

**D4 — the offer is reserved and is all a group counts.** `FitEstimator.Ram/Vram` lower every engine's usable memory by it, with a
`why` line ("24 GiB of RAM is offered to groups (Node:Shards) — not counted for this node's own models", live). `GroupFit.Capacity`
is the offer (never more than 118 would give the node whole), device `offer:ram` / `offer:card+ram`; a node that offered nothing is
counted whole as in 133, and the plan says which. **The worker does not enforce the slice**: `rpc-server` has no memory flag (b10424
and b12182 `--help`), and a head lists it with the machine's whole memory (live: `RPC0: 127.0.0.1:50060 (261985 MiB …)`). What a
member holds is the plan's `--tensor-split`, which 136 sends; until then the offer is a promise the arithmetic keeps.

**D5 — the hub hears it as other node states.** At registration and on change, only when enabled; filed under the calling
connection's node (as 128's egress), because 136 will trust that row. The app shows the keys in Settings (schema-driven, no app release).

**Live (2026-11-08, from source):** shard-a offering 24 GiB RAM — the worker found beside winget's `llama-server.exe`, running,
protocol 5.0.0; a `llama-server --rpc 127.0.0.1:50060 --device RPC0 -ngl 999` on that machine loaded qwen2.5 0.5B through it (the
worker grew from 32 to 443 MB and cached the tensors) and answered at 95 tok/s. With shard-b offering nothing, DeepSeek V3.1's
Q3_K_S planned shard-b layers 0–55 (whole) + shard-a 56–60 (23 343 of its 24 576 MiB offer); the Q4/Q5 variants that fit both
whole in 3.93 no longer fit — the offer, not the machine, is what shard-a gives.

**Not established:** a worker reached from another machine (135); the slice enforced anywhere but the plan; a card offered
(`VramGiB`, `-d Vulkan0`) — only the CPU device was run; the console pill in a browser (the JSON was read).

### Phase 135 (nodes reach each other's shard workers through an mTLS tunnel the hub allows; the round trips in the console)

Files: `Backends/Shards/ShardTunnel.cs`, `Identity/NodeCredential.cs` (`TlsCertificate()`, `Thumbprint`), `ShardOptions.TunnelPort/
TunnelAdvertise`, the `ShardPeers` handler in `CoordinatorConnection`; Shared `Fit/ShardOffer.cs` (`ShardTunnelState`, `ShardPeer`,
`ShardPeerList`, `ShardPeerState`, `ShardTunnelWire`); hub `Services/NodeShardRegistry.cs` (`ShardPeerPublisher`, the address a
report came from), `NodeHub.ReportShardState`/`OnDisconnectedAsync`; the console's *Shard tunnels*; `deploy/lab/shards/tunnel-lab.sh`.

**D1, load-bearing — the hub decides who may connect, by certificate thumbprint, and both ends check.** `ShardPeerPublisher.Compute`:
a node is a peer while it is connected here, its worker is `running`, its tunnel listens, and it holds an **active certificate in
127's record** — the thumbprint sent is the record's, never what the node reported; peers share the certificate's organisation
(130). Each node gets `ShardPeers` (hub → node) only when its list changed, and an empty list when it stops being anyone's peer.
The TLS server accepts a client certificate only if its SHA-256 is in its latest list; the client accepts the server only if it is
the thumbprint listed for that peer. A list that drops a peer closes its open connections too. Republished on every shard report
and every disconnect, and a revoke aborts the node's connection (127 D5), so **revoke closes the door at once** (lab: seconds).
*Rejected:* trusting any certificate the coordinator's CA signed — a revoked node keeps its file, and there is no CRL. *Rejected:*
SignalR as the transport — 32 KB messages and every tensor through the hub.

**D2 — TLS over TCP on `Node:Shards:TunnelPort` (50053), one mode byte after the handshake:** `R` pipes to the local worker, `P`
echoes 8-byte frames. The node's 127 key and certificate, via a PKCS#12 round trip (Windows' TLS refuses an ephemeral key); the
certificate carries only client-auth EKU, which neither end checks — both decide by thumbprint. No certificate, no tunnel, and the
state says why. **Found in the lab:** a node enrolls when it first connects, after its hosted services start, so the tunnel waits
for the certificate (polls every 2 s) and then applies the list it may already hold — the hub does not send the same list twice.

**D3 — a loopback forward per peer** (`127.0.0.1:<free>`), shown as `peers[].local`; a head on this node uses it as an `--rpc`
endpoint. Anything on this machine can use it — the trust is between machines, the private-cloud premise; 138 revisits it.

**D4 — the round trip is measured through the tunnel**: a TLS connection, five pings, the median, every 30 s and at once on a new
list; in `peers[].rttMs` or `error`. The endpoint is the node's `TunnelAdvertise`, else the address its hub connection came from
(IPv4-mapped unwrapped, IPv6 bracketed) with the port — right on a flat network, wrong behind NAT or a proxy (139).

**The lab (2026-11-09, Docker, b12182, 8B Q4, 4 CPUs a node):** the split over three nodes' tunnels wrote **the same text as the
whole model**, at 6.29 tok/s unshaped against 6.42 for 133's plain RPC — TLS costs ~2 %; on `internet` 2.93 tok/s (133: 2.29 — the
head beside one worker keeps a third of the layers off the network). The matrix read 0.25–0.39 ms; shaping shard-c alone moved
exactly its pairs to 15.4 ms. Revoking shard-b emptied it from both lists and shard-a refused it by name. **Found in the lab:** a
worker without `-t` in a 4-CPU container ran the host's thread count and the split fell to 2.5 tok/s — set `Node:Shards:Threads`.

**Not established:** a node behind NAT (the endpoint from the connection is the router's — 139); nodes on two coordinators of an
active-active cluster (each hub lists its own connections only); a head that survives a lost worker (llama.cpp aborts — 137);
real WAN loss and jitter; the console matrix looked at in a browser (the JSON was read).

### Phase 136 (private cloud: the coordinator assembles a group the admin defined, and the split model answers like any other)

Files: hub `Services/NodeShardRegistry.cs` (`ShardGroupsOptions`/`ShardGroupDefinition`, `ShardPeerPublisher.ComputeGroups` and the
`ShardGroups` send, `ShardGroupStatus`), `GET /api/admin/shards/groups` (`ManagementEndpoints`), `NodeRegistry.ServesOnItsOwn` set in
`Program.cs`; node `Backends/Shards/ShardGroupHost.cs` (`ShardGroupHost`, `ShardGroupBackend`), `ShardOptions.AllowHead/ModelsDir/
HeadExecutable`, the `ShardGroups` handler; Shared `ShardGroupSpec/List/State/Worker`; the console's groups under *Shard tunnels*.

**D1, load-bearing — a group is configuration on the hub; the head is sent it only when every member is ready.**
`ShardGroups:<name>` (Head, Members by name or id, Model, Context). Ready = head and members connected, workers `running`,
tunnels open, every member in the head's 135 list, one RPC protocol. `ComputeGroups` runs inside the 135 publish (every shard
report and disconnect) and sends the head its whole list on change; a group that stops being ready is taken back. The admin
endpoint says per group ready or the first thing missing ("member 'shard-c' is not connected", "…is not one of shard-a's
peers"). *Rejected:* groups stored by an admin API — rule 4, and a group is a fleet decision like a profile.

**D2 — the head's owner consents on its own (`Node:Shards:AllowHead`), and the model is a file name** in `Node:Shards:ModelsDir`
(default: the llama.cpp engine's `Serve:ModelsDir`); a separator, `..` or a rooted path is refused. `HeadExecutable` default:
the llama.cpp engine's `llama-server` path, else the one beside the worker.

**D3 — the head runs `llama-server` under `EngineProcess`:** `-m <file> --rpc <own worker>,<forward per member> --device RPC0..n
-ngl 999 --tensor-split <offers, MiB> -c <context> --host 127.0.0.1 --port <free> --alias <group> [-t Threads]` — every layer on
a worker, the head's own worker first (135: a third of the layers then never cross the network). It waits for every member's
forward; running = `/health` 200, checked every 2 s.

**D4 — the model reaches the catalogue through the head's backend.** On a head only, `ShardGroupBackend` wraps the node's backend:
a request whose `model` is a running group goes to that group's `llama-server` (the same `UpstreamBackend` + `LlamaCppBackend`
shape a llama.cpp engine has), everything else to the node's own; the groups' names are added to the model list as chat
models, and a group change reports the list at once. **Found in the lab, twice:** (1) shard-a's own Ollama was down, so the node
reported its backend unhealthy and the hub refused the group's model with "every node holding model … reports an unhealthy
inference backend" — the hub now treats a node as serving a model it reports as a **running group** whatever its backend says
(`NodeRegistry.ServesOnItsOwn`, from the shard registry); (2) an own engine that lists null makes the node leave the hub's
inventory alone (69), so a group that stopped stayed in the catalogue — once a head has served a group, its list is said even
while its own engine is down.

**The lab (2026-11-10, `tunnel-lab.sh`, three nodes in Docker, b12182):** `POST /v1/chat/completions {"model":"llama-8b-split"}`
on the hub answered from three nodes, **the same text as the whole model** for the same chat request, 64 tokens in 9.8 s end to
end; streaming works. Revoking shard-c made the group not ready, the head stopped it, the model left `/v1/models`, and a request
got `model 'llama-8b-split' not found`. **Found on the published 3.96.0 image (fixed in 3.96.1):** the hub holds a
node's last model list while its engine is unhealthy (69), and that kept a stopped group listed for good; a held list now keeps
the engine's models only — a group's model is known by its digest (`ShardGroupState.Digest`).

**Not established:** a head that keeps answering while a member is replaced (137 — today the group stops and restarts when the
member is back); a fit check before starting (llama.cpp refuses and the state carries the sentence); groups across an
active-active cluster; a GPU in a group; models above 8B through a group.

### Phase 137 (a group survives a member leaving: spares, a 503 with the reason in between, a drain before a planned stop, the layers shown)

Files: hub `Services/NodeShardRegistry.cs` (`ShardGroupDefinition.Spares`, readiness in `ComputeGroups`, `ShardGroupStatus.
Substitutions`, `WhyGroupIsNotServing`, `Watch`), `NodeRegistry.WhyGroupIsNotServing` → `Endpoints/InferenceCore.cs` (the 503);
node `Backends/Shards/ShardGroupHost.cs` (`Acquire`/`Lease`, `stopping`, `DrainAsync`, `Unavailable`, `LayersAsync`); Shared
`ShardLayers.Split`, `ShardGroupLayers`, `ShardGroupState.Draining`; the console's layers; `deploy/lab/shards/survive-lab.sh`.

**D1, load-bearing — a member is ready only if its owner lets it share now; a spare stands in for one that is not.** Ready adds
"not cordoned" and "not paused by its owner" (113/116: idle, paused, out of hours, the allowance used) to 136's list. `Spares` are
tried in order for each member that is not ready, each once, never the head; the status names it ("shard-d stands in for shard-c
(member 'shard-c' is not connected)"). With groups configured the publisher also watches the registry (`Watch`), so a pause or
a cordon is acted on at once, not at the next shard report. *Rejected:* the hub picking any idle node — the members of a private
cloud are the admin's (138 picks from a pool).

**D2 — a configured group that answers nobody is a 503 with Retry-After 15 and the reason**, never 69's 404: in the dispatch path,
after "nobody holds it", `WhyGroupIsNotServing` — *not running: <why>*, *reassembling: <substitution>* or *starting on <head>*.

**D3 — the head drains before it stops a group.** A group leaving `running` goes to `stopping`: no new lease (a request that still
reaches the head is refused "draining", not handed to the node's own engine), the leases in flight finish — up to 60 s — then the
process stops. The same name starts again only after that: two `llama-server`s on one worker would hold the layers twice. Every
request on a group holds a lease (`ShardGroupBackend` → `Acquire`), streams included.

**D4 — the layers are llama.cpp's own rule over the split.** The block count from the head's GGUF header; layer `il` of `n` (the
output is `il = n`) goes to the first device whose cumulative, normalized share exceeds `il / (n + 1)` — `std::upper_bound` in
`llama-model.cpp`. 8B, three equal offers: 0–10, 11–21, 22–31 + output.

**Found in the lab: the node images could not save a setting.** `node.local.json` — what the control API and the app write on a
live change — defaulted to `/app`, which the image's `app` user cannot write, so pausing shard-b through its control API was a 500
(*could not write /app/node.local.json*). Every node Dockerfile now sets `INFERHUB_NODE_LOCAL_SETTINGS=/data/node.local.json` — the
sixth path of the `/app` family the node Dockerfile's own comments list (replicas, node id, retrieval, tool scratch…).

**The lab (2026-11-11, `tunnel-lab.sh` + `survive-lab.sh`, four nodes, shard-d the spare):** revoking shard-c gave every request a
503 with Retry-After 15 and *group 'llama-8b-split' is reassembling: shard-d stands in for shard-c*, for 57 s; then the group
answered with **the same text as before**, the layers moved to shard-d (22–31 + output). Pausing shard-b through its own control
API during a 200-token request: the head showed `draining`, that request completed (200 tokens), the next got a 503 naming why.

**Not established:** a request in flight on a worker that *vanished* (llama.cpp aborts the head; the request fails with its error
— the drain is for planned leaves; 145 D1 waits and sends it again); choosing a spare by fit; GPUs; models above 8B. *Corrected in
145:* this note said a member coming back left the group on its spare — the computation is stateless, so it took the slot back at
once (two reloads for a member that flaps); 145 D3 makes it wait.

### Phase 138 (community: a node opts in with the risk stated, the coordinator picks the members, a client accepts per request)

Files: node `ShardOptions.Community/CommunityAcceptRisk/JoinsCommunity/CommunityProblem`, the worker's `community` in its state,
`SealedMode` (the door); hub `ShardPeerPublisher.Compute` (peers across organisations), `ShardGroupDefinition.Mode/Workers`, the pick
in `ComputeGroups`, `IsCommunityGroup` → `NodeRegistry.IsCommunityGroup` → `InferenceCore` (the 403, `CommunityHeader`) and
`/v1/models` (`owned_by`); Shared `NodeShardState.Community`, `ShardGroupSpec/State.Community`; the console's pills;
`deploy/lab/shards/community-lab.sh`.

**D1, load-bearing — three separate yeses: the machine's owner, the admin, the client.** The user's terms (2026-11-08): in community
mode whoever sends a prompt accepts that other nodes may see it; encryption is deferred. A node joins only with `Community` **and**
`CommunityAcceptRisk` in its own configuration — one without the other is ignored and said in its shard state; `Node:Sealed` with
`Community` refuses to start (a door in 122's list), and the hub never counts a node that registered sealed. The admin defines a
`Mode: community` group. The client accepts **per request** with `X-InferHub-Community: accept`, or gets a 403 that says what and how
— both dialects, one check at the top of the dispatch. *Rejected:* a per-key flag alone — the key's owner is not always the person
typing the prompt; the header puts the choice in the request that carries it.

**D2 — community nodes are peers across organisations.** 135's rule (same organisation) **or** both community and neither sealed.

**D3 — the coordinator picks the members.** `Workers: N`; the head must have joined too (it sees every prompt). Members: connected
community nodes, not sealed, ready (137 D1), peers of the head, on its protocol — the largest offers first, ties by name. Fewer than
N is "only k community node(s) can take part now; the group wants N". A member leaving is just the next pick.

**D4 — a client sees it.** `/v1/models` lists the group with `owned_by: inferhub-community`; the console marks the node and the group.

**The lab (2026-11-12, `community-lab.sh`):** shard-a/b/c opted in, shard-d (same offer) did not, shard-s sealed with `Community` on.
The hub picked shard-b and shard-c, never shard-d; shard-s exited naming the door; `/v1/models` said `inferhub-community`; a chat
without the header got the 403 (and `/api/chat` too), with it the answer.

**Not established:** organisations in the lab (cross-organisation peering is covered by `ShardPeersTests`); a client library that
sends the header (none yet); anything that hides a prompt from the machines in a group — there is nothing, by the user's choice.

### Phase 139 (community across NAT: two nodes with no direct path meet at the coordinator's relay, under the same mTLS)

Files: hub `Services/ShardRelay.cs` (`ShardRelayOptions`, `ShardRelay`), `ShardPeerPublisher` (`MayReach`, the `relay` on a peer and
on a list, `Keep`), `GET /api/admin/shards/relay`; node `ShardOptions.TunnelRelay`, `ShardTunnel` (`WaitAtRelay`/`StandbyAsync`,
`DialAsync` direct-then-relay, `via`); Shared `ShardRelayInfo`, `ShardRelayWire`, `ShardPeer.Relay`, `ShardPeerState.Via`,
`ShardTunnelState.Relay/RelayError`; the console's *relay* pills; `deploy/lab/shards/relay-lab.sh`.

**D1, load-bearing — the relay carries 135's mTLS and reads none of it; a direct path is tried first, every time.** A node behind
a home router dials out and cannot be dialled (135 D4's address is the router's). With `ShardRelay:Enabled` the coordinator
listens on `Port` (50054, plain TCP); a node with `Node:Shards:TunnelRelay` keeps three connections dialled out to it, waiting; a
peer that cannot connect directly (3 s) dials the relay and names it; the relay joins the two sockets and copies bytes. The TLS
handshake of 135 then runs *through* the pipe — the same certificates, the same thumbprints — so who may reach a worker is still
135 D1 and nothing else, and the relay sees ciphertext (rule 7). The measurement tries direct again every round, so a pair that
can connect never stays on the relay; `peers[].via` says `direct` or `relay`. *Rejected:* a relay that terminates TLS (a second
place that decides); hole punching (a second protocol, for a speed-up nobody measured the need for); SignalR (the invariant).

**D2 — a node proves itself to the relay with an HMAC over the relay's nonce, keyed by a secret from its hub connection.** The
hub sends each opted-in node `relay {host, port, nodeId, key}` with its peer list (`host` null = the host of the coordinator URL the
node already dials); the relay sends 16 random bytes, the node one line (`IHR1 L|D <id> <target> <hmac>`), the relay one byte — or
`-` and the sentence. A waiting connection gets `.` every 20 s (a NAT forgets silence; 75 s of it and the node redials) and `!`
when paired. The key never crosses the relay's wire. An unknown node and a wrong proof get the same answer. *Rejected:* the node's
certificate at the relay — the hub would need a server certificate nodes can verify, to protect bytes already protected.

**D3 — the relay joins only nodes the hub's last lists made peers; a node that left them loses its place at once.** Every publish
gives the relay the set that may use it (`Keep`): a node not in it loses its key, its waiting connections and each pair it is part
of — revoke still closes the door in seconds, on this path too. At most `MaxPairs` (64) pairs, 8 waiting per node; a dial waits
`WaitSeconds` (5) for the node it asked for.

**D4 — off on both sides, and both owners say yes.** The hub's owner gives a port and bandwidth; a node's owner accepts its tensors
going by way of a third machine. A peer is marked `relay` only if it opted in, and the relay is used only when both ends did. In
memory (rule 4); sockets and `HMACSHA256` from the framework (rule 5). A relay that is enabled and cannot listen fails startup.

**Not established:** real routers (a Docker network that routes nothing stands in for NAT — no symmetric NAT, no idle timeouts
shorter than 20 s, no loss); the relay's cost on a real uplink (in the lab the coordinator is on the same host); a cluster (each
coordinator relays for its own connections only); TLS on the relay port itself (the hello is in the clear — it carries ids and
an HMAC, never the key).

### Phase 140 (verification day: both modes end to end on the published images, in one command)

`deploy/lab/shards/verify-lab.sh <version>` pulls the published coordinator and node, checks the labels (`VERIFY_REVISION`
requires the commit), builds the lab node on the published one, runs `tunnel-lab.sh`, `survive-lab.sh`, `community-lab.sh` and
`relay-lab.sh` and greps their transcripts: PASS or FAIL per claim, exit 0 only when all held. **It is not a second
implementation** — a check and what a person runs by hand are one file. Not a CI job: it needs an 8B model, five containers and
ten minutes of CPU. What the run found and the whole track's "not established" list: `.claude/release-notes-v3.100.0.md`.

### Phase 142 (the gate of the second track: a 70B no node holds answers from a group, and a load says how far it is)

Files: `Backends/Shards/ShardTunnel.cs` (`CopyCounting`, a forward's `sent`), `ShardGroupHost.cs` (`SentByNode`, `Running.WithSent`/
`SentMoved`, `LayersAsync`'s share), Shared `ShardPeerState.SentBytes`, `ShardGroupLayers.ExpectMiB/SentMiB`; the console's group
row; `deploy/lab/shards/tunnel-lab.sh` (knobs). Opens the track `plan/roadmap-v3.102-shared-compute.md` (142–149).

**D1 — the gate passed: a model above every node's memory runs, and it loses less to the network than the 8B did.** Lab
(2026-11-16, one PC, b12182, CPU): WizardLM 70B Q4 (80 layers, 36.2 GiB) over three nodes in 18 GiB containers, each offering 14 GiB,
16 CPUs each — layers 0–26, 27–53, 54–79 + output, 12.4–12.7 GiB held per node. Through the hub: **the same text as the whole
model** (72 tokens, character for character), **1.75 tok/s against 1.87 whole (94 %)** unshaped; with 30 ms of round trip and
50 Mbit/s on every node **1.21 tok/s (65 %)** — the 8B kept 47 % there (141), because a 70B token is mostly computing and the
round trips are the same few. Until it answers: 200 s, 24.5 GiB through the tunnels. A reload over the shaped network with
the members' caches (134's `-c`): 247 s and **about 270 MiB across the network instead of 12 GiB a member** — the cache is keyed by
the tensors' own hash, which is what 143 builds on.

**D2, load-bearing — a load's progress is counted where the bytes leave: at the head's forward, per member, since the group
started.** A 70B is minutes of `starting` (hours on a home uplink) and the state said nothing. Each forward (135 D3) counts what
it carried to its peer; a group remembers the count at its start; `layers[]` carries `expectMiB` (the file's bytes × that
member's share of the blocks) and `sentMiB`. The head's own worker has neither — it is beside the head, not behind a tunnel.
While a group is starting the head reports at most every five seconds, and only if the count moved. The hub passes the state
through untouched, so only the node changed; a head before 3.102 sends neither field and the console shows the layers as before.
*Rejected:* reading `llama-server`'s log — it prints dots, not devices. *Rejected:* asking the workers — a head holds a worker's
one connection (134 D2). **Known limit:** a `llama-server` relaunched inside one group (it died, 95's supervisor restarted it)
keeps the first load's count, so a cached reload reads "sent" above its share; the console caps the figure at the share.

**D3 — the lab's big model lives in a Docker volume.** Found on the published 3.101.0 images: with the file bind-mounted from
Windows the head paged 13.9 GiB of it in twelve minutes (≈20 MB/s through the mount) and had sent no member a byte. From a named
volume the same load is 200 s. `LAB_MODEL_DIR` takes a volume's name as it takes a directory; `LAB_NODE_MEMORY`, `LAB_OFFER_GIB`,
`LAB_CPUS`, `LAB_CONTEXT`, `LAB_WAIT`, `LAB_MAX_TOKENS` size a run. llama.cpp loads the members first and the head's own worker last.

**Not established:** GPUs (CPU only, one host's cores and memory bandwidth shared by every node); a load at a real uplink's speed
(24.5 GiB at 50 Mbit/s is about 70 minutes — computed; the lab's first load ran unshaped); a member leaving a 70B group (137's
lab was not rerun at this size); more than three members; models above 70B; several requests at once.

### Phase 143 (a member loads its layers from its own disk: it fills its worker's cache from its copy of the file, and the head sends hashes)

Files: Shared `Fit/ShardSeed.cs` (`ShardSeedSpec/List/State`, `ShardSeedPlan`), `GgufTensor.Type/Dims/Bytes` + `GgmlTypes` in
`Fit/GgufHeader.cs`, `NodeShardState.Seeds`; node `Backends/Shards/ShardSeeder.cs`, `ShardWorker.CacheRoot` (+ `LLAMA_CACHE` on the
worker), `ShardOptions.CacheDir`, `ShardGroupHost.ModelFile` one directory down, the `ShardSeeds` handler; hub `ShardPeerPublisher.
ComputeAll` (the assignments, the hold, `ShardGroupStatus.Loads`), `loads` on `GET /api/admin/shards/groups`; the console's cache rows;
`tunnel-lab.sh` `LAB_MEMBER_DISK`, `LAB_SHAPE`.

**D1, load-bearing — the hub tells each member its place in the split before the head loads, and waits for it.** Once a group is
otherwise ready, every member is sent `ShardSeeds`: the model's name, the group's weights in the head's order and its index — what
`ShardLayers.Split` (137 D4) needs to name its layers from its *own* file's block count. Its answer is keyed by the hub's
`group|model|index|weights`, so a substitution or a new offer is a new question. A member that reports `seeds` (≥3.108, worker with
`-c`) holds the group back while it has not answered (*waiting for shard-b to say whether it holds …*) and while it fills (*…filling
its cache from its own copy of … (x of y MiB)*); `absent` or `failed` never holds it — that member is loaded over the network, as
before, and `loads[]` says which and why. A member that reports no `seeds` is never waited for. **The cache is content-addressed, so
the worst a wrong file can do is miss** — no answer can change. *Rejected:* the member asking the head which tensors it will get — a
head holds a worker's one connection (134 D2), and the split is the hub's arithmetic already. *Rejected:* the hub sending the file
itself — 122–124 already deliver it (98's download through the relay and supply); this phase only stops the head re-sending it.

**D2 — the gate of the track, read from source and then measured: `rpc-server -c` is filled without a patch.** b12182: the client
asks `SET_TENSOR_HASH` for a weight tensor above `HASH_THRESHOLD` (10 MiB) with the FNV-1a 64 of its bytes; the server answers from
`<cache>/<hash as %016x>`, a file of exactly those bytes. An RPC device reports no host buffer, so the loader sets each tensor whole
(no chunked async upload) and the bytes are the GGUF's own. So the size must be `ggml_nbytes` — a row of `ne[0] / block` blocks of
the type's size (`GgmlTypes`, from `ggml-common.h`'s `static_assert`s) — **not** the gap to the next offset, which carries the
alignment padding (118's `TensorBytes` stays gap-based; its estimate does not care). A type the table does not know is left out:
sent, never wrong. **What stays on the wire is llama.cpp's**: every tensor at or under 10 MiB — for an 8B's 4096-wide layers that
includes `attn_q`/`attn_output` (9 MiB each) and `attn_k`/`attn_v`; for a 70B mostly `attn_k`/`attn_v`.

**D3 — the worker is told its cache directory, and a reader never sees half a tensor.** `CacheRoot` is `Node:Shards:CacheDir`, else
what `rpc-server` picks itself (`LLAMA_CACHE`, `%LOCALAPPDATA%`, `~/Library/Caches`, `$XDG_CACHE_HOME`/`~/.cache`, then
`llama.cpp`), and the worker gets it as `LLAMA_CACHE` — so the two cannot disagree and a cache made before 3.108 is where it was.
`rpc-server` answers a hash from any file of that name (it does not check the size against anything but its buffer), so each tensor
is hashed while it is copied into `.inferhub-<guid>.part` and renamed only when whole. One assignment at a time (one disk).

**D4 — an assignment filled before is not read again.** `<cache>/inferhub-seeds/<model>.<first>-<count>[-out].json` records the file's
length and write time and the hashes; while they match and every hash's file is there with its size, the answer is `ready` at once.
Outside `rpc/`, so llama.cpp never reads it. Free disk is checked first (the share + 1 GiB, the deepest mount holding the cache);
too little is `failed` with the numbers, and the head sends. **Disk cost: that member's share of the model, kept** — `rpc-server`
never evicts its cache, and nothing here does either.

**The lab (2026-11-20, `tunnel-lab.sh`, b12182, CPU, the 8B over three nodes, members holding the file with `LAB_MEMBER_DISK=1`):**
a first load sent shard-b **248 MiB of its 1 528** and shard-c **225 of 1 389** (without the file: 1 287 and 1 581 — 2 868 MiB in
all against 473, −84 %), and the group wrote **the same text as the whole model in one container**, character for character. With
every node shaped from its start to 15 ms and 50 Mbit/s (`LAB_SHAPE`), the first load to an answer took **165 s instead of 582 s**.
Filling the caches (1 039 and 1 355 MiB) is read and written on the member's own disk before the head starts.

**Not established:** the file reaching a member through the hub in the lab — the lab mounts it; delivery is 98 and 122–124
unchanged, and their own tests stand; a 70B filled this way (the arithmetic is the 8B's, and 142's cached reload already sent ~270 MiB
a member); a GPU worker (`-d Vulkan0`) — whether a card's buffer takes the same `SET_TENSOR_HASH` path was not run; a llama.cpp
build other than b12182 (the threshold, the hash and the file name are its code, not a protocol promise).

### Phase 144 (the coordinator places a group itself: the admin names the model, the files, the offers and the round trips do the rest)

Files: Shared `Fit/ShardPlacement.cs` (`ShardModelFile`, `PlacementCandidate`, `ShardPlacement.Place/Need/Holds`), `NodeShardState.
Models/MayHead`; node `Backends/Shards/ShardModelScanner.cs` (reported by `ShardWorker.State`); hub `ShardGroupDefinition.IsAuto/
SettleSeconds`, `ShardPeerPublisher.Place/Broken/Replace/Wake` and `Unavailable` (137 D1's checks, now shared), `ShardGroupStatus.
Placement/Mode`; `mode` + `placement` on `GET /api/admin/shards/groups`, `POST /api/admin/shards/groups/{name}/replace`; the console's
*Group files* column and auto rows; `tunnel-lab.sh` `LAB_AUTO`, `LAB_SLOW`.

**D1, load-bearing — the objective is the head's sum of round trips to its members, then fewest members, then members that hold
the file.** Every token goes to each worker and back in turn (141), so those round trips add up and bandwidth hardly counts. A head
is any node that reports the file and `MayHead`; for each, every subset of its reachable peers on its RPC protocol (exact, over the
12 nearest) is checked against the memory rule and the smallest sum wins, compared to 0.1 ms so jitter is not a preference. **The
memory rule is exact for a split by offers**: each worker uses `(W + K) · offer / Σ` + reserve (133's 512 MiB + context/100), so all
fit when `(W + K) ≤ Σ · (1 − reserve / smallest)`. A head that holds the model alone is told so — a group is never formed for it.
*Rejected:* 138's largest-offers-first — it ignores the matrix the console already draws; a greedy nearest-first — it takes a near
small node and then needs a third.

**D2 — a node reports its group files and its consent to head.** `Models` (name, MiB, layers, KV per token, from the header; a split
GGUF once, by its first part, with every part's bytes) and `MayHead` (`Node:Shards:AllowHead`), found exactly as `ModelFile` finds
them (the directory, then one down). Scanned in the background at most every 30 s, a header re-read only when size or time moved.
Null before 3.109: such a node is never a head (it may still be a member).

**D3 — a placement is kept while it can run, and made only on a fleet that holds still.** Kept in memory (rule 4) while the head
and each member pass 137 D1, the head still holds the file and may head, and the offers still hold the model; when not, the reason
is kept until the next placement says it (*placed again: shard-d is cordoned*). Made only when (a) the candidates, their files,
offers and who may reach whom have not changed for `SettleSeconds` (30) — a timer looks again, nothing else would on a quiet fleet
— and (b) the candidate head has measured a round trip to every peer. **Found in the lab:** without (a), shard-a and shard-b
connected first, the group was placed on them 20 ms apart and kept, before shard-d (0.3 ms) had enrolled. A better number never
moves a running group — a reload is minutes (142); `POST …/replace` does it on purpose.

**The lab (2026-11-21, `LAB_AUTO=1 LAB_SLOW="b c" LAB_MEMBER_DISK=1`, b12182, CPU, the 8B, four nodes offering 3 GiB, only shard-a
may head):** settled 30 s, then placed on **shard-d (0.30 ms)**, leaving out shard-b (20 ms) and shard-c (21 ms) — a + one member
holds the 8B at 2 048 tokens (5.6 of 6 GiB). Containers up to an answer: **80 s**. 64 tokens: **9.9 s** through d. `docker stop
shard-d`: settled 30 s, placed on **shard-c**, which filled its cache from its own copy, running **52 s** after the stop; the same
64 tokens took **11.8–12.3 s**. The text was **identical** through b (the first, wrongly placed run), d and c.

**Not established:** a real network — every round trip here is netem on one PC; that the sum of round trips predicts speed beyond
this one comparison (it is 141's model, not re-measured per placement); more than four nodes or the 12-peer cut; GPUs; a fleet
whose nodes come and go faster than `SettleSeconds` (it would wait as long as they do).

### Phase 145 (a request that died before the caller received anything is sent again once the group runs again; a member that returns takes its place back once it holds still)

Files: hub `ShardGroupDefinition.RetrySeconds/FailBack`, `ShardPeerPublisher` (`standIns`/`backSince` in `ComputeAll`, `Returned` and
the lost nodes in `Place`, `RetryWindow`, `Interruptions`), `NodeRegistry.GroupRetryWindow/GroupInterruptions` (wired in `Program.cs`),
`Endpoints/InferenceCore.cs` (`DispatchWithGroupRetryAsync`, `WaitForGroupAsync`, `PrependedReader`); `substitutions` on `GET
/api/admin/shards/groups` and in the console; `deploy/lab/shards/retry-lab.sh`, `tunnel-lab.sh` `LAB_RETRY`/`LAB_SETTLE`. No node change.

**D1, load-bearing — a group request that fails before the caller received anything waits at the hub for the group, then goes
again.** `RetrySeconds` (0: as 3.109). Counts: a blocking failure that is not a 4xx, a stream whose *first* chunk is the node's
error (a refusal's `status` 4xx excluded), a head that dropped. A vanished member takes llama.cpp's head down, so the request fails
in seconds while the hub may not yet know why; the wait therefore needs the group serving again **and** either an interruption the
hub saw since the failure (`Interruptions`: a group that served and then did not, counted at every look) or 5 s — so a retry never
races the disconnect. Sent again as often as that happens before the deadline; after it, the first error as it was. A blocking
request has given the caller nothing at any point before its end, so it is retried whole; a stream that sent a token never is (a
second answer spliced on). *Rejected:* retrying on the node — the head cannot reassemble anything, the spare is the hub's.

**D2 — with RetrySeconds, a request that arrives while the group reassembles waits too**, in the "nobody serves it" branch, then
137 D2's 503 if it still serves nobody. It holds its admission lease meanwhile — it is in flight.

**D3 — a member that returns takes its slot back from its spare only once it has been able to take part for `SettleSeconds`.**
Found reading the source for this phase: a private group is computed afresh on every look, so a member was back in its slot the
moment it could take part, and one that dropped and returned cost two reloads (minutes each at 70B, 142). Per `group|slot` the hub
remembers the spare standing in while the group is sent; the member's return starts a clock and until it reaches `SettleSeconds`
the spare keeps the slot (*shard-d stands in for shard-c, which is back: it takes its place back in 29 s*, a timer looks again).
A group that was not sent has nothing to reload, so it takes the member at once; the spare already standing in keeps the slot
when an earlier spare comes back. *Rejected:* a new knob — 144 named this number.

**D4 — `FailBack: true` on an auto group places it again when a node its placement lost is back and settled.** Off by default (144
D3 unchanged: a kept placement moves only when it cannot run). The lost nodes are remembered at each break, each return is a
reason once (*placed again: shard-c is back*), and the new placement may or may not use it.

**The lab (2026-11-22, `tunnel-lab.sh` with `LAB_RETRY=180 LAB_SETTLE=30 LAB_MEMBER_DISK=1` + `retry-lab.sh`, b12182, CPU, the 8B):**
a 128-token blocking request (20.8 s alone) was running when `docker kill shard-c` hit, 6 s in: it answered **200 after 41.3 s with
the same text** — the hub took the group back, shard-d stood in from its own cache, the head reloaded and the request went again. A
request sent in the gap waited 9.5 s and answered 200 (3.109: a 503). `docker start shard-c`: re-registered, the status said *takes
its place back in 29 s*, shard-c had its slot 30 s later; a request sent during that reload answered 200 after 11.6 s; the text was
the same again. **Found in the lab:** `substitutions` was never on the admin endpoint (137 named it in the status only) — added.

**Not established:** a real network and a real loss (a killed container closes its sockets at once; a cable pulled leaves the hub
waiting for SignalR's timeout, which counts against `RetrySeconds`); a 70B reload inside `RetrySeconds`; community groups — their
pick is still the largest offers on every look, so a larger node arriving moves one; a request that died *after* its first token
(it fails, as before).

### Phase 146 (a draft model on the head: one pass across the group checks several tokens — measured past 141's rule first)

Files: `ShardGroupSpec.Draft/DraftTokens` and `ShardGroupState.Draft` (`Fit/ShardOffer.cs`, additive, absent when unset), hub
`ShardGroupDefinition.Draft/DraftTokens`, the head's `ShardGroupHost.Arguments/DraftFile`; the lab's `compose.draft.yaml`,
`compare-engines.sh` `rpc-draft` + `inferhub-group-draft`, `report.mjs`'s draft rule, `tunnel-lab.sh` `LAB_DRAFT`. Research note
`docs/research/draft-model-on-the-head.md`, run files `docs/research/runs/2026-11-23/`.

**D1, load-bearing — the draft runs on the head's own CPU, by flag.** `-devd none -ngld 0`. Left to llama.cpp the draft follows
`--device`, and a head names only its RPC devices (136 D3), so every drafted token would be computed across the network — the cost the
draft exists to save. Read from `llama-server --help` at b12182.

**D2 — the gate was 141's rule, and it passed only far away.** Same engine and same whole model on both sides, so the ratio is the
draft against the same star without it, per prompt: *adopt* at ≥ 1.25× on every prompt at some shaped round trip. The variant was
chosen *before* the gate by a sweep at 30 ms (`sweep-30ms.jsonl`: 8 / 4 at p-min 0.75 / 3 / 6 at 0.6 tokens a pass, all 0.92–1.05×);
6 at 0.6 accepted 83–87 % of its drafts. **The gate (2026-11-23, b12182, CPU, the 8B over three 2.5 GiB workers, Llama 3.2 1B Q4_K_M as
the draft, three repetitions):** short / long **1.09× / 1.04× at 0 ms, 1.03× / 1.12× at 30 ms, 1.44× / 1.39× at 120 ms** (0.62 →
0.89 tok/s), the whole model's text every time. **Why only far:** on these CPUs a pass that checks five tokens costs nearly two that
check one, and the draft takes the head's cores between passes — a saving of round trips pays only once round trips dominate. **The
price:** the long prompt's first token 1.8–3.3 s later (the draft reads the prompt too), ~30 % more bytes per token (0.90 against
0.69 MB: a pass carries every drafted token's activations, accepted or not), 0.75 GiB more on the head.

**Through the product (2026-11-23, `tunnel-lab.sh` `LAB_DRAFT`, images built from source, the 8B over shard-a/b/c):** the group's
state said *draft llama32-1b.gguf on this node's CPU, up to 6 tokens a pass*; against the same group without it **1.07× / 1.19× at
0 ms and 1.33× / 1.74× at 120 ms** (long prompt 0.98 → 1.71 tok/s; the draft's runs spread 1.18–1.72), the whole model's text every
time. More than the bare star; a group's head holds layers itself (136), one fewer remote hop a pass — whether that is why is not
established. `runs/2026-11-23-group/`. **Found running it:** `compare-engines.sh` wrote docker's
error into `meta.json` for an image that is not there (a source-built run); one line or `missing` now.

**D3 — `ShardGroups:<name>:Draft` names a second file in the head's models directory; a head without it runs without one and says so.**
`DraftTokens` 1–32, 0 = the measured six; the 0.6 floor is fixed (one measured variant, not a knob nobody measured). A missing draft
costs speed, never the answer, so the group starts and `ShardGroupState.draft` carries *no draft: 'x' is not in …; runs without one*
— not a failed group. An auto group's head is still chosen by the model file alone (144 D1); the draft does not move a placement.
*Rejected:* a draft on a member (its guesses would cross the network); ngram speculation (no file, but a chat rarely repeats itself);
turning it on by default — 1.03–1.19× at 0–30 ms is little for the price above.

**Not established:** GPUs (a card checks five tokens for nearly the price of one — the gain could be larger, or the draft too slow beside
it); a real network (netem delay only); models beyond the 8B (a 70B's own draft is a family question: same vocabulary); several
requests at once with a draft (147 did not run them together); the draft on a sealed or community head beyond what the head already holds.

### Phase 147 (several requests at once: the head reports the group's own slots, and `Slots` sets them — measured first)

Files: `ShardGroupSpec.Slots` and `ShardGroupState.Slots` (`Fit/ShardOffer.cs`, additive, absent when 0/null), hub
`ShardGroupDefinition.Slots`, the head's `ShardGroupHost.Arguments/SlotsOf/SlotsAsync` and `ShardGroupBackend.ListModelsAsync`; the lab's
`concurrency.sh` + `compose.parallel.yaml` + `compare/burst.mjs` (the bare engine), `group-concurrency.sh` (through the hub, before/after),
`tunnel-lab.sh` `LAB_SLOTS` / `LAB_SLOT_WAIT`. Run files `docs/research/runs/2026-11-24-concurrency/` and `…-group-{v3.111.0,source,source-slots2}/`.

**D1 — measured first: a group's engine batches, and it pays.** llama.cpp's star (b12182, the 8B over three 2.5 GiB workers, CPU, two
repetitions, 48 tokens, the same prompt, temperature 0), tokens per second across K requests sent together, ×one request: **with `-np 4`
1.62× / 2.22× (K=2/4) at 0 ms, 1.66× / 1.79× at 30 ms, 1.63× / 2.35× at 120 ms; with `-np 1` 1.00–1.19×** (queued: four at 120 ms end at
319 s, against 132 s with four slots). The text was a single request's in every one of those runs. **The round trip is not paid once for
all of them**: at 30 ms a pass of four cost 0.75 s against 0.33 s for one, more than the 0 ms compute difference (0.26 vs 0.16 s) — what
grows with the batch on the network is not established. **Already true before this phase:** with no `-np`, llama.cpp b12182 chooses four
slots with one shared context (`/props`: `total_slots` 4, `n_ctx` 4096) — a group could always batch; the hub did not know.

**D2, load-bearing — the head reports each group's slots as its own engine answered them.** `ShardGroupBackend` listed a group's name with
no `slots`, so the hub fell back to the node's `ModelSlots` (109 D2) — the head's *own* engine's count, `1` for a default Ollama
(`OLLAMA_NUM_PARALLEL` unset). With `Queue:SlotWaitSeconds` on, the hub then held a group's requests one at a time. Measured on the published
3.111 images, `SlotWaitSeconds=20`, four chats at once: 28.5 s, first tokens at 0.2 / 7.9 / 15.7 / 20.3 s, `waited 6, sentAnyway 2`. On
this release: `slots: 4` in the group's state and `slotsByModel`, 14.8–15.8 s, first tokens all within 3.2 s, nothing held, the same text.
The watch asks `/props` once the group answers `/health` (109's `TotalSlots` reading); a head that cannot ask lists no count, as before.

**D3 — `ShardGroups:<name>:Slots` gives the count, and `-kvu` with it.** llama.cpp shares one context among its slots only when it chose
the count: `-np 4` alone gave `n_ctx` **1024** a slot out of `-c 4096`; `-np 4 -kvu` gave 4096 (both read from `/props`). A group's
`Context` is what the admin set for one request, so a count given here never cuts it. 0 = llama.cpp's own choice (no flag, byte-identical
arguments); at most `MaxSlots` 64. Through the hub, `Slots=2` put `-np 2 -kvu` on the head and `slots: 2` in the hub's view.

**Found, not changed — 110's check is not atomic for a burst.** With `Slots=2` and four chats at once, the hub held none
(`waited 0`): all four saw a free slot before the first was counted, and two queued in the engine instead (first tokens at 11.9 s).
For a group (one head) the caller sees about the same; for a fleet it is 110's own behaviour on any burst. *Fixed in 155* (`src/InferHub.Coordinator/Services/CLAUDE.md`). **Also found:** in that run
two of the four answered with a different temperature-0 text — a batch of two with a reused prompt; llama.cpp promises no identical
numbers across batch shapes. Every four-slot run kept the text.

**Not established:** GPUs; a real network (netem delay only); a 70B with several slots (its KV pool is the head's memory); slots together
with a draft (146) — llama.cpp runs both, unmeasured here; why a batch costs more round-trip time than one sequence.


### Phase 148 (contribution is visible: which node gave how much memory and how many tokens to groups — shown, never enforced)

Files: the hub's `Services/ShardContribution.cs` (a hosted sampler, `RecordTokens`, `Report`), fed by `Dispatcher.Complete` and the terminal
chunk; `NodeShardRegistry.All()`; `GET /api/admin/shards/contribution`; the console's *Contribution to groups*; the lab's
`contribution-lab.sh`. Run files `docs/research/runs/2026-11-25-contribution-*/`. Nothing on the node changed.

**D1, load-bearing — tokens come from the answer the head returned, credited to every worker the head lists for that group.** A pass
crosses every worker (133 D3), so each token was computed by all of them; crediting the head alone shows a member giving nothing. The tally
reads `prompt_eval_count` + `eval_count` from the response the dispatcher already parses for 26, only when the node it came from reports a
*running* group of that name with its layers — a response for that name from any other node is not a group's. *Rejected:* counting on the
members (their worker sees tensors, not tokens); scraping the head's `llama-server` (numbers already in the response).

**D2 — a worker's share is tokens × its layers ÷ the group's layers, beside the plain count.** "Tokens through it" is the same for a member
with 6 layers and one with 16; the share says who did the work. Layers, not MiB: the split is by layers (137 D4) and the head's own worker
has no `expectMiB`. The output layer is not counted. *Rejected:* weighting by offer — what was set aside, not what was used.

**D3 — memory is the offer, integrated every 10 s while a running group lists the node; a gap is credited at most three samples.** 134 D4
reserves the whole offer whether a group fills it or not, so the offer is what the owner gave up. A sampler that did not run for longer
credits 30 s, never the gap. *Rejected:* `expectMiB` (absent for the head, weights only).

**D4 — in memory, kept after a node leaves, never enforced.** A node that left keeps its row (`connected: false`), so a spare's stint or a
member that went away is still visible; `since` says when the coordinator started counting. Rule 4: nothing written. Each coordinator of a
cluster counts what passed through it (132). *Rejected:* a Prometheus series per node × group (cardinality grows with every group ever run);
any credit or give-to-get gate (the track leaves it out: a number that gates access needs a ledger and a dispute path, this one resets).

**Not established:** several owners' machines (one PC); a real network; numbers across a coordinator restart (they start again, by design);
whether a response from a head older than this hub carries the counts (every head since 136 does — the lab used 3.112's); what a draft
model (146) adds to a head's work — the draft runs on the head and is not counted as a share.

### Phase 149 (verification day: the shared-compute track on published images, and a member that stops cleanly)

Files: `deploy/lab/shards/verify-lab.sh` sections 5–10 (140's verifier, grown), `contribution-lab.sh` (prints the stopped member's exit
code; keeps the containers' logs when the group does not run again); `ShardSeeder`, `ShardWorker`, `ShardTunnel`, `ShardGroupHost` and
the hub's `ShardRelay` dispose idempotently; `tests/InferHub.Tests.Node/ShardShutdownTests.cs`.

**D1, load-bearing — the verifier grows, it does not fork.** 140 D1 holds: each new section runs the lab script a person runs
(`tunnel-lab.sh` with the track's knobs, `retry-lab.sh`, `contribution-lab.sh`, `compare/burst.mjs`) and greps its transcript. 143 and
145 share one lab (the retry needs members that hold the file); every other part starts from `docker rm -f`.

**D2 — "the same text" is checked across parts.** At temperature 0 the first answer of the group loaded over the network (section 1),
from the members' disks, placed by the hub and with a draft on the head must be one text. How a group was assembled must not change
what it says.

**D3 — the 70B gate (142) is opt-in, `VERIFY_BIG=1`.** Three 18 GiB containers and a 39 GB file; a box without them would fail it for
a reason that is not the product's.

**D4 — what it found: every shard service was disposed twice, and the second dispose threw.** Each is registered as itself and
forwarded as a hosted service (`AddSingleton<T>()` + `AddHostedService(sp => sp.GetRequiredService<T>())`); the container tracks the
instance under both and disposes it twice. `DisposeAsync` = `StopAsync` + dispose the token source, so the second call cancelled a
disposed one: on 3.113.0 `docker stop` on any shard node ended in an unhandled `ObjectDisposedException`, exit 139, and the rest of
the container's disposal skipped. Fix: `Interlocked.Exchange(ref life, null)?.Dispose()` — the second dispose finds nothing to
cancel. **Any new service registered this way that cancels in its dispose must do the same;** `ShardShutdownTests` runs the shipped
wiring (start, stop, dispose the container). The other forwarded services (`EngineLimiter`, `ResourceMonitor`, `NodeSharing`, the
vector services) only dispose in `Dispose`, which is safe twice.

**Not established, the whole track in one list:** GPUs in a group; several owners' machines and a real network (every round trip is
netem on one PC); a real router's NAT, loss and idle timeouts; a 70B on anything but CPU containers of one box; a draft or several
slots on a group placed by the hub (each was checked on its own); a head that vanishes mid-answer (retry covers members); numbers of
148 across a coordinator restart (they start again, by design). 148's one-off "the spare's group did not run again within 300 s" did
not recur (16 s here); the script now keeps the logs if it does.

### Phase 181 (a community group whose ends stay home — and the attack that says what that is worth)

Files: Shared `ShardGroupSpec.HomeLayers`, `ShardPeer.NoWorker`, `ShardLayers.HomeEnds` / `HomeEndsSplit`; hub `ShardGroupDefinition.HomeLayers` /
`EndsAtHome`, the head check, the seeds skipped and the spec in `ComputeAll`, `HomeHeads` and the peers in `Compute`, `AtLeast`;
`ShardContribution.ByWorker`; node `ShardGroupHost` (`Endpoints`, `HomeSplit`, `BlockCountAsync`, `Arguments`, `LayersAsync`), `ShardTunnel`
(`noWorker`, `MayUseWorker`); `deploy/lab/shards/home-lab.sh` and `deploy/lab/shards/attack/`. Track: `plan/roadmap-v3.136-community-compute.md`.

**D1 — `HomeLayers: E` on a `Mode: community` group keeps the first E layers, the last E layers and the output on the head, which is the
operator's own node, named.** In 138 the head was a community node, and the head is the one machine that reads every prompt in plain text
(it tokenizes it) and every answer (it samples it): a stranger held both. Now no text, no token id and no logit reaches a stranger's machine.
Mechanics, read from llama.cpp's loader and checked on the wire: layers below `n + 1 - ngl` stay on the host, so `-ngl n + 1 - E` keeps the
first E on the head's CPU; the endpoints are the members, then the head's own worker **last**, the device that takes the last layers and the
output; `--tensor-split` is whole layer counts (the middle by the members' weights, largest remainder, one each at least), exact under 137 D4's
rule — `ShardLayersTests` checks it against the loader written out independently; `--no-op-offload`, because llama.cpp may otherwise run a
large batch of the host's layers on a device, and every device but the last is a stranger's (with it on, a 72-token prompt sent no `blk.0`/`blk.1`
weight to the stranger at b11417 — the flag is a guarantee, not a fix). The head must not be a community node, a community guest (176) or sealed,
and must be 3.142 or later: an older head ignores the field and would run 136's layout, last layers and output on a stranger. A member's place
is not 143's split, so it is not asked to fill a cache (it loads over the network). The head reports itself twice among the layers — its CPU's
first ones, its worker's last ones — and 148/175 D6 add its rows up (`ByWorker`), so it is counted once. *Rejected:* the head's worker listed
twice in `--rpc` (one RPC endpoint as two devices is not something llama.cpp promises to accept); a stranger at the head with only the ends
moved (it still reads every prompt).

**D2, load-bearing — the gate was an attack on our own lab, and it rebuilt every token.** `deploy/lab/shards/attack/`: a recording proxy in
front of the stranger's `rpc-server` keeps every byte the head sends it; on each step that is `ffn_inp-(E-1)` and `ffn_out-(E-1)` (llama.cpp
adds the residual on the next device) with `inp_pos`. The attacker holds the same public GGUF, and for each position runs the first E layers
for every token of the vocabulary after the prefix it already rebuilt, keeping the nearest hidden state — no training. Qwen2.5-0.5B-Instruct
Q4_K_M, a prompt with a name, a PIN, a landlord and a street, 48 tokens answered: **119 of 119 tokens back at E = 1, 2, 4 and 8**, the system
prompt, the PIN and the answer included, in 1–8 minutes on one RTX 3090 Ti; the nearest candidate was 500–1350 times nearer than the second.
Llama 3.2 1B at E = 2: 121 of 121. So the roadmap's rule applies: **a split model is sold as capacity, never as privacy.**
What `HomeLayers` changes is *who* holds the text — the operator instead of a stranger in plain text — and how much work rebuilding it takes.
The text, the 403's sentence and every document say so; nothing says "private", "hidden" or "encrypted". *Rejected:* noise on the hidden state
(it buys little against a search that only ranks candidates, and costs the answer); permuting dimensions (the stranger's own layers undo it);
shipping without the attack (the published papers, arXiv 2503.09022 and 2503.09291, say the same; our number is the one we can stand behind).

**D3 — the head dials the community and none of them may reach its worker.** The home head and the community nodes are peers across
organisations (`HomeHeads`), and on the head's list each community node carries `noWorker`: its tunnel answers that peer's pings (the round
trips the console shows) and closes a worker connection from it, logged. The head's worker holds the ends — reaching it would read them.
Without the group, 135's rule again. *Rejected:* leaving the head out of the strangers' lists (both ends check the thumbprint, so the head's
own dial would be refused).

**The lab (2026-12-22, `home-lab.sh` on `:dev` images, llama.cpp b11417's Ubuntu release as the lab engine because b12182 no longer builds —
its UI assets are fetched from a host that refuses):** shard-h own, shard-b/c community. The group ran: `shard-h 0-1`, `shard-b 2-11`, `shard-c
12-21`, `shard-h 22-23 +output`, `--rpc <b>,<c>,<own> -ngl 23 --tensor-split 10,10,3 --no-op-offload`; 403 without the header, the answer with
it, the same text twice; shard-b's forward to shard-h answered 0 bytes to an RPC HELLO and shard-h logged the refusal.

**Not established:** GPUs; a model above 1B attacked (the method does not depend on size, the GPU time does); an attacker who sees only
part of the middle (two strangers — each one's input is the hidden state after the layers before it, and the first one's is D2's); a
defence that works — none is offered.
