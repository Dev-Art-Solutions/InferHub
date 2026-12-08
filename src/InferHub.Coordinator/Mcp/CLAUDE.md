# Mcp/ and Users/ — agent context

**Scope: `src/InferHub.Coordinator/Mcp/` and `src/InferHub.Coordinator/Users/`.** People with roles on a hub, and the hub as an
MCP server that an assistant (Claude Code, claude.ai, ChatGPT, the Claude and OpenAI APIs) can attach to and sign in to.

> **Read the root `CLAUDE.md` first** — its auth table and rule 4 are what this area extends.

## Where things are

| File | Holds |
|---|---|
| `Users/UserOptions.cs` | `Users:*`, the five permissions, the four built-in roles, the validator (names, custom roles) |
| `Users/UserDirectory.cs` | the users, their hashed keys, `users.json`; `Resolve(token)`, `Authenticate(user, key)` |
| `Users/UserEndpoints.cs` | `/api/admin/users[/{id}[/keys[/{keyId}]\|/sessions]]`, `/api/admin/roles` |
| `Auth/AdminApiKeyMiddleware.cs`, `Auth/BearerApiKeyMiddleware.cs` | where a user key is read and its role enforced (`WhyRefused`, `IsDiscovery`) |
| `Shared/Mcp/McpProtocol.cs` | the JSON-RPC methods both hosts serve (`IMcpHost`), `McpJson`, `McpSessions` (165 D2); progress, the heartbeat and `McpCalls` (166) |
| `Shared/Mcp/McpServiceTools.cs` | the service tools — pictures, speech, transcripts, video, retrieval, rerank, any tool — over their routes (165 D1, D4) |
| `Shared/Mcp/McpStdioBridge.cs`, `Node/McpStdioCommand.cs` | `mcp-stdio`: stdio to a `/mcp` URL, for a client that only starts a command (165 D5) |
| `Mcp/McpSubRequests.cs`, `Node/LocalApi/LocalMcpEndpoints.cs` | each host's sub-request invoker, and a solo node's `/mcp` (165 D1, D3) |
| `Mcp/McpEndpoints.cs` | `/mcp` — the transport, the Origin check, the 401 that points at sign-in; the envelope is `McpProtocol` |
| `Mcp/McpCaller.cs` | which credential is calling `/mcp` and with which permissions |
| `Mcp/McpTools.cs` | `list_models`, `chat`, `embed`, `fleet_status`, then the shared service tools |
| `Mcp/OAuthStore.cs`, `Mcp/OAuthEndpoints.cs` | the authorization server: metadata, registration, the sign-in page, tokens, revocation |
| `wwwroot/users.html` + `users.js` | the page for all of it, with the four connection snippets |

## Decisions recorded here

### Phase 154 (people with roles, and the coordinator as an MCP server any assistant can sign in to)

User-requested: make the coordinator more flexible — MCP done properly so it attaches to Claude or OpenAI, roles, many users made,
access to every available model.

