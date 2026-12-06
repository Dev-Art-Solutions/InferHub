# InferHub v3.126.0: every service as an MCP tool, on the coordinator and on a node

Phase 165. Since v3.107 a coordinator has been an MCP server, but its tools covered only text: list the models, chat, embed,
and the fleet's state. An assistant attached to InferHub could not ask it for a picture, a voice, a transcript, a video or a
search of a corpus, though the hub serves all of them over HTTP. A node on its own had no MCP at all.

## What changed

- **Eleven new tools on the coordinator's `/mcp`.**
  - `generate_image` returns an MCP image block.
  - `speak` returns an audio block. `transcribe` takes a base64 recording and returns its text.
  - `create_video` and `get_video` start a clip and follow it. A finished clip up to `Mcp:MaxInlineBytes` (16 MiB) comes
    back inline as an embedded resource. A larger one is answered with the route to fetch it from.
  - `list_collections`, `search_collection` and `rerank` give retrieval for RAG: the corpora your scope reaches, ranked
    chunks in vector, keyword or hybrid mode, and a reranker.
  - `run_tool` reaches any other tool a node runs, by capability.
  - All of them need the `inference` permission, so an admin key still runs none of them.
- **Each tool runs on the route that already serves it over HTTP.** The tool finds the route's endpoint and runs it in-process
  with your request's identity, limits, collection scope, organisation and audit line. Middleware is not run a second time;
  the route's own filters are. So a picture through MCP is the picture `/v1/images/generations` draws, metered and limited
  the same way. A refusal is the route's refusal, returned as a tool error the model can read
  (`503: … (try again in 15 s)`).
- **A solo node serves `/mcp` too** (`LocalApi:Mcp:Enabled`, on by default with the local API). Its tools are `list_models`,
  `chat`, `embed` and the same service tools, over its own routes. It sits behind the same `LocalApi:ApiKeys` as the node's other
  routes. A browser `Origin` that is not the node's own is refused unless listed in `LocalApi:Mcp:AllowedOrigins`. A node has no
  OAuth sign-in; for claude.ai and ChatGPT connectors, use a hub.
- **`mcp-stdio`, a new verb of `InferHub.Node.exe` and `InferHub.Node.Service.exe`.** It bridges stdio to any `/mcp` URL, a
  node's or a hub's, for a client that can only start a command, such as Claude Desktop's local configuration.
  - The key comes from `INFERHUB_API_KEY` (`--key-env` names another variable), never from the command line.
  - If the server forgets the session, the bridge initializes again once and retries.
  - When the server cannot be reached, each request gets an error carrying its own id.
- **`GET /api/collections` on the coordinator** lists the collections your scope reaches. It also lists node-owned corpora,
  by name only. `list_collections` uses this route.
- The MCP protocol code moved into `InferHub.Shared/Mcp` so both hosts serve the same envelope. The coordinator's behaviour
  for the v3.107 tools is unchanged.

A deployment that changes no config behaves as v3.125.0, with two exceptions. A coordinator that already had `Mcp:Enabled`
lists the new tools. A solo node now answers `/mcp`; set `LocalApi:Mcp:Enabled=false` to turn that off. Zero new
`PackageReference`; `InferHub.Shared.csproj` is still empty.

## Checked live

A coordinator, a meshed node and a solo node were built from source on this Windows box. The meshed node ran Piper
(`bg_BG-dimitar-medium`), Whisper (`whisper-tiny`) and Ollama with `inkling-2-mini`. The solo node also had a local corpus
embedded with `nomic-embed-text`.

- **On both hosts:**
  - `initialize`, `tools/list` and `list_models` answered.
  - `chat` with `inkling-2-mini` answered "pong".
  - `speak` returned a 130 KB WAV, and `transcribe` of that WAV returned the Bulgarian sentence.
- **On the solo node:** a Markdown document was ingested, `list_collections` named its collection, and `search_collection` in
  hybrid mode returned the chunk that answers the question.
- **Claude Code** was attached to the coordinator over HTTP (`--mcp-config`, type `http`). It called `list_models` and
  `speak` and reported the audio's type and size.
- **Claude Code through `mcp-stdio`** was attached to the solo node, with the bridge started as `dotnet InferHub.Node.dll
  mcp-stdio`. It called `list_collections` and `search_collection` and answered from the document.

Tests:
- `McpServicesTests` (Mesh) runs a real hub with a real node and a real solo node, both driving the worker binary. Speech,
  transcription and a picture through MCP match the route's own answer byte for byte. A route's refusal becomes the tool's
  error. The solo node's `/mcp` handshake works and a foreign Origin is refused.
- `UsersAndMcpTests` (Coordinator): a service tool runs as the caller and meets the route's own collection scope; an admin key
  runs none.
- `McpProtocolTests` (Shared): the envelope, the transcription form, the video inline limit, and the bridge's session,
  re-initialize and unreachable cases.
- Full suite: 3175 passed, 83 skipped.

## Not established

- **The OpenAI Responses API's `mcp` tool and ChatGPT connectors** were not run against the new tools: both need a public https
  URL, and this check had none. The coordinator's OAuth path from v3.107 is unchanged.
- **Pictures and video on real models.** `generate_image` and the video tools were exercised against the test worker in the
  Mesh suite, not against a diffusion card.
- **A cluster peer's services.** A service tool runs on the coordinator that received the call. It does not reach a service
  that only another member of a cluster serves.
- **Ingestion is not a tool.** Adding a document to a corpus stays an HTTP upload.
- **Node-owned corpora are listed by name only**, without record counts.

## Published image check

The coordinator's and the node's `/app` were taken from GHCR's `inferhub-coordinator:3.126.0` and `inferhub-node:3.126.0`
through the registry API (revision `6502493` on both) and run natively on this Windows box. The setup was the same as the
live check: a coordinator, a meshed node with Piper, Whisper and Ollama, and a solo node with a corpus.

- On both hosts, `speak` returned a WAV of about 130 KB, `transcribe` turned it back into Bulgarian text, and `list_models`
  named both models.
- On the solo node, a document was ingested. The published node's own `mcp-stdio` then answered `initialize` with
  `inferhub-node 3.126.0` and `search_collection` with the right chunk.

The images themselves were not run in Docker.