**D1 — `/mcp` is MCP's Streamable HTTP transport, and every answer is one `application/json` body.** The spec lets a server answer a
POST with JSON or with an SSE stream, per request; nothing here has progress worth streaming (`chat` returns one message, like a
non-streamed `/api/chat`), and a JSON answer is what every client handles first. A notification or a client's response is `202`
with no body; `GET` is `405` (this server never speaks first, so there is no stream to open); `DELETE` ends a session. Protocol
versions 2025-11-25, 2025-06-18 and 2025-03-26: `initialize` answers the client's version when it is one of them, else the newest; a
later request naming another in `MCP-Protocol-Version` is a `400`. A session id is issued on `initialize` **and bound to the
caller who opened it** — presented by anyone else, unknown, or idle a day, it is a `404`, the spec's "initialize again". A request
with no session id is served (stateless clients exist, and every request carries its own credential). A batch (2025-03-26 only) is
answered rather than refused. An `Origin` header that is not this hub's own, `Mcp:PublicUrl`'s or in `Mcp:AllowedOrigins` is a
`403` (the spec's DNS-rebinding defence); server-side clients send none and are not affected. **Considered and rejected: the
official C# MCP SDK** — a `PackageReference` (rule 5) for a JSON-RPC envelope of five methods; the Qdrant precedent (33 D2) again.

**D2, load-bearing — a role is a name over five permissions, and a user's key goes exactly as far as its role, in the two guards
that already exist.** `models` (the catalogue: GET `/api/tags`, `/v1/models`, `/api/status`, `/api/version`), `inference` (everything
else under `/api` and `/v1`), `admin.read` (GET/HEAD `/api/admin/*`, `/metrics`), `admin.write` (the rest of the admin API) and
`users` (`/api/admin/users`, `/api/admin/roles` — people are their own permission, so an operator who can cordon nodes cannot
make themselves an admin). Built in: viewer = models; user = + inference; operator = + admin.read; admin = all five.
`Users:Roles` adds roles; **a built-in cannot be redefined** (the validator stops the hub), because "admin" meaning something
different on two hubs is the kind of difference an operator learns from an incident. A user key that resolves runs as a
`ResolvedClient` with the user's limits, collections, priority and organisation, so admission (25), the scope (130) and the audit
line (125, `who = user:<id>`) treat it exactly as an `Auth:Clients` entry. Beyond the role: `403` with the role's name, never `401`
(the key is good; the request is not allowed). A disabled user, a removed key, a deleted user, or a role a config change removed:
the key resolves to nobody. **An admin user may run models**, unlike an admin key (root auth table): a role describes a person, and
the person who runs the hub also uses it; the admin key stays a machine credential. **Rejected: a third middleware** — every surface
would then pass three guards whose order matters, which is how 130 found its audit line missing an organisation.

**D3 — issued keys are 256 random bits, kept as SHA-256, and found with a dictionary lookup.** The root rule (fixed-time compare,
every entry) exists because a configured key may be a short human string; an issued key never is, and a dictionary lookup's
timing tells a caller only about the hash of what they sent — which they can compute themselves. **Rejected: the loop** — linear in
users × keys on every request, for no secret it protects. The key is in exactly one response, the one that made it; the list shows
its last four characters. `users.json` holds the hash; a hub restart loses nothing. **Rule 4's eleventh exception**, under
`Users:Persistence=file` (the default once `Users:Enabled`, because a person whose account evaporates on restart was never given
one): `users.json` and `oauth.json` under `Users:DataDirectory` (the image: `/data/users`), written whole and moved over; a file that
does not parse stops the hub (152 D2's reasoning — here starting empty would also lock everyone out). Losing it costs re-issuing
keys, never a request let in. Each hub of a cluster keeps its own — named, not solved.

**D4 — every credential the hub accepts works on `/mcp`, with the permissions it has everywhere else.** A user key or an OAuth access
token: the user's role. An `Auth:Clients`/`ApiKeys` key: models + inference. An admin key: models, admin.read, admin.write, users —
**not inference**, so an admin key still never runs a model, on MCP either. No token from loopback while
`RequireAuthForLoopback=false`: everything, as on `/api`. `tools/list` shows only what the caller holds, and calling a tool the
role lacks is the same `-32602 unknown tool` as one that does not exist — a tool is not advertised as forbidden. An access token
counts only for the resource it was issued for (RFC 8707): a token minted for `https://hub/mcp` is refused if the hub is reached
under another address, and it is refused on `/api` and `/v1` (it was granted for MCP).

**D5 — the hub is its own OAuth 2.1 authorization server, and the person signs in with one of their keys.** claude.ai and ChatGPT
connectors attach to a remote MCP server only through OAuth: the 401 names `/.well-known/oauth-protected-resource/mcp` (RFC 9728),
that names the hub as issuer (RFC 8414 metadata), the client registers itself (RFC 7591, open — registering grants nothing;
`Mcp:OAuth:MaxClients` bounds it), and the code flow runs with **PKCE S256 only**, `resource` checked, `iss` on the redirect
(RFC 9207). The authorize page asks for the user's `ihu_…` key; `DENY` framing, no cache, no referrer. Codes live five minutes and are
**used up by any redemption, right or wrong** (taken out before checked). Access tokens are an hour, in memory (a restart costs one
refresh); refresh tokens rotate on use and are saved hashed in `oauth.json` so a restart does not sign every connector out. A
grant remembers **the key it was made with**: remove that key and every session made with it ends; `DELETE
/api/admin/users/{id}/sessions` ends them all and leaves the keys. Redirects: https, http on loopback, or an app's private-use
scheme; never javascript/data/file. `Mcp:PublicUrl` is the issuer and resource behind a TLS proxy — without it they say `http`, and
both vendors refuse that. **Rejected: passwords** — a hash to keep, a reset flow to build, a form to rate-limit, and a second secret
per person that proves nothing the key does not. **Rejected: an outside identity provider** — a phase of its own if asked; nothing
here prevents it. **Rejected: Client ID Metadata Documents** — the hub fetching a URL a stranger names is an SSRF surface, and
dynamic registration is what both vendors' connectors use.

**D6 — the tools are thin over the paths the HTTP surfaces run, so "every model" means the same list and the same rules.**
`list_models` is `ModelDiscovery.Merge` (65 D5) — nodes, node groups that split a model (136), cluster peers' models (132) and named
providers' models — inside the caller's organisation scope (begun in the MCP handler, since `OrganisationMiddleware` keys on
`/api` and `/v1`), minus what the caller's `AllowedModels` hides (the 404 rule, 25), each with its capabilities as the nodes
declared them (40) and where it runs (`node` · `provider` · `cluster`). `chat` builds an Ollama body (`stream:false`, `num_predict`)
and calls `InferenceCore.DispatchAsync` with the request's own `ClientContext` — admission, the warm tier, failover, a provider's turn,
the usage meter and the audit line's model happen there, once. `embed` takes the same admission (since 167 through the door the
embed routes on `/api` and `/v1` take — 167 D1 in `src/InferHub.Coordinator/Services/CLAUDE.md`). A failure inside a tool is a result with `isError`, which the model reads; a
malformed call is a JSON-RPC error. **Rejected: an in-process HTTP call to `/v1/chat/completions`** — a second pass through auth with
a credential the tool does not hold (an OAuth token is refused there, D4). `/mcp` is on the audit trail (path only — never a form's
key or a query's state), and a standby refuses it with the other work paths (32).

### Phase 165 (every service as an MCP tool, on the hub and on a solo node)

User-requested: the coordinator and the node, run locally, offer MCP that OpenAI and Claude attach to — pictures, video, audio,
general work, retrieval for RAG, anything else they serve.

**D1, load-bearing — a service tool is a sub-request to the route that already serves it.** The invoker (`McpSubRequests.For` on
the hub, `LocalMcpEndpoints.SubRequestAsync` on a node) finds the `RouteEndpoint` by pattern and method in `EndpointDataSource` and
runs its `RequestDelegate` on a fresh `DefaultHttpContext` carrying the outer request's services, `Items` (the resolved client and
the audit's who), caller address, cancellation, scheme/host and the route values; the response body is a `MemoryStream`. Middleware
is skipped — it already ran for `/mcp` — and the route's own endpoint filters still run, so a collection scope
(`RequireCollectionScope`) or a dispatch deadline holds through MCP exactly as over HTTP. A picture through MCP is the picture
`/v1/images/generations` draws: metered, limited, routed and refused the same way, and the tests compare the two answers byte for
byte. A route this host does not map is a tool error naming it. **Rejected: an in-process HTTP call** (154 D6's reason: a second
auth pass with a credential the tool does not hold). **Rejected: re-implementing each service in the tool** — eleven copies of
decisions the routes already make. Set `IHttpRequestBodyDetectionFeature` or a minimal API never binds the body.

**D2 — the protocol and the tools live in `InferHub.Shared/Mcp`, pure JSON (rule 2).** `McpProtocol` answers
initialize/ping/tools/list/tools/call over an `IMcpHost` each host adapts; a tool gets an `McpSend` delegate and never sees HTTP.
The hub keeps its own `list_models`, `chat`, `embed` and `fleet_status` (154 D6 — they reach the fleet, not a route); a solo node
uses `RouteModels` over `/api/tags`, `/api/chat`, `/api/embed`. A route's refusal — `{"error":{"message"}}` or `{"error":"…"}` —
becomes `isError` with `status: message (try again in N s)`; a body that is not JSON is a tool error, never a JSON-RPC one.

**D3 — a solo node serves `/mcp` behind `LocalApiAuthMiddleware`, on by default with the local API.** `/mcp` joins the guarded
paths, so a LAN node needs the same key every other route does; an `Origin` that is not the node's own or in
`LocalApi:Mcp:AllowedOrigins` is a `403`. No OAuth on a node: claude.ai and ChatGPT reach a remote server only through OAuth and a
public URL, which is the hub's job (154 D5); a node is for clients on the machine or the LAN with a key. `LocalApi:Mcp:Enabled=false`
maps nothing. Permissions are the hub's: service tools need `inference`, so an admin key still runs none (154 D4).
*Pitfall, found by the tests:* `MapPost(path, (HttpContext c) => Task<IResult>)` binds the `RequestDelegate` overload and throws
the result away — an empty 200. Cast to `Func<HttpContext, Task<IResult>>`.

**D4 — results are MCP content, and the bytes ride inline up to a limit.** A picture is an `image` block, speech an `audio` block,
a finished video an embedded `resource` blob up to `Mcp:MaxInlineBytes` / `LocalApi:Mcp:MaxInlineBytes` (16 MiB), and past it the
answer names the route to fetch it from. `structuredContent` carries metadata only (counts, sizes, ids, hits), never the bytes
twice. Video is two tools (`create_video`, `get_video`) because a render outlives any tool call; `transcribe` takes base64 and builds
the form the route reads, with only the file name's last segment passed on (42 D5).

**D5 — `mcp-stdio` is a verb of both node executables, for a client that can only start a command.** It POSTs each stdin line to
`--url` (default `http://127.0.0.1:5081/mcp`) with the key from `INFERHUB_API_KEY` (`--key-env` renames it — never an argument, which
a process list shows), writes each answer as a line, forwards `initialize` alone and first, handles the rest concurrently with
serialised writes, re-initializes once on a `404` and retries, answers an unreachable server with an error carrying the request's
id, reads an SSE answer as its data lines, and sends `DELETE` at the end. Pointed at a hub it is Claude Desktop's way in without a
public URL.

**Verified live (v3.126.0), not only by the suite:** a hub with a meshed node (Piper, Whisper, Ollama) and a solo node with a corpus,
from source; `speak` → `transcribe` round trip and `chat` on both; `search_collection` after an ingest on the node; Claude Code
attached to the hub over HTTP and to the node through `mcp-stdio`, each calling the tools. **Not established:** the OpenAI Responses
API's `mcp` tool and ChatGPT live (both need a public URL), a cluster peer's services, ingestion as a tool (not offered — a document
upload is a decision a person makes), and a node-owned corpus is listed by name only.

### Phase 166 (a long tool call says how far it is, and a cancel stops it)

Found from 165: a picture through `/mcp` answered nothing until it existed, and `notifications/cancelled` was read as a
notification and dropped, so a card kept rendering for a person who had stopped the assistant.

**D1, load-bearing — a call without a progress token is answered exactly as before; the token is what asks for a stream.** 154 D1's
one JSON body stays the answer unless the request is a single `tools/call` carrying `_meta.progressToken` with an `Accept` that
includes `text/event-stream`. Then the status and `Content-Type: text/event-stream` go out at once and each message is one
`event: message` / `data:` pair: the `notifications/progress`, then the result as the last event. A batch is never streamed.
**Rejected: always SSE** — a client that asked for nothing would get a different wire. **Rejected: a config switch** — the client
says per call whether it listens. *Found live:* a tool that sets a response header (`chat`'s `X-InferHub-Served-By`) throws once
the stream has started; it checks `Response.HasStarted`, and the result carries `served_by` either way.

**D2 — progress is the tool's own measurement, and a heartbeat only where the tool has none.** `McpToolSettings.Progress` is set
when the client asked. `generate_image` then submits `/api/images/jobs`, reads the job every 500 ms (`step`, `totalSteps`), reads
`/content` (all pictures in one read; `/content/{i}` drops the rest, 56) and returns the same blocks — the same queue and metering as `/v1/images/generations`, which is "submit a job and
wait" (47 D1), and not bounded by `Images:SyncMaxWaitSeconds`. Without the callback it is 165's one sub-request, byte for byte. A
tool that reports nothing gets the protocol's heartbeat every `Mcp:ProgressSeconds` / `LocalApi:Mcp:ProgressSeconds` (10; 0 = off):
`progress` is whole seconds elapsed with no `total` — a measurement, not a guess — and it stops for good at the tool's first own
report. `McpProtocol` drops a value that does not grow (the spec's MUST). **Rejected: a percentage made up from a typical
duration.** **Rejected: progress for `chat` tokens** — a partial answer is content, not progress (47 D2).

**D3 — a cancel is found by who sent it and the request id, and it cancels the token the route runs on.** `McpCalls` keeps
`(who, id) → CancellationTokenSource` for the length of a `tools/call`; `notifications/cancelled` with `params.requestId` cancels
it. A service tool's sub-request runs on that token (165 D1), so the route sees a client that left, which already reaches the node
(107 D3); the job-following picture deletes its job on a token of its own, the route's cooperative cancel (47 D3). The call ends
with `-32800`, which the spec lets a client ignore. Bound to the caller for 154 D1's reason — an id is not a credential.
**Rejected: keying on the session** — stateless clients exist. Each hub of a cluster knows only its own calls.

**D4 — the bridge writes each event as it arrives, and a cancel aborts the request it names.** `McpStdioBridge` reads with
`ResponseHeadersRead` and writes a `data:` message when its blank line arrives; 165 read the whole body first, which would have
delivered every progress line at the end (107 D5's bug again). `notifications/cancelled` from stdin cancels that call's own HTTP
request — the server sees `RequestAborted` — and is forwarded too; the bridge writes nothing for a call it cancelled.

**Verified live (v3.127.0):** a hub with a meshed node and a solo node from source, the picture tool backed by the repository's
test worker at 400 ms a step. On both: steps 1 to 30 as events and the picture last; a cancel at step 6 ended the call with
`-32800` and the job `cancelled`; a long `chat` got a heartbeat every 2 s. Claude Code sends a progress token on its own and was
answered as a stream over HTTP and through `mcp-stdio`; a cancel through the bridge left the job `cancelled`. **Not established:**
a real diffusion card, what claude.ai, ChatGPT and the OpenAI Responses API do with progress (a public URL), whether a given client
resets its tool timeout on a progress line, and `create_video`/`get_video`, which stay a poll.
